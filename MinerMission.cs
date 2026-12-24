using Keen.VRage.Library.Mathematics;
using SE2Core;

namespace SE2MiningScout;

internal enum DrillAction { None, Mine, Dig }

/// <summary>Where a ship is and how it is turned.</summary>
internal readonly record struct Pose(Vector3D Position, Attitude Attitude);

/// <summary>What the Game\ side reads off a miner every tick.</summary>
/// <param name="Docked">Its connector holds on to a dock.</param>
/// <param name="Dock">Where it docks: the place and attitude it had on the dock it started from. Null if it didn't start on one.</param>
/// <param name="DockOut">Unit vector from that dock out into the open.</param>
/// <param name="DrillsBusy">There is something in front of the drills that they are working on.</param>
/// <param name="CargoPercent">How full its ore space is.</param>
/// <param name="OreKg">Ore aboard.</param>
/// <param name="UnloadProblem">Why ore can't be moved to the dock right now, or null.</param>
/// <param name="Detector">It has a working Ore Detector, so it may look at asteroids nobody has tagged.</param>
internal readonly record struct MinerSenses(
    bool Docked, Pose? Dock, Vector3D DockOut, bool DrillsBusy, double CargoPercent, double OreKg, string? UnloadProblem,
    double FuelPercent, string? Damage, bool Detector);

/// <summary>Ore as a scan reports it: one entry per ore and 32 m block of the asteroid, at the middle of the ore in that block.</summary>
internal readonly record struct Deposit(string Ore, Vector3D Position);

/// <summary>
/// One mining drone's brain, on plain data. Runs on the server tick: each tick it gets the ship's state and what
/// the Game\ side read off the ship, and returns the stick input; what the drills and the connector should do is in
/// <see cref="Drill"/>, <see cref="WantUndock"/>, <see cref="WantDock"/> and <see cref="WantUnload"/>.
///
/// The round it makes, over and over: wait at home for work -> undock -> fly to an asteroid with ore it wants ->
/// scan it and read where exactly the ore is -> drill parallel holes through the ore (mining where there is ore,
/// only digging on the way to it) -> when the cargo is nearly full, fly home -> dock -> unload -> and out again.
/// Travelling uses the scouts' <see cref="Navigator"/>; in and out of the rock, and on and off the dock, it
/// follows a straight line at a fixed attitude.
/// </summary>
internal sealed class MinerMission
{
    private const double Standoff = 80;           // m beyond the asteroid's surface to stop for the scan
    private const double SearchSeconds = 4;       // after the start, until the asteroid and marker lists are in
    private const double ScanTimeoutSeconds = 30;
    private const double BodyReach = 45;          // deposits this close together are mined as one body of ore
    private const double SameBody = 25;           // a body this close to one it gave up on is that one
    private const int MinVoxels = 12;             // less ore than this isn't worth a hole
    private const double Step = 0.5;              // m the drills move on once what is in front of them is gone
    private const double SettleSeconds = 0.6;     // after switching the drills, until they report what is in front of them
    private const double ClearSeconds = 0.35;     // nothing in front of the drills for this long: gone
    private const double BoreSpeed = 0.5, TunnelSpeed = 3, LineSpeed = 6, DockSpeed = 0.5;
    private const double StageBack = 12;          // m back from the rock between two holes
    private const int BlockedHoles = 3;           // so many holes running that the hull doesn't get into: this ore is given up
    private const double StallSeconds = 60;       // a hole that doesn't get deeper for this long is given up
    private const double StuckSeconds = 3;        // held up short of where the drills have cleared: something is in the hull's way
    private const double BackOff = 1.2;           // m back from the front of the hole to dig room: ahead, a dig takes little more than was mined
    private const double EmptyKg = 1;
    private const double JobCheckSeconds = 3;
    private const double FuelToLeave = 2;         // percent above the return level before it goes out again
    private const int DockTries = 3;
    private const double RetrySeconds = 600;      // an asteroid it couldn't get to or scan gets another try after this long
    private const double ResumeSettleSeconds = 2; // after a load, at least this long before going on: the asteroid list comes in
    private const double ResumeWaitSeconds = 20;  // ... or this long if their sizes aren't in yet

    private enum After { NextBore, Resurvey, GoHome }

    private readonly MinerBoard _board;
    private readonly Navigator _nav;
    private readonly DrillRig _rig;
    private readonly HashSet<string> _skipped = new();                  // asteroids it couldn't get to or scan
    private readonly List<Vector3D> _gaveUp = new();                    // ore at this asteroid it couldn't get at
    private MinerJob? _job;
    private Pose _start;                                                // where it was when it was started
    private bool _hasDock;
    private double _backOff = 10;                                       // m from the dock to where it turns and waits
    private bool _backOffKnown, _homeChecked, _everLeft, _carrying, _looked;
    private double _skippedAt;
    private string? _waiting;                                           // why it is waiting for ore, worked out at each look for a job
    private Vector3D? _homeGate;
    private bool _goHome, _finishing;
    private string _reason = "";
    private double _phaseStart, _nextJobCheck, _travelDeadline;
    private Vector3D? _park;
    private (string Key, Vector3D Center, double Radius, int Blocks) _parkFor;
    private double? _restedSince;

    // Surveying
    private bool _scanRequested, _readRequested;
    private (IReadOnlyList<Deposit>? Deposits, string? Error)? _scan;
    private (IReadOnlyList<Vector3D>? Ore, string? Error)? _read;
    private List<Deposit>? _body;
    private (Vector3D Centre, int Voxels)? _lastBody;
    private string _bodyOres = "";

    // Drilling
    private BorePlan? _plan;
    private OreField? _ore;
    private IReadOnlyList<Vector3D>? _orePoints;   // what _ore was made from, for the missions file
    private double[]? _oreSaved;                   // ... as it is written there, worked out once per body of ore
    private int _bore;
    private bool _lined;                    // on the hole's line (else: flying to its far end, out in the open)
    private Attitude _attitude;
    private Vector3D _toolOffset, _line;    // _line: where the ship is when the drills are on the plan's plane
    private double _gateZ, _stageZ, _touchZ, _targetZ;   // metres along the hole from that plane
    private double _dugZ, _roomZ;           // where in this hole it last dug, and how far the drills can go before the hull needs more room
    private double? _roomAt;                // set while it is backing up to this spot to dig room
    private double _roomSince, _stuckZ;
    private int _heldUp;                    // times in this hole
    private int _blockedHoles;              // holes running that it had to leave because its hull didn't get in
    private double? _stuckSince;
    private After _after;
    private Vector3D? _nextLine;            // the next hole's line, taken up once out at the gate
    private DrillAction _action;
    private double _actionSince, _progressAt, _nextLook, _clear;
    private double? _clearSince;

    // Docking
    private int _dockStep, _dockTries;
    private double _stepStart;

    // Picked up after a load: holding until it knows its surroundings
    private bool _resuming;
    private double _resumeStart;

    public MinerMission(int number, MinerBoard board, DrillRig rig)
    {
        Number = number;
        _board = board;
        _rig = rig;
        _nav = new Navigator { Number = number };
    }

    /// <summary>101 for the first miner, and so on: every scout has right of way.</summary>
    public int Number { get; }
    public MinerPhase Phase { get; private set; } = MinerPhase.Idle;
    public string GridName { get; private set; } = "";
    public bool Active => Phase is not (MinerPhase.Idle or MinerPhase.Home or MinerPhase.Stopped);
    public ScoutTrack Track { get; private set; }
    public string Headline { get; private set; } = "Idle";
    public string Detail { get; private set; } = "";
    public int Trips { get; private set; }
    public string NavDebug => Phase is MinerPhase.Travelling or MinerPhase.Returning || (Phase == MinerPhase.Approaching && !_lined) ? _nav.Debug : "-";

    /// <summary>What the drills should be doing.</summary>
    public DrillAction Drill { get; private set; }
    /// <summary>Let go of the dock.</summary>
    public bool WantUndock { get; private set; }
    /// <summary>The dock is right in front of the connector: take hold of it.</summary>
    public bool WantDock { get; private set; }
    /// <summary>Move the ore to the dock.</summary>
    public bool WantUnload { get; private set; }

    /// <summary>Set while the asteroid needs an ore scan that hasn't been started.</summary>
    public AsteroidInfo? ScanRequest => Phase == MinerPhase.Surveying && !_resuming && !_scanRequested && _scan == null && _body == null ? _job?.Rock : null;
    public void ScanStarted() => _scanRequested = true;

    /// <summary>Set while it needs to know where exactly the ore of these deposits is.</summary>
    public (AsteroidInfo Rock, IReadOnlyList<Deposit> Deposits)? ReadRequest =>
        Phase == MinerPhase.Surveying && !_resuming && _body != null && !_readRequested && _read == null && _job != null ? (_job.Rock, _body) : null;
    public void ReadStarted() => _readRequested = true;

    /// <summary>Once, when it is switched on. A new start gets a new mission.</summary>
    public void Start(in ShipState ship, string gridName, double now, in MinerSenses senses)
    {
        GridName = gridName;
        _start = new Pose(ship.Position, ship.Attitude);
        _hasDock = senses.Docked && senses.Dock != null;
        Enter(MinerPhase.Waiting, now);
        _nextJobCheck = now + SearchSeconds;
        Headline = "Starting";
        Detail = "Looking for ore to mine...";
        Report(ship, 10, senses);
    }

    // ------------------------------------------------------------------ kept with saves

    /// <summary>What it is doing, for the missions file. The ship, its dock and its connector are added by the Game\ side.</summary>
    public MinerSave Save()
    {
        var s = new MinerSave
        {
            Number = Number,
            Phase = Phase,
            Trips = Trips,
            Reason = _reason,
            GoHome = _goHome,
            Finishing = _finishing,
            EverLeft = _everLeft,
            Carrying = _carrying,
            HomeChecked = _homeChecked,
            HomeGate = _homeGate is Vector3D gate ? V3.Of(gate) : null,
            BackOff = _backOff,
            BackOffKnown = _backOffKnown,
            HasDock = _hasDock,
            StartPosition = V3.Of(_start.Position),
            StartNose = V3.Of(_start.Attitude.Nose),
            StartUp = V3.Of(_start.Attitude.Up),
            Skipped = _skipped.ToList(),
            GaveUp = _gaveUp.Select(V3.Of).ToList(),
            Job = _job == null ? null : new JobSave { Rock = AsteroidSave.Of(Rock()), Prospect = _job.Prospect, Ores = _job.Ores.ToList() },
            LastBody = _lastBody is { } last ? V3.Of(last.Centre) : null,
            LastBodyVoxels = _lastBody?.Voxels ?? 0,
            DockTries = _dockTries,
        };
        if (_plan is { } plan && _orePoints != null && Phase is MinerPhase.Approaching or MinerPhase.Boring or MinerPhase.Retreating)
        {
            s.Drilling = new DrillingSave
            {
                Dir = V3.Of(plan.Dir),
                Centre = V3.Of(plan.Centre),
                Voxels = plan.Voxels,
                Bores = plan.Bores.Select(b => new BoreSave { Line = V3.Of(b.Line), From = b.From, To = b.To, Voxels = b.Voxels }).ToList(),
                Ore = _oreSaved ??= Flatten(_orePoints, plan.Centre),
                BodyOres = _bodyOres,
                Bore = _bore,
                Lined = _lined,
                Nose = V3.Of(_attitude.Nose),
                Up = V3.Of(_attitude.Up),
                ToolOffset = V3.Of(_toolOffset),
                Line = V3.Of(_line),
                GateZ = _gateZ,
                StageZ = _stageZ,
                TouchZ = _touchZ,
                TargetZ = _targetZ,
                DugZ = _dugZ,
                RoomZ = _roomZ,
                RoomAt = _roomAt,
                StuckZ = _stuckZ,
                HeldUp = _heldUp,
                BlockedHoles = _blockedHoles,
                After = _after.ToString(),
                NextLine = _nextLine is Vector3D next ? V3.Of(next) : null,
            };
        }
        return s;
    }

    private static double[] Flatten(IReadOnlyList<Vector3D> points, Vector3D centre)
    {
        var flat = new double[points.Count * 3];
        for (int i = 0; i < points.Count; i++)
        {
            Vector3D p = points[i] - centre;
            flat[3 * i] = Math.Round(p.X, 2);
            flat[3 * i + 1] = Math.Round(p.Y, 2);
            flat[3 * i + 2] = Math.Round(p.Z, 2);
        }
        return flat;
    }

    /// <summary>Instead of <see cref="Start"/>: picks up work that was under way when the world was saved - in the
    /// middle of a hole too. It holds still until it knows the asteroids around it again, then goes on. Its claim on
    /// the asteroid comes back with the board (<see cref="MinerBoard.Restore"/>).</summary>
    public void Resume(MinerSave s, in ShipState ship, string gridName, double now, in MinerSenses senses)
    {
        GridName = gridName;
        Trips = s.Trips;
        _reason = s.Reason;
        _goHome = s.GoHome;
        _finishing = s.Finishing;
        _everLeft = s.EverLeft;
        _carrying = s.Carrying;
        _homeChecked = s.HomeChecked;
        _homeGate = s.HomeGate?.ToD();
        _backOff = s.BackOff;
        _backOffKnown = s.BackOffKnown;
        _hasDock = s.HasDock;
        _start = new Pose(s.StartPosition.ToD(), new Attitude(s.StartNose.ToD(), s.StartUp.ToD()));
        _skipped.UnionWith(s.Skipped);
        _skippedAt = now;
        _gaveUp.AddRange(s.GaveUp.Select(v => v.ToD()));
        _job = s.Job == null ? null : new MinerJob(s.Job.Rock.ToInfo(), s.Job.Prospect, s.Job.Ores);
        _lastBody = s.LastBody is V3 last ? (last.ToD(), s.LastBodyVoxels) : null;
        _dockTries = s.DockTries;

        Phase = s.Phase;
        // In the rock without the plan it had: back to looking at the ore, which makes a new one from what is left.
        if (Phase is MinerPhase.Approaching or MinerPhase.Boring or MinerPhase.Retreating && (s.Drilling == null || !RestoreDrilling(s.Drilling)))
            Phase = MinerPhase.Surveying;
        // Work at an asteroid it no longer knows: home.
        if (Phase is MinerPhase.Undocking or MinerPhase.Travelling or MinerPhase.Surveying && _job == null)
            Phase = MinerPhase.Returning;
        _phaseStart = now;
        _nextJobCheck = now + SearchSeconds;
        _resuming = true;
        _resumeStart = now;
        Headline = "Resuming";
        Detail = "Picking up where it was when the world was saved";
        Report(ship, 10, senses);
    }

    private bool RestoreDrilling(DrillingSave d)
    {
        var bores = d.Bores.Select(b => new Bore(b.Line.ToD(), b.From, b.To, b.Voxels)).ToList();
        if (bores.Count == 0 || d.Bore < 0 || d.Bore >= bores.Count || d.Ore.Length < 3 || d.Ore.Length % 3 != 0)
            return false;
        Vector3D centre = d.Centre.ToD();
        var ore = new List<Vector3D>(d.Ore.Length / 3);
        for (int i = 0; i < d.Ore.Length; i += 3)
            ore.Add(centre + new Vector3D(d.Ore[i], d.Ore[i + 1], d.Ore[i + 2]));
        _plan = new BorePlan(d.Dir.ToD(), centre, bores, d.Voxels);
        _ore = new OreField(ore);
        _orePoints = ore;
        _oreSaved = d.Ore;
        _bodyOres = d.BodyOres;
        _bore = d.Bore;
        _lined = d.Lined;
        _attitude = new Attitude(d.Nose.ToD(), d.Up.ToD());
        _toolOffset = d.ToolOffset.ToD();
        _line = d.Line.ToD();
        _gateZ = d.GateZ;
        _stageZ = d.StageZ;
        _touchZ = d.TouchZ;
        _targetZ = d.TargetZ;
        _dugZ = d.DugZ;
        _roomZ = d.RoomZ;
        _roomAt = d.RoomAt;
        _stuckZ = d.StuckZ;
        _heldUp = d.HeldUp;
        _blockedHoles = d.BlockedHoles;
        _after = Enum.TryParse<After>(d.After, out var after) ? after : After.Resurvey;
        if (_after == After.NextBore && _bore + 1 >= bores.Count)
            _after = After.Resurvey;
        _nextLine = d.NextLine?.ToD();
        return true;
    }

    /// <summary>Holds still after the world has loaded until the asteroids around it are listed and measured again (at
    /// home there is no need), then goes on with what it was doing, timers started afresh.</summary>
    private FlightCommand Resumed(in ShipState ship, double now, in MinerSenses senses)
    {
        var hold = senses.Docked ? default : FlightController.Hold(ship);
        double waited = now - _resumeStart;
        bool atHome = Phase is MinerPhase.Waiting or MinerPhase.Unloading || (Phase == MinerPhase.Undocking && senses.Docked);
        bool known = _board.Known.Count > 0 && _board.Known.All(a => a.Measured);
        if (!atHome && (waited < ResumeSettleSeconds || (!known && waited < ResumeWaitSeconds)))
        {
            Headline = "Resuming";
            Detail = $"Picking up where it was when the world was saved - {_board.Known.Count} asteroid(s) known so far";
            return hold;
        }
        _resuming = false;
        Log.Write($"Miner {Number}: going on with {Phase}{(_job != null ? $" at asteroid {_job.Rock.Key}" : "")}" +
                  $"{(_plan != null && Phase is MinerPhase.Approaching or MinerPhase.Boring or MinerPhase.Retreating ? $", hole {_bore + 1} of {_plan.Bores.Count}" : "")} after {waited:0.0} s.");
        Enter(Phase, now);
        switch (Phase)
        {
            case MinerPhase.Approaching:
                _nextLook = 0;
                _clear = 0;
                break;
            case MinerPhase.Boring:
                // The drills start again from off, and get their settling time.
                _action = DrillAction.None;
                _actionSince = now;
                _clearSince = _stuckSince = null;
                _progressAt = now;
                _roomSince = now;
                break;
            case MinerPhase.Waiting or MinerPhase.Unloading:
                _nextJobCheck = now + SearchSeconds;
                break;
        }
        return hold;
    }

    /// <summary>Come home and stay there.</summary>
    public void ReturnHome(string reason, double now) => GoHome(reason, true, now);

    public void Stop(string reason)
    {
        _board.Release(Number);
        Quiet();
        _reason = reason;
        Phase = MinerPhase.Stopped;
        Headline = "Stopped";
        Detail = $"{reason} - {Tally}";
    }

    private string Tally => $"{Trips} load(s) brought home";

    /// <returns>Whether the scan's finds are to be tagged: the asteroid had no ore marker, and it has ore this miner wants.</returns>
    public bool ScanFinished(string key, IReadOnlyList<Deposit>? deposits, string? error, MinerSettings wanted)
    {
        if (Phase != MinerPhase.Surveying || key != _job?.Rock.Key || _scan != null)
            return false;
        _scan = (deposits, error);
        return deposits != null && _board.Untagged(key) && deposits.Any(d => wanted.Wants(d.Ore));
    }

    public void OreRead(string key, IReadOnlyList<Vector3D>? ore, string? error)
    {
        if (Phase == MinerPhase.Surveying && key == _job?.Rock.Key && _body != null && _read == null)
            _read = (ore, error);
    }

    public FlightCommand Tick(in ShipState ship, double now, ScoutSettings s, MinerSettings m, in MinerSenses senses, Surroundings around)
    {
        Drill = DrillAction.None;
        WantUndock = WantDock = WantUnload = false;
        var cmd = Decide(ship, now, s, m, senses, around);
        if (!Active)
            Quiet();
        Report(ship, around.ShipRadius, senses);
        return cmd;
    }

    private void Quiet()
    {
        Drill = DrillAction.None;
        WantUndock = WantDock = WantUnload = false;
    }

    private Vector3D HomePoint(in MinerSenses senses) =>
        _hasDock && senses.Dock is Pose dock ? dock.Position + senses.DockOut * _backOff : _start.Position;

    private Attitude HomeAttitude(in MinerSenses senses) => _hasDock && senses.Dock is Pose dock ? dock.Attitude : _start.Attitude;

    /// <summary>Tells the other drones where it is and where it is going.</summary>
    private void Report(in ShipState ship, double radius, in MinerSenses senses)
    {
        double speed = ship.Velocity.Length();
        bool parked = speed < 1.5;
        var lane = Phase is MinerPhase.Travelling or MinerPhase.Returning || (Phase == MinerPhase.Approaching && !_lined) ? _nav.Lane : default;
        Track = new ScoutTrack(Number, ship.Position, radius, parked ? Vector3D.Zero : (Vector3D)ship.Velocity / speed,
            parked ? 0 : Navigator.StopLength(ship), lane.Dir, lane.Length, HomePoint(senses));
    }

    private bool Away => Phase is MinerPhase.Travelling or MinerPhase.Surveying or MinerPhase.Approaching or MinerPhase.Boring or MinerPhase.Retreating;

    private FlightCommand Decide(in ShipState ship, double now, ScoutSettings s, MinerSettings m, in MinerSenses senses, Surroundings around)
    {
        if (s.ReturnOnDamage && senses.Damage != null && !_finishing && Phase != MinerPhase.Stopped)
            GoHome($"damage: {senses.Damage}", true, now);
        else if (Away && !_goHome)
        {
            if (!double.IsNaN(senses.FuelPercent) && senses.FuelPercent < s.ReturnFuelPercent)
                GoHome($"fuel low, {senses.FuelPercent:0}%", false, now);
            else if (senses.CargoPercent >= m.FullPercent)
                GoHome($"cargo {senses.CargoPercent:0}% full", false, now);
        }
        if (!_everLeft && Vector3D.Distance(ship.Position, _start.Position) > 30)
            _everLeft = true;
        if (_resuming && Active)
            return Resumed(ship, now, senses);

        var room = new Clearance(around.ShipRadius);

        switch (Phase)
        {
            case MinerPhase.Waiting:
            case MinerPhase.Unloading:
                return AtHome(ship, now, s, m, senses, room, around);

            case MinerPhase.Undocking:
                return Undock(ship, now, senses, room, around);

            case MinerPhase.Travelling:
            {
                var obstacles = _nav.WithBlockedSpots(Solid(around), now);
                var rock = Rock();
                var wanted = (rock.Key, rock.Center, rock.Radius, _nav.Blocks);
                if (_park == null || wanted != _parkFor)
                {
                    _parkFor = wanted;
                    _park = RoutePlanner.ParkPoint(ship.Position, new Obstacle(rock.Key, rock.Center, rock.Radius), Standoff, obstacles, room);
                    if (_park is Vector3D spot)
                        _travelDeadline = Math.Max(_travelDeadline, now + 300 + 4 * Vector3D.Distance(ship.Position, spot) / Math.Max(1, s.CruiseSpeed));
                }
                if (_nav.GaveUp && !_everLeft)
                {
                    Log.Write($"Miner {Number}: no way out from where it started ({_nav.Debug}); {Vector3D.Distance(ship.Position, _start.Position):0.0} m from its start, ship radius {around.ShipRadius:0.0} m.");
                    Stop("can't get away from the start - is it locked to something or boxed in?");
                    return FlightController.Hold(ship);
                }
                if (_park is not Vector3D park || _nav.GaveUp || now > _travelDeadline)
                {
                    Log.Write($"Miner {Number}: skipping asteroid {rock.Key}: {(_park == null ? "nowhere clear to stop" : _nav.GaveUp ? "no way through" : "took too long")} ({_nav.Debug}).");
                    Skip(rock.Key, now);
                    NextJob(ship, now, s, m, senses);
                    return FlightController.Hold(ship);
                }
                var cmd = _nav.Steer(ship, new Destination(park, 5, Face: rock.Center), s.CruiseSpeed, obstacles, around, now);
                double parkDist = Vector3D.Distance(ship.Position, park);
                Headline = _job!.Prospect ? "Flying to an asteroid nobody has tagged" : $"Flying to {string.Join(" and ", _job.Ores)}";
                Detail = WithNote($"{Math.Max(parkDist, _nav.DistanceLeft):0} m, {cmd.Speed:0} m/s");
                if (parkDist < 40 && cmd.Speed < 3)
                    Enter(MinerPhase.Surveying, now);
                return cmd;
            }

            case MinerPhase.Surveying:
                return Survey(ship, now, s, m, senses, room);

            case MinerPhase.Approaching:
                return Approach(ship, now, s, m, senses, around);

            case MinerPhase.Boring:
                return Bore(ship, now, senses);

            case MinerPhase.Retreating:
                return Retreat(ship, now, s, m, senses, room, around);

            case MinerPhase.Returning:
            {
                var solid = Solid(around);
                var obstacles = _nav.WithBlockedSpots(solid, now);
                Vector3D home = HomePoint(senses);
                FindHomeGate(home, solid, room, around);
                double homeDist = Vector3D.Distance(ship.Position, home);
                _restedSince = homeDist < 15 && ship.Velocity.Length() < 1 ? _restedSince ?? now : null;
                if (_restedSince != null && (homeDist < 3 || now - _restedSince > 5))
                {
                    if (_hasDock && senses.Dock != null)
                    {
                        _dockTries = 0;
                        Enter(MinerPhase.Docking, now);
                    }
                    else
                        Enter(MinerPhase.Waiting, now);
                    return FlightController.Hold(ship);
                }
                if (_nav.GaveUp)
                {
                    Stop($"the way home is blocked, holding {homeDist:0} m from the start - please fly it from here");
                    return FlightController.Hold(ship);
                }
                // Back the way it left if it started in a tight spot, and turned the way it was.
                var cmd = _nav.Steer(ship, new Destination(home, 2, _homeGate, home + HomeAttitude(senses).Nose * 1000), s.CruiseSpeed, obstacles, around, now);
                Headline = "Returning home";
                Detail = WithNote($"{_reason} - {Math.Max(homeDist, _nav.DistanceLeft):0} m, {cmd.Speed:0} m/s");
                return cmd;
            }

            case MinerPhase.Docking:
                return Dock(ship, now, senses);

            default:
                return FlightController.Hold(ship);
        }
    }

    private void Skip(string rock, double now)
    {
        _skipped.Add(rock);
        _skippedAt = now;
    }

    /// <summary>Everything known is an obstacle, as for the scouts. Built only in the phases that steer round things.</summary>
    private List<Obstacle> Solid(Surroundings around)
    {
        var solid = new List<Obstacle>(_board.Known.Count + around.Others.Count + 2 * around.Scouts.Count);
        foreach (var a in _board.Known)
            solid.Add(new Obstacle(a.Key, a.Center, a.Radius));
        solid.AddRange(around.Others.Where(o => _board.Find(o.Key) == null));
        foreach (var t in around.Scouts)
        {
            solid.Add(new Obstacle($"home{t.Number}", t.Home, t.Radius));
            if (t.Parked && Vector3D.Distance(t.Position, t.Home) > 1)
                solid.Add(new Obstacle($"scout{t.Number}", t.Position, t.Radius));
        }
        return solid;
    }

    private string WithNote(string text) => _nav.Note.Length > 0 ? $"{text}, {_nav.Note}" : text;

    private AsteroidInfo Rock() => _board.Find(_job!.Rock.Key) ?? _job.Rock;

    // ------------------------------------------------------------------ at home

    /// <summary>At the start point, on the dock or beside it: unload, then wait until there is something to do.</summary>
    private FlightCommand AtHome(in ShipState ship, double now, ScoutSettings s, MinerSettings m, in MinerSenses senses,
                                 Clearance room, Surroundings around)
    {
        // Docked, the dock holds the ship; beside it, the dampeners do.
        var cmd = senses.Docked ? default : FlightController.Hold(ship);
        bool ore = senses.OreKg > EmptyKg;
        Phase = ore && senses.Docked ? MinerPhase.Unloading : MinerPhase.Waiting;
        if (!ore && _carrying)
        {
            _carrying = false;
            Trips++;
        }
        if (ore)
        {
            WantUnload = senses.Docked;
            _carrying = true;
            if (_finishing && (!senses.Docked || senses.UnloadProblem != null))
                return Finish(cmd);
            Headline = senses.Docked ? (senses.UnloadProblem == null ? "Unloading" : "Waiting to unload") : "Waiting to be emptied";
            Detail = senses.Docked ? senses.UnloadProblem ?? $"{senses.OreKg:0} kg of ore to go"
                : $"{senses.OreKg:0} kg of ore aboard. It didn't start on a dock, so it can't unload by itself: empty it and it goes out again";
            return cmd;
        }
        if (_finishing)
            return Finish(cmd);
        _goHome = false;
        if (!double.IsNaN(senses.FuelPercent) && senses.FuelPercent < s.ReturnFuelPercent + FuelToLeave)
        {
            Headline = "Waiting for fuel";
            Detail = $"{senses.FuelPercent:0}% left; it goes out again above {s.ReturnFuelPercent + FuelToLeave:0}%";
            return cmd;
        }
        if (m.Ores.Count == 0)
        {
            Headline = "No ore chosen";
            Detail = "Tick the ores it should mine";
            return cmd;
        }
        if (senses.CargoPercent >= m.FullPercent)
        {
            Headline = "Cargo full";
            Detail = $"{senses.CargoPercent:0}% full of something that isn't ore - make room and it goes out";
            return cmd;
        }
        if (now >= _nextJobCheck)
        {
            _nextJobCheck = now + JobCheckSeconds;
            _looked = true;
            if (_skipped.Count > 0 && now - _skippedAt > RetrySeconds)
                _skipped.Clear();
            _job = _board.Next(Number, _start.Position, ship.Position, s.RangeMeters, m.Ores, senses.Detector, _skipped);
            if (_job != null)
            {
                Log.Write($"Miner {Number}: going to asteroid {_job.Rock.Key} {(_job.Prospect ? "to look for ore" : $"for {string.Join(", ", _job.Ores)}")}.");
                if (senses.Docked)
                    Enter(MinerPhase.Undocking, now);
                else
                    Leave(HomePoint(senses), now, room, around);
                return cmd;
            }
            _waiting = null;   // say afresh why
        }
        if (!_looked)
        {
            Headline = "Starting";
            Detail = "Looking for ore to mine...";
            return cmd;
        }
        Headline = "Waiting for ore";
        if (_waiting != null)
        {
            Detail = _waiting;
            return cmd;
        }
        var (withOre, unknown) = _board.Work(_start.Position, s.RangeMeters, m.Ores);
        Detail = _waiting = withOre > 0 ? (_skipped.Count > 0 ? $"It couldn't get to or read {_skipped.Count} asteroid(s) and will try again in a while; any other with its ore is another miner's"
                                                   : "Another miner is working the asteroid(s) with its ore") + $". {Tally}"
            : $"No {string.Join(" or ", m.Ores)} tagged within {s.RangeMeters:0} m" +
              (!senses.Detector ? " (with an Ore Detector it would look for some itself)" : unknown > 0 ? ", and other miners are looking at the rest" : ", and no asteroid is left to look at") +
              $". {Tally}";
        return cmd;
    }

    private FlightCommand Finish(FlightCommand cmd)
    {
        _board.Release(Number);
        Phase = MinerPhase.Home;
        Headline = "Back home";
        Detail = $"{_reason} - {Tally}";
        return cmd;
    }

    private FlightCommand Undock(in ShipState ship, double now, in MinerSenses senses, Clearance room, Surroundings around)
    {
        Headline = "Undocking";
        if (senses.Docked)
        {
            WantUndock = true;
            Detail = "Letting go of the dock";
            if (now - _phaseStart > 15)
                Stop("the connector won't let go of the dock - is it switched off?");
            return default;
        }
        Pose dock = senses.Dock ?? _start;
        if (!_backOffKnown)
        {
            // Straight out, as far as there is room, to where it can turn.
            _backOffKnown = true;
            _phaseStart = now;
            double want = Math.Max(8, around.ShipRadius * 1.5 + 4);
            _backOff = Math.Clamp(around.Probe.ClearOut(ship.Position, senses.DockOut, want + 2) - 1, 3, want);
            Log.Write($"Miner {Number}: backing {_backOff:0.0} m away from the dock before turning (it wants {want:0.0} m).");
        }
        var cmd = FlightController.FlyLine(ship, dock.Position, senses.DockOut, _backOff, 1.5, dock.Attitude);
        Detail = $"Backing away, {cmd.Distance:0.0} m to go";
        if (cmd.Distance < 0.75 || now - _phaseStart > 30)
            Leave(HomePoint(senses), now, room, around);
        return cmd;
    }

    /// <summary>Sets off for the asteroid of its job.</summary>
    private void Leave(Vector3D home, double now, Clearance room, Surroundings around)
    {
        if (!_homeChecked)
            FindHomeGate(home, Solid(around), room, around);
        _gaveUp.Clear();
        _lastBody = null;
        Enter(MinerPhase.Travelling, now);
    }

    /// <summary>If the start point is in a tight spot (on a dock, in a hangar), works out the clear way in and
    /// out once, while the ship is still there, so it comes back the same way.</summary>
    private void FindHomeGate(Vector3D home, List<Obstacle> solid, Clearance room, Surroundings around)
    {
        if (_homeChecked)
            return;
        _homeChecked = true;
        if (RoutePlanner.InTightSpot(home, solid, room))
            _homeGate = RoutePlanner.WayOut(home, solid, room, around.Probe);
    }

    private void GoHome(string reason, bool finishing, double now)
    {
        if (!Active)
            return;
        _finishing |= finishing;
        if (_goHome && !finishing)
            return;
        if (!_goHome || finishing)
            _reason = reason;
        _goHome = true;
        switch (Phase)
        {
            case MinerPhase.Boring:
                BeginRetreat(After.GoHome, now);
                break;
            case MinerPhase.Retreating:
                _after = After.GoHome;
                break;
            case MinerPhase.Approaching when _lined:
                _touchZ = double.MaxValue;
                BeginRetreat(After.GoHome, now);
                break;
            case MinerPhase.Undocking:
            case MinerPhase.Travelling:
            case MinerPhase.Surveying:
            case MinerPhase.Approaching:
                _board.Release(Number);
                Enter(MinerPhase.Returning, now);
                break;
        }
    }

    /// <summary>On to another asteroid, or home if there is none (or it has to go home anyway).</summary>
    private void NextJob(in ShipState ship, double now, ScoutSettings s, MinerSettings m, in MinerSenses senses)
    {
        _board.Release(Number);
        _job = _goHome ? null : _board.Next(Number, _start.Position, ship.Position, s.RangeMeters, m.Ores, senses.Detector, _skipped);
        if (_job != null)
        {
            Log.Write($"Miner {Number}: on to asteroid {_job.Rock.Key} {(_job.Prospect ? "to look for ore" : $"for {string.Join(", ", _job.Ores)}")}.");
            _gaveUp.Clear();
            _lastBody = null;
            Enter(MinerPhase.Travelling, now);
            return;
        }
        if (!_goHome)
            _reason = "nothing left to mine for now";
        Enter(MinerPhase.Returning, now);
    }

    // ------------------------------------------------------------------ finding the ore

    private FlightCommand Survey(in ShipState ship, double now, ScoutSettings s, MinerSettings m, in MinerSenses senses, Clearance room)
    {
        var rock = Rock();
        // Brake to a stop and keep the drills on the rock meanwhile.
        var cmd = FlightController.Fly(ship, ship.Position, rock.Center, 0, 0, 0);
        Headline = "Surveying the asteroid";
        Detail = _body == null ? "Looking for ore..." : "Measuring the ore...";
        if (now - _phaseStart > ScanTimeoutSeconds)
        {
            Log.Write($"Miner {Number}: the {(_body == null ? "scan" : "ore reading")} of {rock.Key} timed out.");
            Skip(rock.Key, now);
            NextJob(ship, now, s, m, senses);
            return cmd;
        }

        if (_body == null)
        {
            if (_scan is not { } scan)
                return cmd;
            if (scan.Deposits == null)
            {
                Log.Write($"Miner {Number}: scan of {rock.Key} failed: {scan.Error}.");
                Skip(rock.Key, now);
                NextJob(ship, now, s, m, senses);
                return cmd;
            }
            _board.Scanned(rock.Key, scan.Deposits.Select(d => d.Ore).Distinct());
            var bodies = Bodies(scan.Deposits.Where(d => m.Wants(d.Ore)).ToList());
            bodies.RemoveAll(b => _gaveUp.Any(g => Vector3D.Distance(g, Middle(b)) < SameBody));
            if (bodies.Count == 0)
            {
                // Nothing (left) of what it wants, or nothing it can get at.
                foreach (var ore in m.Ores)
                    _board.Spent(rock.Key, ore);
                Log.Write($"Miner {Number}: asteroid {rock.Key} has no {string.Join(" or ", m.Ores)} left to mine{(_gaveUp.Count > 0 ? $" ({_gaveUp.Count} bit(s) it couldn't get at)" : "")}.");
                NextJob(ship, now, s, m, senses);
                return cmd;
            }
            Vector3D at = ship.Position;
            _body = bodies.MinBy(b => Vector3D.Distance(Middle(b), at))!;
            _bodyOres = string.Join(" and ", _body.Select(d => d.Ore).Distinct());
            _readRequested = false;
            _read = null;
            return cmd;
        }

        if (_read is not { } read)
            return cmd;
        Vector3D middle = Middle(_body);
        int voxels = read.Ore?.Count ?? 0;
        bool same = _lastBody is { } last && Vector3D.Distance(last.Centre, middle) < SameBody && voxels > 0.9 * last.Voxels;
        var plan = read.Ore == null || voxels < MinVoxels || same ? null
            : BorePlanner.Plan(read.Ore, rock.Center, ship.Position, _rig.MineRadius - 0.1,
                               _rig.DigsRoom ? _rig.MineRadius + _rig.DigRadius : (_rig.MineRadius - 0.35) * Math.Sqrt(3));
        if (plan == null)
        {
            Log.Write($"Miner {Number}: leaving the {_bodyOres} at {Asteroid(middle, rock)}: " +
                      (read.Ore == null ? $"couldn't read it ({read.Error})" : voxels < MinVoxels ? $"only {voxels} m3 left" : $"the last round got hardly any of it ({voxels} m3 left)") + ".");
            _gaveUp.Add(middle);
            Enter(MinerPhase.Surveying, now);   // look again: there may be more
            return cmd;
        }
        _lastBody = (middle, voxels);
        _plan = plan;
        _blockedHoles = 0;
        _ore = new OreField(read.Ore!);
        _orePoints = read.Ore;
        _oreSaved = null;
        _attitude = ship.Attitude.Facing(plan.Dir);
        _toolOffset = _attitude.Offset(_rig.Tool);
        _bore = 0;
        Log.Write($"Miner {Number}: {voxels} m3 of {_bodyOres} at {Asteroid(middle, rock)}: {plan.Bores.Count} hole(s), " +
                  (_rig.DigsRoom ? $"backing up to dig itself room as it goes (it can mine {_rig.Advance:0.#} m past where it dug)"
                      : _rig.FitsMine ? "the ship fits the hole it mines" : "the ship might not fit the hole it mines: seeing how far it gets") + ".");
        SetLine(plan.Bores[0].Line - _toolOffset, rock, room);
        _lined = false;
        Enter(MinerPhase.Approaching, now);
        return cmd;
    }

    private static string Asteroid(Vector3D p, AsteroidInfo rock) => $"{Vector3D.Distance(p, rock.Center):0} m from the middle of {rock.Key}";

    private static Vector3D Middle(List<Deposit> body)
    {
        Vector3D sum = default;
        foreach (var d in body)
            sum += d.Position;
        return sum / body.Count;
    }

    /// <summary>Deposits that lie close together belong to one body of ore.</summary>
    private static List<List<Deposit>> Bodies(List<Deposit> deposits)
    {
        var bodies = new List<List<Deposit>>();
        foreach (var d in deposits)
        {
            var near = bodies.Where(b => b.Any(o => Vector3D.Distance(o.Position, d.Position) < BodyReach)).ToList();
            if (near.Count == 0)
            {
                bodies.Add(new List<Deposit> { d });
                continue;
            }
            near[0].Add(d);
            foreach (var other in near.Skip(1))
            {
                near[0].AddRange(other);
                bodies.Remove(other);
            }
        }
        return bodies;
    }

    /// <summary>Takes up a hole's line, and works out where on it the open begins.</summary>
    private void SetLine(Vector3D line, AsteroidInfo rock, Clearance room)
    {
        _line = line;
        Vector3D rel = line - rock.Center;
        double open = rock.Radius + room.Wide + 5;
        double along = Vector3D.Dot(rel, _plan!.Dir), disc = along * along - (Vector3D.Dot(rel, rel) - open * open);
        _gateZ = disc > 0 ? -along - Math.Sqrt(disc) : -along - open;
    }

    private double Z(in ShipState ship) => Vector3D.Dot(ship.Position - _line, _plan!.Dir);

    // ------------------------------------------------------------------ drilling

    /// <summary>To the far end of the hole's line, out in the open, and then along it until the rock is right ahead.</summary>
    private FlightCommand Approach(in ShipState ship, double now, ScoutSettings s, MinerSettings m, in MinerSenses senses, Surroundings around)
    {
        var plan = _plan!;
        var bore = plan.Bores[_bore];
        Headline = $"Lining up on the {_bodyOres}";
        if (!_lined)
        {
            Vector3D gate = _line + plan.Dir * _gateZ;
            if (_nav.GaveUp || now - _phaseStart > 600)
            {
                Log.Write($"Miner {Number}: can't get in front of the {_bodyOres} ({_nav.Debug}).");
                _gaveUp.Add(plan.Centre);
                _plan = null;
                Enter(MinerPhase.Surveying, now);
                return FlightController.Hold(ship);
            }
            var cmd = _nav.Steer(ship, new Destination(gate, 3, Face: gate + plan.Dir * 1000), s.CruiseSpeed, _nav.WithBlockedSpots(Solid(around), now), around, now);
            double dist = Vector3D.Distance(ship.Position, gate);
            Detail = WithNote($"hole {_bore + 1} of {plan.Bores.Count}, {Math.Max(dist, _nav.DistanceLeft):0} m");
            if (dist < 6 && cmd.Speed < 1.5)
            {
                // Turned as it happens to be now, so it needn't roll; the line goes where that puts the drills.
                _attitude = ship.Attitude.Facing(plan.Dir);
                _toolOffset = _attitude.Offset(_rig.Tool);
                SetLine(bore.Line - _toolOffset, Rock(), new Clearance(around.ShipRadius));
                _lined = true;
                _nextLook = 0;
                _clear = 0;
            }
            return cmd;
        }

        // Along the line, never faster than it can stop before the rock.
        if (now >= _nextLook)
        {
            _nextLook = now + 0.1;
            _clear = around.Probe.Clear(ship.Position, plan.Dir, 40, 0, out _);
        }
        double z = Z(ship), end = bore.To + 0.5;
        double speed = Math.Clamp(Math.Sqrt(2 * FlightController.BrakeAccel(ship, plan.Dir) * Math.Max(0, _clear - 3)), 0.3, LineSpeed);
        var fly = FlightController.FlyLine(ship, _line, plan.Dir, Math.Min(z + Math.Max(0, _clear - 1), end), speed, _attitude);
        Detail = $"hole {_bore + 1} of {plan.Bores.Count}, {Math.Max(0, bore.From - z):0} m to the ore";
        bool steady = fly.AlignmentDeg < 3 && Vector3D.Distance(ship.Position, _line + plan.Dir * z) < 0.4;
        if (steady && ((_clear < 1.5 && fly.Speed < 0.4) || z >= end - 0.2))
        {
            _touchZ = z;
            _stageZ = Math.Max(_gateZ, z - StageBack);
            _targetZ = z;
            _action = DrillAction.None;
            _dugZ = _stuckZ = double.NegativeInfinity;
            _heldUp = 0;
            _roomZ = z;                 // out here there is room; from here on, only where it has dug
            _roomAt = null;
            _clearSince = _stuckSince = null;
            _progressAt = now;
            Enter(MinerPhase.Boring, now);
        }
        return fly;
    }

    /// <summary>Into the rock a step at a time: the drills clear what is in front of them, then the ship moves up.</summary>
    private FlightCommand Bore(in ShipState ship, double now, in MinerSenses senses)
    {
        var plan = _plan!;
        var bore = plan.Bores[_bore];
        double z = Z(ship), end = bore.To + 0.5;

        // Ore where the drills are going: mine it. Just rock: dig, which is quicker and leaves the cargo for ore.
        bool ore = _ore!.Near(_line + _toolOffset + plan.Dir * _targetZ, _rig.Reach + 1);
        Headline = ore ? $"Mining {_bodyOres}" : "Digging to the ore";
        Detail = $"hole {_bore + 1} of {plan.Bores.Count}, {Math.Max(0, z - _touchZ):0} m deep, cargo {senses.CargoPercent:0}%";
        if (now - _progressAt > StallSeconds)
        {
            Log.Write($"Miner {Number}: hole {_bore + 1} doesn't get any deeper ({z - _touchZ:0.0} m in, drills {(senses.DrillsBusy ? "busy" : "idle")}): leaving it.");
            LeaveHole(now);
            return FlightController.FlyLine(ship, _line, plan.Dir, z, BoreSpeed, _attitude);
        }
        if (_roomAt is double spot)
            return MakeRoom(ship, now, senses, spot, z);

        // A ship too wide for the hole mining leaves has to dig itself room as well. Digging takes away the ore
        // in front of the drills too, so it doesn't dig where it mines: it mines on as far as its hull lets it,
        // then backs up and digs there (see BeginRoom).
        bool wide = _rig.DigsRoom;
        if (wide && !ore && _targetZ - _dugZ > _rig.Spacing + 0.01 && !double.IsNegativeInfinity(_dugZ))
        {
            // Back in plain rock after a stretch of ore: no gap in what it has dug.
            BeginRoom(_dugZ + _rig.Spacing, now);
            return MakeRoom(ship, now, senses, _roomAt!.Value, z);
        }
        SetAction(ore ? DrillAction.Mine : DrillAction.Dig, now);
        Drill = _action;
        bool idle = Idle(senses, now);
        bool there = Math.Abs(z - _targetZ) < 0.15;

        if (there && idle && now - _clearSince > ClearSeconds)
        {
            if (_action == DrillAction.Dig)
                Dug(_targetZ);
            double next = Math.Min(_targetZ + Step, end);
            if (_targetZ >= end - 0.01)
                LeaveHole(now);
            else if (wide && next > _roomZ + 0.01)
            {
                // The least far back that gives it room for the next step, further if that still leaves the
                // dug hole in one piece: the further back, the less of the ore ahead the dig takes with it.
                double least = next - _rig.Advance, most = double.IsNegativeInfinity(_dugZ) ? _targetZ : Math.Min(_targetZ, _dugZ + _rig.Spacing);
                BeginRoom(Math.Max(least, Math.Min(most, _targetZ - BackOff)), now);
            }
            else
            {
                _targetZ = next;
                _progressAt = now;
            }
            _stuckSince = null;
        }
        else if (!there && idle && Math.Abs(Vector3D.Dot(ship.Velocity, plan.Dir)) < 0.05)
        {
            // The drills see nothing more to do, and still the ship doesn't get to where they have cleared:
            // its hull is held up by rock they left. Digging clears a wider ball.
            _stuckSince ??= now;
            if (now - _stuckSince > StuckSeconds)
            {
                _stuckSince = null;
                if (z - _stuckZ < 0.75)
                {
                    Log.Write($"Miner {Number}: hole {_bore + 1}: the hull is held up again {z - _touchZ:0.0} m in: leaving it.");
                    if (++_blockedHoles >= BlockedHoles)
                    {
                        // The same every time: this ship doesn't get through the hole its drills cut here.
                        Log.Write($"Miner {Number}: its hull was held up in {_blockedHoles} holes running: it doesn't fit the hole its drills cut. Leaving the {_bodyOres} here.");
                        _gaveUp.Add(plan.Centre);
                        _roomAt = null;
                        BeginRetreat(After.Resurvey, now);
                    }
                    else
                        LeaveHole(now, blocked: true);
                }
                else
                {
                    if (++_heldUp == 1)
                        Log.Write($"Miner {Number}: hole {_bore + 1}: the hull is held up {z - _touchZ:0.0} m in: backing up to dig it room.");
                    _stuckZ = z;
                    BeginRoom(z - 1, now);
                }
            }
        }
        else
            _stuckSince = null;

        return FlightController.FlyLine(ship, _line, plan.Dir, _targetZ, BoreSpeed, _attitude);
    }

    private void SetAction(DrillAction want, double now)
    {
        if (want == _action)
            return;
        _action = want;
        _actionSince = now;
        _clearSince = null;
    }

    /// <summary>The drills have been on long enough to tell, and have nothing in front of them. Keeps since when.</summary>
    private bool Idle(in MinerSenses senses, double now)
    {
        if (senses.DrillsBusy || now - _actionSince < SettleSeconds)
        {
            _clearSince = null;
            return false;
        }
        _clearSince ??= now;
        return true;
    }

    private void Dug(double z)
    {
        _dugZ = Math.Max(_dugZ, z);
        _roomZ = Math.Max(_roomZ, z + _rig.Advance);
    }

    private void BeginRoom(double at, double now)
    {
        _roomAt = at;
        _roomSince = now;
        _stuckSince = null;
    }

    /// <summary>Backs up to a spot in the hole and digs there: that clears a ball wide enough for the hull.</summary>
    private FlightCommand MakeRoom(in ShipState ship, double now, in MinerSenses senses, double spot, double z)
    {
        bool there = Math.Abs(z - spot) < 0.15;
        SetAction(there ? DrillAction.Dig : DrillAction.None, now);
        Drill = _action;
        if (there && Idle(senses, now) && now - _clearSince > ClearSeconds)
        {
            Dug(spot);
            _roomAt = null;
            _progressAt = now;
        }
        else if (!there && now - _roomSince > 20)
        {
            Log.Write($"Miner {Number}: hole {_bore + 1}: can't back up to dig itself room: leaving it.");
            LeaveHole(now);
        }
        return FlightController.FlyLine(ship, _line, _plan!.Dir, spot, BoreSpeed, _attitude);
    }

    /// <param name="blocked">The hull didn't get in, and digging didn't help.</param>
    private void LeaveHole(double now, bool blocked = false)
    {
        _roomAt = null;
        if (!blocked)
            _blockedHoles = 0;
        if (_heldUp > 1)
            Log.Write($"Miner {Number}: hole {_bore + 1}: the hull was held up {_heldUp} times in all - the hole its drills mine is tighter than the ship.");
        BeginRetreat(_bore + 1 >= _plan!.Bores.Count ? After.Resurvey : After.NextBore, now);
    }

    private void BeginRetreat(After after, double now)
    {
        _after = after;
        _nextLine = null;
        Enter(MinerPhase.Retreating, now);
    }

    /// <summary>Back out of the hole: a little way for the next hole, all the way into the open to leave.</summary>
    private FlightCommand Retreat(in ShipState ship, double now, ScoutSettings s, MinerSettings m, in MinerSenses senses, Clearance room, Surroundings around)
    {
        var plan = _plan!;
        double z = Z(ship);
        bool far = _after != After.NextBore || _nextLine != null;
        double target = far ? _gateZ : _stageZ;
        var cmd = FlightController.FlyLine(ship, _line, plan.Dir, target, z > _touchZ - 2 ? TunnelSpeed : LineSpeed, _attitude);
        Headline = _after == After.GoHome ? "Leaving the asteroid" : "Backing out of the hole";
        Detail = _after == After.GoHome ? $"{_reason}, cargo {senses.CargoPercent:0}%" : $"hole {_bore + 1} of {plan.Bores.Count} done, cargo {senses.CargoPercent:0}%";
        if (Math.Abs(z - target) > 1 || cmd.Speed > 0.5)
            return cmd;

        switch (_after)
        {
            case After.GoHome:
                _plan = null;
                _board.Release(Number);
                Enter(MinerPhase.Returning, now);
                break;

            case After.Resurvey:
                _plan = null;
                Enter(MinerPhase.Surveying, now);
                break;

            default:
            {
                var rock = Rock();
                if (_nextLine is Vector3D line)
                {
                    // Out in the open: across to the next hole's line from here.
                    SetLine(line, rock, room);
                }
                else
                {
                    // Straight across to the next hole's line, if nothing is in the way; else out to the open first.
                    Vector3D next = plan.Bores[_bore + 1].Line - _toolOffset;
                    Vector3D across = next - _line;
                    double width = across.Length();
                    if (width > 0.5 && around.Probe.Clear(ship.Position, across / width, width, 0, out _) < width - 0.05)
                    {
                        _nextLine = next;
                        return cmd;
                    }
                    SetLine(next, rock, room);
                }
                _bore++;
                _lined = true;
                _nextLook = 0;
                _clear = 0;
                Enter(MinerPhase.Approaching, now);
                break;
            }
        }
        return cmd;
    }

    // ------------------------------------------------------------------ docking

    /// <summary>From the point in front of the dock: turn the way it was, go in slowly, and let the connectors pull it on.</summary>
    private FlightCommand Dock(in ShipState ship, double now, in MinerSenses senses)
    {
        Headline = "Docking";
        if (senses.Docked)
        {
            Enter(MinerPhase.Waiting, now);
            return default;
        }
        if (senses.Dock is not Pose dock)
        {
            Stop("its dock is gone - holding beside where it was");
            return FlightController.Hold(ship);
        }
        Vector3D front = dock.Position + senses.DockOut * _backOff, inward = -senses.DockOut;
        double z = Vector3D.Dot(ship.Position - front, inward);
        FlightCommand cmd;
        switch (_dockStep)
        {
            case 0:
                cmd = FlightController.FlyLine(ship, front, inward, 0, 1.5, dock.Attitude);
                Detail = $"Turning the way it left, {cmd.AlignmentDeg:0} deg to go";
                if (cmd.Distance < 0.4 && cmd.AlignmentDeg < 2 && cmd.Speed < 0.2)
                    NextDockStep(1, now);
                else if (now - _stepStart > 90)
                    DockFailed(now);
                return cmd;

            case 1:
                // To a metre short of where it was; the connectors see each other from further out than that.
                cmd = FlightController.FlyLine(ship, front, inward, _backOff - 1, DockSpeed, dock.Attitude);
                WantDock = z > _backOff - 2.5;
                Detail = $"Going in, {Math.Max(0, _backOff - z):0.0} m to go";
                if (z > _backOff - 1.15 && cmd.Speed < 0.15)
                    NextDockStep(2, now);
                else if (now - _stepStart > 60 + _backOff * 4)
                    DockFailed(now);
                return cmd;

            case 2:
                // Hands off the stick: the connectors pull the ship on by themselves.
                WantDock = true;
                Detail = "Connecting";
                if (now - _stepStart > 12)
                    NextDockStep(3, now);
                return default;

            default:
                // They didn't: fly the last metre.
                cmd = FlightController.FlyLine(ship, front, inward, _backOff, 0.2, dock.Attitude);
                WantDock = true;
                Detail = "Connecting";
                if (now - _stepStart > 15)
                    DockFailed(now);
                return cmd;
        }
    }

    private void NextDockStep(int step, double now)
    {
        _dockStep = step;
        _stepStart = now;
    }

    private void DockFailed(double now)
    {
        if (++_dockTries >= DockTries)
        {
            Stop("couldn't dock - dock it by hand, then press Start again");
            return;
        }
        Log.Write($"Miner {Number}: docking didn't work (step {_dockStep}), trying again.");
        NextDockStep(0, now);
    }

    private void Enter(MinerPhase phase, double now)
    {
        Phase = phase;
        _phaseStart = now;
        _nav.Reset();
        _restedSince = null;
        _park = null;
        _travelDeadline = 0;
        if (phase == MinerPhase.Surveying)
        {
            _scanRequested = _readRequested = false;
            _scan = null;
            _read = null;
            _body = null;
        }
        if (phase == MinerPhase.Docking)
            NextDockStep(0, now);
    }
}
