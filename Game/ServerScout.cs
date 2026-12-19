using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.ResourceDistribution.Resources;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.Physicss;
using Keen.Game2.Simulation.WorldObjects.Movement;
using Keen.Game2.Simulation.WorldObjects.Shared.Movement;
using Keen.Game2.Simulation.WorldObjects.Tools.Voxels;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Collections;
using Keen.VRage.Library.Definitions;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Threading;
using Keen.VRage.Library.Utils;
using Keen.VRage.Physics.Data;
using Keen.VRage.Voxels.Components;
using Keen.VRage.Voxels.Definitions;
using SE2Core;
using KTask = Keen.VRage.Library.Threading.Task;

namespace SE2MiningScout.Game;

/// <summary>
/// Server scene tick (the authoritative simulation - in single player it runs on its own thread).
/// Flies the scout ship by writing the same control input a pilot would (thrusters + gyros, so fuel is
/// really burnt), watches fuel and damage, and scans asteroids for ore when the mission asks.
/// </summary>
internal static class ServerScout
{
    private static readonly Guid HydrogenResource = new("a0e12811-7f81-4735-aef4-b74ef0c2d395");

    private static readonly ScoutMission Mission = new();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly ConcurrentQueue<(int Mission, string Key, List<OreFind>? Finds, string? Error)> ScanResults = new();
    private static int _mission;                  // counts starts, so a scan from an earlier one is recognised

    private static Session? _session;
    private static Entity? _gridEntity;
    private static CubeGridComponent? _grid;
    private static ShipProbe? _probe;
    private static readonly Dictionary<CubeBlockComponent, float> IntegrityBaseline = new();
    private static int _blockBaseline;
    private static double _nextSlowCheck, _nextScanTry, _nextLog;
    private static double _fuelPercent = double.NaN;
    private static string? _damage;
    private static ScoutParts _parts;
    private static double _detectorDownSince;
    private static ImmutableArray<VoxelMaterialDefinition>? _ores;

    public static void Tick(Session server)
    {
        try
        {
            TickCore(server);
        }
        catch (Exception ex)
        {
            // Never leave the ship flying on its last input: release the stick and end the mission.
            Log.Write($"Scout tick failed, releasing the ship: {ex}");
            Mission.Stop($"error: {ex.Message}");
            Finish(null);
        }
    }

    private static void TickCore(Session server)
    {
        double now = Clock.Elapsed.TotalSeconds;
        while (ScoutBus.ServerCommands.TryDequeue(out var c))
            Handle(c.Kind, c.GridPosition, c.GridName, server, now);

        if (_gridEntity == null || _grid == null)
            return;
        if (!ReferenceEquals(server, _session))
        {
            Finish("world unloaded", worldGone: true);
            return;
        }
        if (!TryReadShip(out var ship))
        {
            Mission.Stop("ship lost");
            Finish("ship lost");
            return;
        }

        if (now >= _nextSlowCheck)
        {
            _nextSlowCheck = now + 1;
            _parts = ScoutParts.Read(_grid);
            if (_parts.Core != PartState.Ready)
            {
                // Nothing flies the ship without its brain: let go of the stick, the dampeners stop it.
                Log.Write($"The Scout Core is {_parts.Core}: ending the mission.");
                Mission.Stop(_parts.Core == PartState.Missing ? "the Scout Core is gone - holding position" : $"{_parts.Problem} - holding position");
                Finish(null);
                return;
            }
            CheckDetector(now);
            ReadFuel();
            ReadDamage();
            _probe!.Refresh();
        }

        while (ScanResults.TryDequeue(out var r))
            if (r.Mission == _mission)
                OnScanResult(r.Key, r.Finds, r.Error, now);
        while (ScoutBus.MarkerResults.TryDequeue(out var m))
            if (m.Mission == _mission)
                Mission.MarkersHandled(m.Added, m.Already);

        var cmd = Mission.Tick(ship, now, ScoutSettingsStore.Current, ScoutBus.Asteroids, _fuelPercent, _damage,
            new Surroundings(_probe!.ShipRadius, _probe.Others, _probe));

        if (Mission.ScanRequest is AsteroidInfo target && now >= _nextScanTry)
            TryStartScan(server, target, now);

        if (Mission.Flying)
        {
            WriteControl(cmd);
            if (now >= _nextLog)
            {
                _nextLog = now + 5;
                Log.Write($"[{Mission.Phase}] {Mission.Headline} - {Mission.Detail} | turn err {cmd.AlignmentDeg:0} deg, move ({cmd.Move.X:0.00},{cmd.Move.Y:0.00},{cmd.Move.Z:0.00}), fuel {_fuelPercent:0}% | {Mission.NavDebug}");
            }
            Publish();
        }
        else
        {
            Finish(null);
        }
    }

    // ------------------------------------------------------------------ commands

    private static void Handle(ScoutCommandKind kind, Vector3D gridPos, string gridName, Session server, double now)
    {
        switch (kind)
        {
            case ScoutCommandKind.Start:
                if (Mission.Flying)
                {
                    Log.Write("Start ignored: the scout is already flying.");
                    return;
                }
                var found = FindGrid(server, gridPos);
                if (found == null)
                {
                    ScoutBus.Status = ScoutStatus.Idle with { Headline = "Can't start", Detail = "Couldn't find this ship in the simulation" };
                    Log.Write($"Start: no server grid near {Asteroids.Fmt(gridPos)}.");
                    return;
                }
                _session = server;
                (_gridEntity, _grid) = found.Value;
                _parts = ScoutParts.Read(_grid);
                string? why = !TryReadShip(out var ship) ? "Couldn't read the ship's physics" : _parts.Problem ?? MissingThrust(ship);
                if (why != null)
                {
                    ScoutBus.Status = ScoutStatus.Idle with { Headline = "Can't start", Detail = why };
                    Log.Write($"Start refused: {why}.");
                    _gridEntity = null;
                    _grid = null;
                    return;
                }
                _probe = new ShipProbe(server, _gridEntity, _grid);
                _probe.Refresh();
                if (_probe.AttachedToStation)
                {
                    ScoutBus.Status = ScoutStatus.Idle with { Headline = "Can't start", Detail = "This ship is attached to a station - undock it first" };
                    Log.Write("Start refused: the ship is attached to a static grid.");
                    _probe.Dispose();
                    _probe = null;
                    _gridEntity = null;
                    _grid = null;
                    return;
                }
                _mission++;
                SetupShip();
                BaselineDamage();
                _damage = null;
                _detectorDownSince = now;
                ReadFuel();
                _nextSlowCheck = now + 1;
                Mission.Start(ship, gridName, now);
                Log.Write($"Scout started on \"{gridName}\" at {Asteroids.Fmt(ship.Position)}: mass {ship.Mass:0} kg, " +
                          $"thrust +({ship.ThrustPositive.X:0},{ship.ThrustPositive.Y:0},{ship.ThrustPositive.Z:0}) " +
                          $"-({ship.ThrustNegative.X:0},{ship.ThrustNegative.Y:0},{ship.ThrustNegative.Z:0}) N, " +
                          $"fuel {_fuelPercent:0}%, {_blockBaseline} blocks. Around it: {_probe.Summary}.");
                Publish();
                break;

            case ScoutCommandKind.ReturnHome:
                Mission.ReturnHome("you asked it to", now);
                Publish();
                break;

            case ScoutCommandKind.Stop:
                if (_grid != null)
                {
                    Mission.Stop("stopped by you - holding position");
                    Finish(null);
                }
                break;
        }
    }

    /// <summary>It can only avoid things if it can push (and so brake) in every direction.</summary>
    private static string? MissingThrust(in ShipState ship)
    {
        Vector3 p = ship.ThrustPositive, n = ship.ThrustNegative;
        if (p.Length() + n.Length() <= 0)
            return "This ship has no working thrusters";
        var missing = new List<string>();
        if (n.Z <= 0) missing.Add("forward");
        if (p.Z <= 0) missing.Add("backward (brakes)");
        if (n.X <= 0) missing.Add("left");
        if (p.X <= 0) missing.Add("right");
        if (p.Y <= 0) missing.Add("up");
        if (n.Y <= 0) missing.Add("down");
        return missing.Count == 0 ? null : $"No working thruster pushes the ship {string.Join(", ", missing)} - it needs all six to avoid collisions";
    }

    private static (Entity, CubeGridComponent)? FindGrid(Session server, Vector3D pos)
    {
        (Entity, CubeGridComponent)? best = null;
        double bestDist = 10;
        foreach (var e in server.GetEntitiesOfType<CubeGridComponent>())
        {
            var grid = e.TryGet<CubeGridComponent>();
            if (grid == null)
                continue;
            double d = Vector3D.Distance(e.Data.GetWorldTransform().Position, pos);
            if (d < bestDist)
            {
                bestDist = d;
                best = (e, grid);
            }
        }
        return best;
    }

    private static void SetupShip()
    {
        var data = _gridEntity!.Data;
        if (!data.TryGet<DampeningData>(out _))
            data.Set<DampeningData>(default);  // inertia dampeners on: axes with no input brake
        data.TryRemove<RelativeDampeningData>();
        PhysicsOf(_gridEntity)?.SetAlwaysActive(true);
    }

    /// <summary>Mission over (or ship lost): release the stick so the last input doesn't stick, publish, forget the ship.</summary>
    /// <param name="worldGone">The ship's world is no longer loaded: let go of everything in it without touching it.</param>
    private static void Finish(string? reason, bool worldGone = false)
    {
        if (_gridEntity != null && !worldGone)
        {
            try
            {
                WriteControl(default);
                PhysicsOf(_gridEntity)?.SetAlwaysActive(false);
            }
            catch (Exception ex)
            {
                Log.Write($"Release failed: {ex.Message}");
            }
        }
        if (reason != null && Mission.Flying)
            Mission.Stop(reason);
        Log.Write($"Scout finished: {Mission.Headline} - {Mission.Detail}");
        Publish();
        _gridEntity = null;
        _grid = null;
        if (!worldGone)
        {
            try { _probe?.Dispose(); }
            catch (Exception ex) { Log.Write($"Probe clean-up failed: {ex.Message}"); }
        }
        _probe = null;
    }

    private static GridPhysicsComponent? PhysicsOf(Entity e)
    {
        foreach (var c in e.Components)
            if (c is GridPhysicsComponent p)
                return p;
        return null;
    }

    // ------------------------------------------------------------------ flying

    private static bool TryReadShip(out ShipState ship)
    {
        ship = default;
        var e = _gridEntity;
        if (e == null || _grid == null)
            return false;
        var data = e.Data;
        if (!data.TryGet<RigidBodyData>(out var body) || !data.TryGet<RigidBodyMassProperties>(out var mass))
            return false;
        WorldTransform wt = data.GetWorldTransform();
        ship.Position = wt.Position;
        ship.Orientation = wt.Orientation;
        ship.Velocity = body.LinearVelocity;
        ship.Mass = mass.InvMass > 0 ? 1.0 / mass.InvMass : 1e9;
        if (data.TryGet<MaxThrustData>(out var thrust))
        {
            ship.ThrustPositive = Abs(thrust.Regular.Positive);
            ship.ThrustNegative = Abs(thrust.Regular.Negative);
        }
        return true;
    }

    private static Vector3 Abs(Vector3 v) => new(Math.Abs(v.X), Math.Abs(v.Y), Math.Abs(v.Z));

    private static void WriteControl(FlightCommand cmd)
    {
        var e = _gridEntity;
        if (e == null)
            return;
        Vector3 m = cmd.Move, t = cmd.Turn;
        var inputs = new MovementInputs
        {
            Right = Math.Max(0, m.X), Left = Math.Max(0, -m.X),
            Up = Math.Max(0, m.Y), Down = Math.Max(0, -m.Y),
            Backward = Math.Max(0, m.Z), Forward = Math.Max(0, -m.Z),
            Pitch = t.X, Yaw = t.Y,
            RollRight = Math.Max(0, t.Z), RollLeft = Math.Max(0, -t.Z),
        };
        Quaternion? noRotation = null;
        e.Data.UpdateControlData(in inputs, in noRotation, true);
    }

    // ------------------------------------------------------------------ fuel, damage, ore detector

    /// <summary>No Ore Detector, no survey: go home. Power can dip for a moment under full thrust, so being
    /// without it only counts after a few seconds.</summary>
    private static void CheckDetector(double now)
    {
        if (_parts.Detector == PartState.Ready)
        {
            _detectorDownSince = now;
            return;
        }
        if (Mission.Phase == ScoutPhase.Returning || (_parts.Detector == PartState.Off && now - _detectorDownSince < 5))
            return;
        Log.Write($"The Ore Detector is {_parts.Detector}: returning.");
        Mission.ReturnHome("the Ore Detector stopped working", now);
    }

    private static void ReadFuel()
    {
        double h2 = 0, h2Max = 0, el = 0, elMax = 0;
        _grid?.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
        {
            foreach (var c in b.Entity.Components)
            {
                if (c is not ResourceContainerComponent rc)
                    continue;
                double cur = (double)rc.CurrentChargeValue, max = (double)rc.MaxChargeValue;
                if (max <= 0)
                    continue;
                if (rc.ResourceType?.Guid == HydrogenResource)
                {
                    h2 += cur;
                    h2Max += max;
                }
                else
                {
                    el += cur;
                    elMax += max;
                }
            }
        }, false);
        // Hydrogen is the thrusters' fuel when the ship has tanks; otherwise go by the batteries.
        _fuelPercent = h2Max > 0 ? 100 * h2 / h2Max : elMax > 0 ? 100 * el / elMax : double.NaN;
    }

    private static void BaselineDamage()
    {
        IntegrityBaseline.Clear();
        _grid?.VisitAllBlocksWithComponent<CubeBlockComponent>(b => IntegrityBaseline[b] = b.HealthIntegrity, false);
        _blockBaseline = IntegrityBaseline.Count;
    }

    private static void ReadDamage()
    {
        if (_damage != null || _grid == null)
            return; // latched: once damaged, the mission is already heading home
        int count = 0;
        string? hit = null;
        _grid.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
        {
            count++;
            if (hit != null)
                return;
            if (b.IsDestroyed)
                hit = "a block was destroyed";
            else if (IntegrityBaseline.TryGetValue(b, out float before) && b.HealthIntegrity < before - Math.Max(0.001f, before * 0.002f))
                hit = "a block was damaged";
        }, false);
        if (hit == null && count < _blockBaseline)
            hit = $"{_blockBaseline - count} block(s) lost";
        if (hit != null)
        {
            _damage = hit;
            Log.Write($"Damage detected: {hit}.");
        }
    }

    // ------------------------------------------------------------------ ore scan

    private static void TryStartScan(Session server, AsteroidInfo target, double now)
    {
        _nextScanTry = now + 1;
        var body = Asteroids.Find(server, target);
        if (body == null)
            return; // not streamed in on the server yet; retry (the mission times out after 30 s)
        Mission.ScanStarted();
        var ores = OreMaterials();
        double r = target.Radius + 25;   // the sphere the rock fits in, as measured by the client
        Vector3D c = target.Center;
        var box = new BoundingBoxD(c - new Vector3D(r, r, r), c + new Vector3D(r, r, r));
        Log.Write($"Scanning {target.Key} (server {body.Value.Info.Key}) for {ores.Length} ore types in a {2 * r:0} m box.");
        ScanAsync(body.Value.Storage, box, ores, _mission, target.Key, c).SkipWait();
    }

    private static async KTask ScanAsync(VoxelStorageComponentBase storage, BoundingBoxD box, ImmutableArray<VoxelMaterialDefinition> ores, int mission, string key, Vector3D center)
    {
        try
        {
            await KTask.SetLifetime(storage);
            using var deposits = new PooledList<VoxelMaterialDeposit>();
            await storage.GetMaterialDeposits(box, ores, deposits).WaitAndHandleCancellations();
            var names = Singleton<DefinitionManager>.Instance.GetPostProcessor<VoxelMaterialGameDefinitionPostProcessor>();
            var raw = new List<OreFind>();
            foreach (var d in deposits)
            {
                if (d.Material == null)
                    continue;
                string ore;
                try { ore = names.Get(d.Material).YieldType.DisplayName.EvaluateText(); }
                catch { ore = d.Material.Name.ToString(); }
                raw.Add(new OreFind(ore, d.Bounds.Center));
            }
            var merged = Merge(raw, MarkerRules.SameSpot);
            Log.Write($"Scan {key}: {deposits.Count} deposit(s) -> {merged.Count} find(s): " +
                      string.Join(", ", merged.GroupBy(f => f.Ore).Select(g => $"{g.Key} x{g.Count()}")) +
                      (merged.Count > 0 ? $" (first {Vector3D.Distance(merged[0].Position, center):0} m from centre)" : ""));
            ScanResults.Enqueue((mission, key, merged, null));
        }
        catch (Exception ex)
        {
            Log.Write($"Scan {key} failed: {ex}");
            ScanResults.Enqueue((mission, key, null, ex.Message));
        }
    }

    /// <summary>One find per ore type per cluster: deposits of the same ore within <paramref name="radius"/> m merge.</summary>
    private static List<OreFind> Merge(List<OreFind> finds, double radius)
    {
        var result = new List<OreFind>();
        foreach (var group in finds.GroupBy(f => f.Ore))
        {
            var clusters = new List<(Vector3D Sum, int N)>();
            foreach (var f in group)
            {
                int i = clusters.FindIndex(c => Vector3D.Distance(c.Sum / c.N, f.Position) < radius);
                if (i < 0)
                    clusters.Add((f.Position, 1));
                else
                    clusters[i] = (clusters[i].Sum + f.Position, clusters[i].N + 1);
            }
            result.AddRange(clusters.Select(c => new OreFind(group.Key, c.Sum / c.N)));
        }
        return result;
    }

    private static void OnScanResult(string key, List<OreFind>? finds, string? error, double now)
    {
        if (finds?.Count > 0)
            ScoutBus.MarkerRequests.Enqueue(new MarkerBatch(_mission, finds));
        Mission.ScanFinished(key, finds?.Count ?? 0, error, now);
    }

    private static ImmutableArray<VoxelMaterialDefinition> OreMaterials()
    {
        if (_ores is { } cached)
            return cached;
        var set = new HashSet<VoxelMaterialDefinition>();
        foreach (var def in Singleton<DefinitionManager>.Instance.GetDefinitionsOfTypeAndDescendants<OreDetectorComponentDefinition>())
            foreach (var m in def.DetectableOreMaterials)
                set.Add(m);
        var arr = set.ToImmutableArray();
        _ores = arr;
        Log.Write($"Ore types: {arr.Length}.");
        return arr;
    }

    // ------------------------------------------------------------------ status

    private static void Publish()
    {
        ScoutBus.Status = new ScoutStatus(Mission.Phase, Mission.Headline, Mission.Detail, Mission.Surveyed,
            Mission.KnownInRange, Mission.Markers, Mission.AlreadyMarked, _fuelPercent, Mission.GridName);
    }
}
