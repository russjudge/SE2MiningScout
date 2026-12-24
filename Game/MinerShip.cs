using Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Mathematics;
using SE2Core;

namespace SE2MiningScout.Game;

/// <summary>
/// One mining drone at work: flies it through <see cref="ShipControl"/>, works its drills, connector and cargo
/// through <see cref="MinerGear"/>, and gets its mission the scans it asks for.
/// Server scene thread only. Nothing in here is shared with the other miners except the board.
/// </summary>
internal sealed class MinerShip : IDrone
{
    private readonly Session _server;
    private readonly MinerMission _mission;
    private readonly ShipProbe _probe;
    private readonly ShipControl _control;
    private readonly MinerGear _gear;
    private readonly DrillRig _rig;
    private double _nextSlowCheck, _nextScanTry, _nextReadTry, _nextLog, _nextCargo, _nextUnload;
    private double _drillsDownSince;
    private MinerPhase _loggedPhase;
    private bool _wasDocked, _pulling, _ended;
    private (double Percent, double OreKg) _cargo;
    private string? _unloadProblem;
    private Vector3D _position;
    private double _speed;
    private MinerPhase _phase;
    private DateTime _phaseSince;
    private MinerSettings _settings = MinerSettings.Default;

    // The dock it started on, and how it sat there, in the dock's own frame (the dock may be a ship that moves).
    private Entity? _dock;
    // The ship's own grids as they were when it last flew free: docked, the dock's would count as its own too.
    private readonly HashSet<Entity> _ownGrids = new();
    private Vector3D _dockPosition, _dockNose, _dockUp, _dockOut;
    private readonly Vector3 _middle;   // the point of the ship that is flown, grid local: see ShipControl.Middle

    /// <summary>Different for every start, so answers to an earlier one are recognised.</summary>
    public int Flight { get; } = Flights.Next();
    public int Number => _mission.Number;
    public string Name { get; private set; }
    public Entity Entity { get; }
    public CubeGridComponent Grid { get; }
    /// <summary>At work, also while it sits on its dock waiting for something.</summary>
    public bool Flying => _mission.Active;
    public ScoutTrack Track => _mission.Track;
    public IReadOnlyCollection<Entity> Grids => _probe.Own;
    /// <summary>Something the player should know about this ship although it started.</summary>
    public string? Note { get; private set; }

    private MinerShip(Session server, Entity entity, CubeGridComponent grid, string name, int number, MinerBoard board, ShipProbe probe, MinerGear gear, DrillRig rig, Vector3 middle)
    {
        _middle = middle;
        _server = server;
        Entity = entity;
        Grid = grid;
        Name = name;
        _probe = probe;
        _gear = gear;
        _rig = rig;
        _mission = new MinerMission(number, board, rig);
        _control = new ShipControl(entity, grid, () => Tag);
    }

    private string Tag => $"Miner {Number - Drones.FirstMiner + 1} \"{Name}\"";

    /// <summary>Puts a ship to work, or says why that can't be done.</summary>
    /// <param name="resume">The work it was doing when the world was saved, to pick up instead of starting afresh.</param>
    public static MinerShip? Launch(Session server, Entity entity, CubeGridComponent grid, string name, int number, MinerBoard board,
                                    IReadOnlyCollection<IDrone> others, double now, out string? why, MinerSave? resume = null)
    {
        string tag = $"Miner {number - Drones.FirstMiner + 1} \"{name}\"";
        var gear = new MinerGear(entity, grid, () => tag);
        gear.Read(hull: true);
        DrillRig? rig = null;
        Vector3 middle = ShipControl.Middle(entity);
        why = !ShipControl.TryRead(entity, middle, out var ship) ? "couldn't read the ship's physics"
            : gear.Problem ?? (rig = gear.Rig(middle)).Problem ?? ShipControl.MissingThrust(ship);
        if (why != null || rig == null)
            return null;
        var probe = new ShipProbe(server, entity, grid, middle);
        try
        {
            var holding = gear.Holding;
            probe.Refresh(others, shipOnly: holding != null);
            why = holding == null && probe.AttachedToStation ? "it is attached to a station, but not by a connector of its own - undock it, or dock it connector to connector"
                : others.Any(o => o.Grids.Any(probe.Own.Contains)) ? "it is attached to a drone that is out" : null;
            if (why != null)
            {
                probe.Dispose();
                return null;
            }
            var miner = new MinerShip(server, entity, grid, name, number, board, probe, gear, rig, middle)
            {
                _drillsDownSince = now,
                _nextSlowCheck = now + 1 + number % 10 * 0.1,   // not all in the same tick
            };
            try { miner.Begin(ship, holding, now, resume); }
            catch
            {
                miner.End("it couldn't start");   // lets go of the ship again
                throw;
            }
            return miner;
        }
        catch
        {
            probe.Dispose();
            throw;
        }
    }

    private void Begin(ShipState ship, ConnectorComponent? holding, double now, MinerSave? resume)
    {
        ship.Nose = _rig.Nose;
        _control.Setup();
        _control.BaselineDamage();
        _control.ReadFuel();
        _settings = MinerSettingsStore.For(Name);
        _cargo = _gear.Cargo();
        _wasDocked = holding != null;
        if (resume != null)
        {
            Continue(ship, holding, now, resume);
            return;
        }
        if (holding != null)
            RememberDock(holding, ship);
        _mission.Start(ship, Name, now, Senses(holding != null));
        Remember(ship);

        string hole = _rig.DigsRoom ? $"wider than the hole it mines: backs up to dig itself room, can mine {_rig.Advance:0.#} m past where it dug, digs at most {_rig.Spacing:0.#} m apart"
            : _rig.FitsMine ? "fits the hole it mines" : "might not fit the hole it mines";
        Log.Write($"{Tag} started at {Asteroids.Fmt(ship.Position)}, {(holding != null ? "docked" : "not docked")}: mass {ship.Mass:0} kg, " +
                  $"fuel {_control.FuelPercent:0}%, {_control.Blocks} blocks, {_gear.Describe()}, cargo {_cargo.Percent:0}% ({_cargo.OreKg:0} kg ore). " +
                  $"{_rig.Drills} drill(s) cutting, most point ({_rig.Nose.X:0},{_rig.Nose.Y:0},{_rig.Nose.Z:0}); seen from the front: {_rig.Sizes}; " +
                  $"planned as a round hole of {2 * _rig.MineRadius:0.0} m mining / {2 * _rig.DigRadius:0.0} m digging; the ship {hole}. " +
                  $"Ores: [{string.Join(", ", _settings.Ores)}], home at {_settings.FullPercent:0}% full. Around it: {_probe.Summary}.");
        if (_rig.Warning != null)
        {
            Note = _rig.Warning;
            Log.Write($"{Tag}: {_rig.Warning}");
        }
        else if (_rig.DigsRoom)
            Note = $"This ship is wider than the hole its drills mine ({_rig.Sizes}), so it has to dig itself room, and digging destroys ore: " +
                   "expect it to bring home a third to a half of what is there. A narrower ship, or more drills side by side across its front, gets nearly all.";
        else if (holding == null)
            Note = _gear.HasConnector ? "It isn't docked, so it will come back to this spot and wait to be emptied. Dock it before Start and it docks and unloads by itself."
                : "It has no connector, so it will come back to this spot and wait to be emptied.";
    }

    /// <summary>Picks up the work it was doing when the world was saved.</summary>
    private void Continue(in ShipState ship, ConnectorComponent? holding, double now, MinerSave resume)
    {
        string dock = RestoreDock(resume, holding);
        _mission.Resume(resume, ship, Name, now, Senses(holding != null));
        Remember(ship);
        string hole = resume.Drilling is { } d ? $", hole {d.Bore + 1} of {d.Bores.Count}" : "";
        Log.Write($"{Tag} picked up where it was when the world was saved: {resume.Phase}{(resume.Job != null ? $" at asteroid {resume.Job.Rock.Key}" : "")}{hole}, " +
                  $"{(holding != null ? "docked" : "not docked")}, {dock}. {resume.Trips} load(s) brought home so far. " +
                  $"Fuel {_control.FuelPercent:0}%, cargo {_cargo.Percent:0}% ({_cargo.OreKg:0} kg ore). Around it: {_probe.Summary}.");
    }

    /// <summary>Finds the dock it had again: the grid its connector holds, else the grid of that name nearest to where
    /// the dock was.</summary>
    /// <returns>What became of it, for the log.</returns>
    private string RestoreDock(MinerSave s, ConnectorComponent? holding)
    {
        if (s.Dock is not { } saved)
            return "it has no dock";
        Entity? dock = null;
        if (holding?.GetConnectedRoot() is Entity root && root.TryGet<CubeGridComponent>()?.DisplayName.ToString() == saved.Grid.Name)
            dock = root;
        dock ??= SavedShips.Find(_server, saved.Grid, new HashSet<Entity> { Entity })?.Entity;
        if (dock == null)
        {
            Log.Write($"{Tag}: its dock \"{saved.Grid.Name}\" wasn't found near {Asteroids.Fmt(saved.Grid.Origin.ToD())}.");
            return $"its dock \"{saved.Grid.Name}\" wasn't found, so it can't dock again";
        }
        _dock = dock;
        _dockPosition = saved.Position.ToD();
        _dockNose = saved.Nose.ToD();
        _dockUp = saved.Up.ToD();
        _dockOut = saved.Out.ToD();
        _gear.HomeConnector = holding ?? (s.HomeConnector is V3 at ? _gear.ConnectorAt(at.ToD()) : null);
        return $"its dock \"{saved.Grid.Name}\" found{(_gear.HomeConnector == null ? ", but not the connector it docks with: any of its connectors will do" : "")}";
    }

    /// <summary>Its work, for the missions file, with which ship it is, where it docks and with which connector.</summary>
    public MinerSave Save()
    {
        var s = _mission.Save();
        s.Ship = new ShipRef { Name = Name, Origin = V3.Of(_position), Speed = _speed };
        if (DockNow(out _) != null && _dock is { } dock)
        {
            ShipControl.Origin(dock, out var at, out double speed);
            s.Dock = new DockSave
            {
                Grid = new ShipRef { Name = dock.TryGet<CubeGridComponent>()?.DisplayName.ToString() ?? "", Origin = V3.Of(at), Speed = speed },
                Position = V3.Of(_dockPosition),
                Nose = V3.Of(_dockNose),
                Up = V3.Of(_dockUp),
                Out = V3.Of(_dockOut),
            };
        }
        if (_gear.HomeConnector is { } connector)
            s.HomeConnector = V3.Of(_gear.LocalOf(connector));
        return s;
    }

    /// <summary>The dock is the grid its connector holds; "out" is the way its connector faces away from.</summary>
    private void RememberDock(ConnectorComponent holding, in ShipState ship)
    {
        Entity dock = holding.GetConnectedRoot();
        WorldTransform at = dock.Data.GetWorldTransform();
        Vector3D outward = -(Vector3D)Vector3.Transform(holding.GridSpaceUnitPivot.Forward, ship.Orientation);
        // The other connector's block lies on the dock's side of ours: if the pivot says otherwise, believe the blocks.
        if (holding.ConnectedEntity is Entity theirs)
        {
            Vector3D between = holding.Entity.Data.GetWorldTransform().Position - theirs.Data.GetWorldTransform().Position;
            if (between.Length() > 0.05 && Vector3D.Dot(between, outward) < 0)
            {
                Log.Write($"{Tag}: the connector's pivot points away from the dock; going by where the two connectors are.");
                outward = -outward;
            }
        }
        var attitude = ship.Attitude;
        _dock = dock;
        _dockPosition = WorldTransform.TransformInv(ship.Position, at);
        _dockNose = WorldTransform.TransformDirectionInv(attitude.Nose, at);
        _dockUp = WorldTransform.TransformDirectionInv(attitude.Up, at);
        _dockOut = WorldTransform.TransformDirectionInv(outward / outward.Length(), at);
        _gear.HomeConnector = holding;
        Log.Write($"{Tag}: docked to \"{dock.TryGet<CubeGridComponent>()?.DisplayName}\"; it leaves along ({outward.X:0.00},{outward.Y:0.00},{outward.Z:0.00}).");
    }

    /// <summary>Where its place on the dock is now, or null if it has none (any more).</summary>
    private Pose? DockNow(out Vector3D outward)
    {
        outward = default;
        if (_dock == null)
            return null;
        try
        {
            if (!_dock.Scene.IsEntityAlive(_dock.Data))
            {
                _dock = null;
                return null;
            }
            WorldTransform at = _dock.Data.GetWorldTransform();
            outward = WorldTransform.TransformDirection(_dockOut, at);
            return new Pose(WorldTransform.Transform(_dockPosition, at),
                new Attitude(WorldTransform.TransformDirection(_dockNose, at), WorldTransform.TransformDirection(_dockUp, at)));
        }
        catch (Exception ex)
        {
            Log.Write($"{Tag}: its dock is gone ({ex.Message}).");
            _dock = null;
            return null;
        }
    }

    private MinerSenses Senses(bool docked)
    {
        Pose? dock = DockNow(out Vector3D outward);
        return new MinerSenses(docked, dock, outward, _gear.DrillsBusy, _cargo.Percent, _cargo.OreKg, _unloadProblem,
            _control.FuelPercent, _control.Damage, _gear.Parts.Detector == PartState.Ready);
    }

    public void ReturnHome(string reason, double now) => _mission.ReturnHome(reason, now);

    /// <summary>One tick of work. Afterwards <see cref="Flying"/> tells whether it is still at it.</summary>
    public void Tick(double now, ScoutSettings settings, IReadOnlyCollection<IDrone> drones)
    {
        if (!ShipControl.TryRead(Entity, _middle, out var ship))
        {
            End("ship lost");
            return;
        }
        ship.Nose = _rig.Nose;
        Remember(ship);

        bool docked = _gear.Holding != null;
        // At once when it lets go of the dock or takes hold of it: docked, the dock would count as part of the ship.
        if (now >= _nextSlowCheck || docked != _wasDocked)
        {
            _nextSlowCheck = now + 1;
            _wasDocked = docked;
            Name = Grid.DisplayName.ToString();   // the player may have renamed it; the tab finds its miner by name
            _settings = MinerSettingsStore.For(Name);
            _gear.Read();
            docked = _gear.Holding != null;
            if (_gear.Parts.Core != PartState.Ready)
            {
                // Nothing flies the ship without its brain: let go of the stick, the dampeners stop it.
                Log.Write($"{Tag}: the Mining Core is {_gear.Parts.Core}, stopping.");
                End(_gear.Parts.Core == PartState.Missing ? "the Mining Core is gone - holding position" : $"{_gear.Parts.Problem} - holding position");
                return;
            }
            CheckDrills(now);
            _control.ReadFuel();
            _control.ReadDamage();
            _probe.Refresh(drones.Where(d => d != this && d.Flying), shipOnly: docked);
            if (!docked)
            {
                _ownGrids.Clear();
                foreach (var g in _probe.Own)
                    _ownGrids.Add(g);
            }
            _control.SetSpeedLimiter(off: true);
        }
        if (now >= _nextCargo)
        {
            _nextCargo = now + 0.25;
            _cargo = _gear.Cargo();
        }

        var cmd = _mission.Tick(ship, now, settings, _settings, Senses(docked),
            new Surroundings(_probe.ShipRadius, _probe.Others, _probe, drones.Where(d => d != this && d.Flying).Select(d => d.Track).ToList()));

        if (_mission.ScanRequest is AsteroidInfo target && now >= _nextScanTry)
        {
            _nextScanTry = now + 1;   // not loaded on the server yet: try again (the mission times out after 30 s)
            if (OreScan.TryStart(_server, target, Flight, forMiner: true))
                _mission.ScanStarted();
        }
        if (_mission.ReadRequest is { } read && now >= _nextReadTry)
        {
            _nextReadTry = now + 1;
            if (OreScan.TryRead(_server, read.Rock, read.Deposits, Flight))
                _mission.ReadStarted();
        }

        _gear.SetDrills(_mission.Drill, now);
        if (_mission.WantUndock)
            _gear.Undock(now);
        if (_mission.WantDock)
            _gear.TryDock(now);
        else if (_pulling)
            _gear.StopDocking();
        _pulling = _mission.WantDock;
        if (!_mission.WantUnload)
            _unloadProblem = null;
        else if (now >= _nextUnload)
        {
            _nextUnload = now + 1;
            var drone = new Dictionary<Entity, bool>();
            _unloadProblem = _gear.Unload(g => g == Entity || _ownGrids.Contains(g) || drones.Any(d => d.Grids.Contains(g)) || IsDrone(g, drone));
        }

        if (!_mission.Active)
        {
            End(null);
            return;
        }
        _control.Write(cmd);
        if (now >= _nextLog || _mission.Phase != _loggedPhase)
        {
            // Not much to say while it sits at home. Every change of what it is doing is said at once.
            _loggedPhase = _mission.Phase;
            _nextLog = now + (_mission.Phase is MinerPhase.Waiting or MinerPhase.Unloading ? 30 : 5);
            Log.Write($"{Tag} [{_mission.Phase}] {_mission.Headline} - {_mission.Detail} | turn err {cmd.AlignmentDeg:0} deg, move ({cmd.Move.X:0.00},{cmd.Move.Y:0.00},{cmd.Move.Z:0.00}), " +
                      $"drills {_mission.Drill}{(_gear.DrillsBusy ? " busy" : "")}, cargo {_cargo.Percent:0}% ({_cargo.OreKg:0} kg ore), fuel {_control.FuelPercent:0}% | {_mission.NavDebug}");
        }
    }

    /// <summary>A ship with a Scout Core or a Mining Core, at work or not: no ore goes there.</summary>
    private static bool IsDrone(Entity grid, Dictionary<Entity, bool> known)
    {
        if (!known.TryGetValue(grid, out bool drone))
            known[grid] = drone = grid.TryGet<CubeGridComponent>() is { } g && (MinerParts.HasCore(g) || ScoutParts.HasCore(g));
        return drone;
    }

    /// <summary>No drill, no mining: go home. Power can dip for a moment under full thrust, so being without
    /// them only counts after a few seconds.</summary>
    private void CheckDrills(double now)
    {
        // On its dock it doesn't need them: switched off or out of power there, it just waits.
        if (_gear.Drills > 0 || _mission.Phase is MinerPhase.Waiting or MinerPhase.Unloading or MinerPhase.Undocking)
        {
            _drillsDownSince = now;
            return;
        }
        if (now - _drillsDownSince < 5 || _mission.Phase is MinerPhase.Returning or MinerPhase.Docking)
            return;
        _drillsDownSince = now;
        Log.Write($"{Tag}: no drill works any more: {_gear.Problem}.");
        _mission.ReturnHome("its drills stopped working", now);
    }

    /// <returns>Whether the scan's finds are to be tagged.</returns>
    public bool ScanFinished(ScanResult r) => _mission.ScanFinished(r.Key, r.Deposits, r.Error, _settings);

    public void OreRead(OreReading r) => _mission.OreRead(r.Key, r.Ore, r.Error);

    /// <summary>It stops working: drills off, stick released, the ship let go of.</summary>
    /// <param name="reason">Why, if the mission didn't end by itself.</param>
    /// <param name="worldGone">The ship's world is no longer loaded: let go of everything in it without touching it.</param>
    public void End(string? reason, bool worldGone = false)
    {
        if (reason != null && _mission.Active)
            _mission.Stop(reason);
        if (_ended)
            return;
        _ended = true;
        Log.Write($"{Tag} finished: {_mission.Headline} - {_mission.Detail}");
        if (worldGone)
        {
            DropProbe();
            return;
        }
        _control.Release("the drills", () => _gear.SetDrills(DrillAction.None, double.MaxValue));
        _control.Release("the drills", () => MinerGear.StopDrills(Grid));   // any fitted since it last looked, too
        _control.Release("the connector", _gear.StopDocking);
        _control.Release(_probe);
    }

    /// <summary>Frees the shapes the physics engine keeps for the look-ahead. They outlive the world, and the game reports a
    /// crash as it quits if any are left. Nothing else is touched: a save on the way out still needs the mission.</summary>
    public void DropProbe() => _control.Release("the probe", _probe.Dispose);

    private void Remember(in ShipState ship)
    {
        // For the tab, which knows this ship by its name and where its grid is: the grid's own position and speed.
        ShipControl.Origin(Entity, out _position, out _speed);
    }

    public MinerStatus Status()
    {
        if (_mission.Phase != _phase)
        {
            _phase = _mission.Phase;
            _phaseSince = DateTime.UtcNow;
        }
        return new MinerStatus(Number, Name, _position, _speed, _phase, _phaseSince, _mission.Headline, _mission.Detail,
            string.Join(", ", _settings.Ores), _cargo.Percent, _control.FuelPercent, _mission.Trips);
    }
}
