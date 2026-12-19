using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.ResourceDistribution.Resources;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.Physicss;
using Keen.Game2.Simulation.WorldObjects.Movement;
using Keen.Game2.Simulation.WorldObjects.Shared.Movement;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Physics.Data;
using SE2Core;

namespace SE2MiningScout.Game;

/// <summary>
/// One scout ship in flight. Flies it by writing the same control input a pilot would (thrusters + gyros, so
/// fuel is really burnt), watches its fuel and damage, and scans asteroids for ore when its mission asks.
/// Server scene thread only. Nothing in here is shared with the other scouts except the survey board.
/// </summary>
internal sealed class ScoutShip
{
    private static readonly Guid HydrogenResource = new("a0e12811-7f81-4735-aef4-b74ef0c2d395");
    private static int _flights;

    private readonly Session _server;
    private readonly ScoutMission _mission;
    private readonly ShipProbe _probe;
    private readonly Dictionary<CubeBlockComponent, float> _integrity = new();
    private int _blocks;
    private double _nextSlowCheck, _nextScanTry, _nextLog;
    private double _fuelPercent = double.NaN;
    private string? _damage;
    private ScoutParts _parts;
    private double _detectorDownSince;
    private bool _speedLogged, _speedFailed;
    private Vector3D _position;
    private double _speed;
    private ScoutPhase _phase;
    private DateTime _phaseSince;

    /// <summary>Different for every flight, so answers to an earlier one are recognised.</summary>
    public int Flight { get; } = ++_flights;
    public int Number => _mission.Number;
    public string Name { get; private set; }
    public Entity Entity { get; }
    public CubeGridComponent Grid { get; }
    public bool Flying => _mission.Flying;
    public ScoutTrack Track => _mission.Track;
    /// <summary>The ship with everything attached to it.</summary>
    public IReadOnlyCollection<Entity> Grids => _probe.Own;

    private ScoutShip(Session server, Entity entity, CubeGridComponent grid, string name, int number, SurveyBoard board, ShipProbe probe)
    {
        _server = server;
        Entity = entity;
        Grid = grid;
        Name = name;
        _probe = probe;
        _mission = new ScoutMission(number, board);
    }

    private string Tag => $"Scout {Number} \"{Name}\"";

    /// <summary>Sends a ship out, or says why that can't be done.</summary>
    public static ScoutShip? Launch(Session server, Entity entity, CubeGridComponent grid, string name, int number, SurveyBoard board,
                                    IReadOnlyCollection<ScoutShip> others, double now, out string? why)
    {
        var parts = ScoutParts.Read(grid);
        why = !TryRead(entity, out var ship) ? "couldn't read the ship's physics" : parts.Problem ?? MissingThrust(ship);
        if (why != null)
            return null;
        var probe = new ShipProbe(server, entity, grid);
        try
        {
            probe.Refresh(others);
            why = probe.AttachedToStation ? "it is attached to a station - undock it first"
                : others.Any(o => o.Grids.Any(probe.Own.Contains)) ? "it is attached to a scout that is flying" : null;
            if (why != null)
            {
                probe.Dispose();
                return null;
            }
            var scout = new ScoutShip(server, entity, grid, name, number, board, probe) { _parts = parts, _detectorDownSince = now, _nextSlowCheck = now + 1 + number % 10 * 0.1 };   // not all in the same tick
            try { scout.Begin(ship, now); }
            catch
            {
                scout.End("it couldn't start");   // lets go of the ship again
                throw;
            }
            return scout;
        }
        catch
        {
            probe.Dispose();
            throw;
        }
    }

    private void Begin(in ShipState ship, double now)
    {
        SetupShip();
        BaselineDamage();
        ReadFuel();
        _mission.Start(ship, Name, _probe.ShipRadius, now);
        Remember(ship);
        Log.Write($"{Tag} started at {Asteroids.Fmt(ship.Position)}: mass {ship.Mass:0} kg, " +
                  $"thrust +({ship.ThrustPositive.X:0},{ship.ThrustPositive.Y:0},{ship.ThrustPositive.Z:0}) " +
                  $"-({ship.ThrustNegative.X:0},{ship.ThrustNegative.Y:0},{ship.ThrustNegative.Z:0}) N, " +
                  $"fuel {_fuelPercent:0}%, {_blocks} blocks. Around it: {_probe.Summary}.");
    }

    public void ReturnHome(string reason, double now) => _mission.ReturnHome(reason, now);

    /// <summary>One tick of flying. Afterwards <see cref="Flying"/> tells whether it is still out.</summary>
    public void Tick(double now, ScoutSettings settings, IReadOnlyCollection<ScoutShip> flying)
    {
        if (!TryRead(Entity, out var ship))
        {
            End("ship lost");
            return;
        }
        Remember(ship);

        if (now >= _nextSlowCheck)
        {
            _nextSlowCheck = now + 1;
            Name = Grid.DisplayName.ToString();   // the player may have renamed it; the tab finds its scout by name
            _parts = ScoutParts.Read(Grid);
            if (_parts.Core != PartState.Ready)
            {
                // Nothing flies the ship without its brain: let go of the stick, the dampeners stop it.
                Log.Write($"{Tag}: the Scout Core is {_parts.Core}, ending the flight.");
                End(_parts.Core == PartState.Missing ? "the Scout Core is gone - holding position" : $"{_parts.Problem} - holding position");
                return;
            }
            CheckDetector(now);
            ReadFuel();
            ReadDamage();
            _probe.Refresh(flying.Where(s => s != this && s.Flying));
            SetSpeedLimiter(off: true);
        }

        var cmd = _mission.Tick(ship, now, settings, _fuelPercent, _damage,
            new Surroundings(_probe.ShipRadius, _probe.Others, _probe, flying.Where(s => s != this && s.Flying).Select(s => s.Track).ToList()));

        if (_mission.ScanRequest is AsteroidInfo target && now >= _nextScanTry)
        {
            _nextScanTry = now + 1;   // not loaded on the server yet: try again (the mission times out after 30 s)
            if (OreScan.TryStart(_server, target, Flight))
                _mission.ScanStarted();
        }

        if (!_mission.Flying)
        {
            End(null);
            return;
        }
        WriteControl(cmd);
        if (now >= _nextLog)
        {
            _nextLog = now + 5;
            Log.Write($"{Tag} [{_mission.Phase}] {_mission.Headline} - {_mission.Detail} | turn err {cmd.AlignmentDeg:0} deg, move ({cmd.Move.X:0.00},{cmd.Move.Y:0.00},{cmd.Move.Z:0.00}), fuel {_fuelPercent:0}% | {_mission.NavDebug}");
        }
    }

    public void ScanFinished(ScanResult r, double now) => _mission.ScanFinished(r.Key, r.Finds?.Count ?? 0, r.Error, now);

    public void MarkersHandled(MarkerResult m) => _mission.MarkersHandled(m.Added, m.Already);

    /// <summary>The flight is over: release the stick so the last input doesn't stick, and let go of the ship.</summary>
    /// <param name="reason">Why, if the mission didn't end by itself.</param>
    /// <param name="worldGone">The ship's world is no longer loaded: let go of everything in it without touching it.</param>
    public void End(string? reason, bool worldGone = false)
    {
        if (reason != null && _mission.Flying)
            _mission.Stop(reason);
        Log.Write($"{Tag} finished: {_mission.Headline} - {_mission.Detail}");
        if (worldGone)
            return;
        Release("the stick", () => WriteControl(default));
        Release("the speed limiter", () => SetSpeedLimiter(off: false));
        Release("the physics", () => PhysicsOf(Entity)?.SetAlwaysActive(false));
        Release("the probe", _probe.Dispose);
    }

    /// <summary>Each on its own: one that fails must not keep the others from happening.</summary>
    private void Release(string what, Action action)
    {
        try { action(); }
        catch (Exception ex) { Log.Write($"{Tag}: couldn't release {what}: {ex.Message}"); }
    }

    /// <summary>
    /// The game saves a ship's stick input and boost with it, so a ship that was out scouting when the world was
    /// saved comes back still pushing, with nobody flying it. Scouts don't survive a save: let go of it.
    /// </summary>
    /// <returns>Whether there was anything to let go of.</returns>
    public static bool ReleaseLeftover(Entity entity)
    {
        bool held = false;
        var data = entity.Data;
        if (data.TryGet<ControlData>(out var stick) && (stick.Movement.Length() > 0 || stick.Rotation.Length() > 0))
        {
            held = true;
            Quaternion? noRotation = null;
            data.UpdateControlData(default(MovementInputs), in noRotation, true);
        }
        if (entity.TryGet<GridSpeedLimitComponent>() is { BoostEnabled: true } limiter)
        {
            held = true;
            limiter.BoostEnabled = false;
        }
        return held;
    }

    private void Remember(in ShipState ship)
    {
        _position = ship.Position;
        _speed = ship.Velocity.Length();
    }

    public ScoutStatus Status()
    {
        if (_mission.Phase != _phase)
        {
            _phase = _mission.Phase;
            _phaseSince = DateTime.UtcNow;
        }
        return new ScoutStatus(Number, Name, _position, _speed, _phase, _phaseSince, _mission.Headline, _mission.Detail, _mission.Surveyed,
            _mission.Share, _mission.Markers, _mission.AlreadyMarked, _fuelPercent);
    }

    /// <summary>It can only avoid things if it can push (and so brake) in every direction.</summary>
    private static string? MissingThrust(in ShipState ship)
    {
        Vector3 p = ship.ThrustPositive, n = ship.ThrustNegative;
        if (p.Length() + n.Length() <= 0)
            return "this ship has no working thrusters";
        var missing = new List<string>();
        if (n.Z <= 0) missing.Add("forward");
        if (p.Z <= 0) missing.Add("backward (brakes)");
        if (n.X <= 0) missing.Add("left");
        if (p.X <= 0) missing.Add("right");
        if (p.Y <= 0) missing.Add("up");
        if (n.Y <= 0) missing.Add("down");
        return missing.Count == 0 ? null : $"no working thruster pushes the ship {string.Join(", ", missing)} - it needs all six to avoid collisions";
    }

    private void SetupShip()
    {
        var data = Entity.Data;
        if (!data.TryGet<DampeningData>(out _))
            data.Set<DampeningData>(default);  // inertia dampeners on: axes with no input brake
        data.TryRemove<RelativeDampeningData>();
        PhysicsOf(Entity)?.SetAlwaysActive(true);
        SetSpeedLimiter(off: true);
    }

    /// <summary>
    /// A ship with a cockpit keeps itself to 20 m/s unless the pilot holds the boost key. While the scout flies,
    /// its cruise speed setting is what counts, so it holds that key. Once a second, as a pilot leaving the
    /// cockpit lets go of it.
    /// </summary>
    private void SetSpeedLimiter(bool off)
    {
        if (_speedFailed)
            return;
        try
        {
            if (Entity.TryGet<GridSpeedLimitComponent>() is not { } limiter)
                return;
            if (!_speedLogged)
            {
                _speedLogged = true;
                Log.Write($"{Tag}: speed limiter {(limiter.SpeedLimitEnabled ? $"at {limiter.SpeedLimit:0} m/s, lifted during the flight" : "off")}.");
            }
            if (limiter.BoostEnabled != off)
                limiter.BoostEnabled = off;
        }
        catch (Exception ex)
        {
            _speedFailed = true;
            Log.Write($"{Tag}: the speed limiter can't be set, so it may fly slower than its cruise speed: {ex.Message}");
        }
    }

    private static GridPhysicsComponent? PhysicsOf(Entity e)
    {
        foreach (var c in e.Components)
            if (c is GridPhysicsComponent p)
                return p;
        return null;
    }

    // ------------------------------------------------------------------ flying

    private static bool TryRead(Entity e, out ShipState ship)
    {
        ship = default;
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

    private void WriteControl(FlightCommand cmd)
    {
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
        Entity.Data.UpdateControlData(in inputs, in noRotation, true);
    }

    // ------------------------------------------------------------------ fuel, damage, ore detector

    /// <summary>No Ore Detector, no survey: go home. Power can dip for a moment under full thrust, so being
    /// without it only counts after a few seconds.</summary>
    private void CheckDetector(double now)
    {
        if (_parts.Detector == PartState.Ready)
        {
            _detectorDownSince = now;
            return;
        }
        if (_mission.Phase == ScoutPhase.Returning || (_parts.Detector == PartState.Off && now - _detectorDownSince < 5))
            return;
        Log.Write($"{Tag}: the Ore Detector is {_parts.Detector}: returning.");
        _mission.ReturnHome("the Ore Detector stopped working", now);
    }

    private void ReadFuel()
    {
        double h2 = 0, h2Max = 0, el = 0, elMax = 0;
        Grid.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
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

    private void BaselineDamage()
    {
        _integrity.Clear();
        Grid.VisitAllBlocksWithComponent<CubeBlockComponent>(b => _integrity[b] = b.HealthIntegrity, false);
        _blocks = _integrity.Count;
    }

    private void ReadDamage()
    {
        if (_damage != null)
            return; // latched: once damaged, the mission is already heading home
        int count = 0;
        string? hit = null;
        Grid.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
        {
            count++;
            if (hit != null)
                return;
            if (b.IsDestroyed)
                hit = "a block was destroyed";
            else if (_integrity.TryGetValue(b, out float before) && b.HealthIntegrity < before - Math.Max(0.001f, before * 0.002f))
                hit = "a block was damaged";
        }, false);
        if (hit == null && count < _blocks)
            hit = $"{_blocks - count} block(s) lost";
        if (hit != null)
        {
            _damage = hit;
            Log.Write($"{Tag}: damage detected: {hit}.");
        }
    }
}
