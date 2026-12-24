using Keen.VRage.Library.Mathematics;
using SE2Core;

namespace SE2MiningScout;

/// <summary>
/// One scout's brain, on plain data. Runs on the server tick: each tick it gets the ship state, what is
/// around it, fuel and damage, and returns the stick input for that tick. Which asteroid it does next comes
/// from the <see cref="SurveyBoard"/> it shares with the other scouts. Ore scanning is a handshake: while
/// <see cref="ScanRequest"/> is set the Game\ side queries the asteroid and reports back through
/// <see cref="ScanFinished"/>.
/// </summary>
internal sealed class ScoutMission
{
    private const double Standoff = 120;          // m beyond the asteroid's surface to park for the scan
    private const double SearchSeconds = 4;       // wait this long for the asteroid list before giving up
    private const double MeasureSeconds = 20;     // ... or this long if their sizes aren't in yet
    private const double ScanTimeoutSeconds = 30;

    private const double LaunchSeconds = 0.5;     // scouts started together leave this long after each other
    private const double ResumeSettleSeconds = 2; // after a load, at least this long before going on: the asteroid list comes in

    private readonly SurveyBoard _board;
    private readonly Navigator _nav;
    private readonly HashSet<string> _surveyed = new();  // by this scout
    private readonly HashSet<string> _skipped = new();   // couldn't get there, or the scan didn't work
    private Vector3D? _park;                             // where to stop for the current asteroid
    private (string Key, Vector3D Center, double Radius, int Blocks) _parkFor;
    private double _travelDeadline;
    private bool _homeChecked;
    private Vector3D? _homeGate;                         // way in and out, if the ship started in a tight spot
    private Vector3D _homeAhead;                         // which way it was facing there
    private string? _targetKey;
    private bool _nothingLeft;                           // going home because the work is done, not because it has to
    private double _nextWorkCheck;
    private double? _restedSince;                        // at rest close to the start point
    private bool _scanRequested;
    private double _phaseStart;
    private string _reason = "";
    private int _markers, _alreadyMarked;
    private bool _resuming;                              // picked up after a load: holding until it knows its surroundings
    private double _resumeStart;

    public ScoutMission(int number, SurveyBoard board)
    {
        Number = number;
        _board = board;
        _nav = new Navigator { Number = number };
    }

    /// <summary>1 for the first scout, and so on. Lower numbers have right of way.</summary>
    public int Number { get; }
    public ScoutPhase Phase { get; private set; } = ScoutPhase.Idle;
    public Vector3D Home { get; private set; }
    public string GridName { get; private set; } = "";
    public bool Flying => Phase is ScoutPhase.Searching or ScoutPhase.Travelling or ScoutPhase.Scanning or ScoutPhase.Returning;

    /// <summary>Set while the current asteroid needs an ore scan that hasn't been started.</summary>
    public AsteroidInfo? ScanRequest => Phase == ScoutPhase.Scanning && !_scanRequested && !_resuming ? _board.Find(_targetKey) : null;

    /// <summary>This scout as the others need to know it, since its last tick.</summary>
    public ScoutTrack Track { get; private set; }

    public string Headline { get; private set; } = "Idle";
    public string Detail { get; private set; } = "";
    public int Surveyed => _surveyed.Count;
    /// <summary>What the collision avoidance is doing, for the log.</summary>
    public string NavDebug => Phase is ScoutPhase.Travelling or ScoutPhase.Returning ? _nav.Debug : "-";
    private int Visited => _surveyed.Count + _skipped.Count;
    private string Tally => $"{_surveyed.Count} asteroid(s) surveyed, {_markers} new ore marker(s)" + (_alreadyMarked > 0 ? $", {_alreadyMarked} already marked" : "") + (_skipped.Count > 0 ? $", {_skipped.Count} skipped" : "");
    /// <summary>Asteroids this scout has done or will do.</summary>
    public int Share => Visited + _board.Left(Number);
    public int Markers => _markers;
    public int AlreadyMarked => _alreadyMarked;

    /// <summary>Once, when the ship sets off. A new flight gets a new mission.</summary>
    public void Start(in ShipState ship, string gridName, double radius, double now)
    {
        Home = ship.Position;
        _homeAhead = ship.NoseWorld;
        GridName = gridName;
        _board.Join(Number, Home);
        Enter(ScoutPhase.Searching, now);
        Report(ship, radius);
    }

    /// <summary>What it is doing, for the missions file. The ship it flies is added by the Game\ side.</summary>
    public ScoutSave Save() => new()
    {
        Number = Number,
        Phase = Phase,
        Home = V3.Of(Home),
        HomeAhead = V3.Of(_homeAhead),
        HomeChecked = _homeChecked,
        HomeGate = _homeGate is Vector3D gate ? V3.Of(gate) : null,
        Target = _targetKey,
        NothingLeft = _nothingLeft,
        Reason = _reason,
        Surveyed = _surveyed.ToList(),
        Skipped = _skipped.ToList(),
        Markers = _markers,
        AlreadyMarked = _alreadyMarked,
    };

    /// <summary>Instead of <see cref="Start"/>: picks up a flight that was under way when the world was saved. It holds
    /// still until it knows the asteroids around it again, then goes on with what it was doing. Its place in the survey
    /// comes back with the board (<see cref="SurveyBoard.Restore"/>).</summary>
    public void Resume(ScoutSave s, in ShipState ship, string gridName, double radius, double now)
    {
        Home = s.Home.ToD();
        _homeAhead = s.HomeAhead.ToD();
        GridName = gridName;
        _homeChecked = s.HomeChecked;
        _homeGate = s.HomeGate?.ToD();
        _targetKey = s.Target;
        _nothingLeft = s.NothingLeft;
        _reason = s.Reason;
        _surveyed.UnionWith(s.Surveyed);
        _skipped.UnionWith(s.Skipped);
        _markers = s.Markers;
        _alreadyMarked = s.AlreadyMarked;
        Phase = s.Phase is ScoutPhase.Travelling or ScoutPhase.Scanning or ScoutPhase.Returning ? s.Phase : ScoutPhase.Searching;
        _phaseStart = now;
        _nextWorkCheck = now + 2;
        _resuming = true;
        _resumeStart = now;
        Headline = "Resuming";
        Detail = "Picking up where it was when the world was saved";
        Report(ship, radius);
    }

    /// <summary>Its own share goes to the other scouts.</summary>
    public void ReturnHome(string reason, double now)
    {
        if (!Flying || (Phase == ScoutPhase.Returning && !_nothingLeft))
            return;
        _nothingLeft = false;
        _board.Leave(Number);
        if (Phase == ScoutPhase.Returning)
            return; // on its way already, but now it won't turn round for more work
        _reason = reason;
        _targetKey = null;
        Enter(ScoutPhase.Returning, now);
    }

    public void Stop(string reason)
    {
        _board.Leave(Number);
        _reason = reason;
        Phase = ScoutPhase.Stopped;
        Headline = "Stopped";
        Detail = $"{reason} - {Tally}";
    }

    public void ScanStarted() => _scanRequested = true;

    public void ScanFinished(string key, int found, string? error, double now)
    {
        // Count the result even if the scout was told to go home mid-scan (the ore is marked anyway).
        if (error != null)
        {
            _skipped.Add(key);
            _board.Skip(Number, key);
        }
        else
        {
            _surveyed.Add(key);
            _skipped.Remove(key); // it had timed out, but the result came in after all
            _board.Done(Number, key);
        }
        if (Phase != ScoutPhase.Scanning || key != _targetKey)
            return;
        Detail = error != null ? $"Scan failed: {error}" : $"{found} ore deposit(s) at that asteroid";
        NextTarget(now, Track.Position);
    }

    /// <summary>The client's answer, a moment after a scan: how many of the finds needed a new marker.</summary>
    public void MarkersHandled(int added, int already)
    {
        _markers += added;
        _alreadyMarked += already;
    }

    public FlightCommand Tick(in ShipState ship, double now, ScoutSettings s, double fuelPercent, string? damage, Surroundings around)
    {
        var cmd = Decide(ship, now, s, fuelPercent, damage, around);
        Report(ship, around.ShipRadius);
        return cmd;
    }

    /// <summary>Tells the other scouts where it is and where it is going.</summary>
    private void Report(in ShipState ship, double radius)
    {
        double speed = ship.Velocity.Length();
        bool parked = speed < 1.5;
        var lane = Phase is ScoutPhase.Travelling or ScoutPhase.Returning ? _nav.Lane : default;
        Track = new ScoutTrack(Number, ship.Position, radius, parked ? Vector3D.Zero : (Vector3D)ship.Velocity / speed,
            parked ? 0 : Navigator.StopLength(ship), lane.Dir, lane.Length, Home);
        _board.MovedTo(Number, ship.Position);
    }

    private FlightCommand Decide(in ShipState ship, double now, ScoutSettings s, double fuelPercent, string? damage, Surroundings around)
    {
        if (Phase is ScoutPhase.Searching or ScoutPhase.Travelling or ScoutPhase.Scanning || (Phase == ScoutPhase.Returning && _nothingLeft))
        {
            if (!double.IsNaN(fuelPercent) && fuelPercent < s.ReturnFuelPercent)
                ReturnHome($"fuel low, {fuelPercent:0}%", now);
            else if (s.ReturnOnDamage && damage != null)
                ReturnHome($"damage: {damage}", now);
        }
        if (_resuming && Flying)
            return Resumed(ship, now);

        // Everything known is an obstacle, not just the asteroids being surveyed.
        var solid = new List<Obstacle>(_board.Known.Count + around.Others.Count + 2 * around.Scouts.Count);
        foreach (var a in _board.Known)
            solid.Add(new Obstacle(a.Key, a.Center, a.Radius));
        solid.AddRange(around.Others.Where(o => _board.Find(o.Key) == null));
        // Scouts on the move are gone by the time it gets there: those are up to the right-of-way rules.
        // Their landing spots stay reserved, or the way home could lead right over a scout that is back already.
        foreach (var t in around.Scouts)
        {
            solid.Add(new Obstacle($"home{t.Number}", t.Home, t.Radius));
            if (t.Parked && Vector3D.Distance(t.Position, t.Home) > 1)
                solid.Add(new Obstacle($"scout{t.Number}", t.Position, t.Radius));
        }
        var obstacles = _nav.WithBlockedSpots(solid, now);
        var room = new Clearance(around.ShipRadius);

        FlightCommand cmd;
        switch (Phase)
        {
            case ScoutPhase.Searching:
                cmd = FlightController.Hold(ship);
                Headline = "Looking for asteroids";
                Detail = $"{_board.Known.Count(a => Vector3D.Distance(a.Center, Home) <= s.RangeMeters)} within {s.RangeMeters:0} m so far";
                // Planning needs the rocks' real sizes; that normally takes well under the search time.
                if (now - _phaseStart > (_board.Known.All(a => a.Measured) ? SearchSeconds : MeasureSeconds) + LaunchSeconds * (Number - 1))
                {
                    FindHomeGate(solid, room, around);
                    NextTarget(now, ship.Position);
                }
                break;

            case ScoutPhase.Travelling:
            {
                var rock = _board.Find(_targetKey)!.Value;
                // Stay put unless the asteroid turned out different or the last spot couldn't be reached.
                var wanted = (rock.Key, rock.Center, rock.Radius, _nav.Blocks);
                if (_park == null || wanted != _parkFor)
                {
                    _parkFor = wanted;
                    _park = RoutePlanner.ParkPoint(ship.Position, new Obstacle(rock.Key, rock.Center, rock.Radius), Standoff, obstacles, room);
                    if (_park is Vector3D spot)
                        _travelDeadline = Math.Max(_travelDeadline, now + 300 + 4 * Vector3D.Distance(ship.Position, spot) / Math.Max(1, s.CruiseSpeed));
                }
                if (_nav.GaveUp && Visited == 0 && Vector3D.Distance(ship.Position, Home) < 10)
                {
                    cmd = FlightController.Hold(ship);
                    Stop("can't get away from the start - is it locked to something or boxed in?");
                    break;
                }
                if (_park is not Vector3D park || _nav.GaveUp || now > _travelDeadline)
                {
                    cmd = FlightController.Hold(ship);
                    Skip(rock.Key);
                    Log.Write($"Scout {Number}: skipping asteroid {rock.Key}: {(_park == null ? "nowhere clear to park" : _nav.GaveUp ? "no way through" : "took too long")} ({_nav.Debug}).");
                    NextTarget(now, ship.Position);
                    break;
                }
                cmd = _nav.Steer(ship, new Destination(park, 5, Face: rock.Center), s.CruiseSpeed, obstacles, around, now);
                double parkDist = Vector3D.Distance(ship.Position, park);
                Headline = $"Flying to asteroid {Visited + 1} of {Share}";
                Detail = WithNote($"{Math.Max(parkDist, _nav.DistanceLeft):0} m, {cmd.Speed:0} m/s");
                if (parkDist < 40 && cmd.Speed < 3)
                    Enter(ScoutPhase.Scanning, now);
                break;
            }

            case ScoutPhase.Scanning:
            {
                var rock = _board.Find(_targetKey)!.Value;
                // Brake to a stop and keep the nose on the rock while the scan runs.
                cmd = FlightController.Fly(ship, ship.Position, rock.Center, 0, 0, 0);
                Headline = $"Scanning asteroid {Visited + 1} of {Share}";
                Detail = "Looking for ore...";
                if (now - _phaseStart > ScanTimeoutSeconds)
                {
                    Skip(rock.Key);
                    Detail = "Scan timed out, moving on";
                    NextTarget(now, ship.Position);
                }
                break;
            }

            case ScoutPhase.Returning:
            {
                FindHomeGate(solid, room, around);
                double homeDist = Vector3D.Distance(ship.Position, Home);
                if (_nothingLeft && now >= _nextWorkCheck)
                {
                    // Another scout had to leave its share, or more asteroids came into view.
                    _nextWorkCheck = now + 2;
                    if (_board.HasWork(Number))
                    {
                        NextTarget(now, ship.Position);
                        cmd = FlightController.Hold(ship);
                        break;
                    }
                }
                // Right on the spot, as other scouts may be parked beside it; or as near as it can get.
                _restedSince = homeDist < 15 && ship.Velocity.Length() < 1 ? _restedSince ?? now : null;
                if (_restedSince != null && (homeDist < 3 || now - _restedSince > 5))
                {
                    cmd = FlightController.Hold(ship);
                    _board.Leave(Number);
                    Phase = ScoutPhase.Home;
                    Headline = "Back at start";
                    Detail = $"{Tally} - {_reason}";
                    break;
                }
                if (_nav.GaveUp)
                {
                    cmd = FlightController.Hold(ship);
                    Stop($"the way home is blocked, holding {homeDist:0} m from the start - please fly it from here");
                    break;
                }
                // Back the way it left if it started in a tight spot, nose the way it was.
                cmd = _nav.Steer(ship, new Destination(Home, 2, _homeGate, _homeGate != null ? Home + _homeAhead * 1000 : null),
                                 s.CruiseSpeed, obstacles, around, now);
                Headline = "Returning to start";
                Detail = WithNote($"{_reason} - {Math.Max(homeDist, _nav.DistanceLeft):0} m, {cmd.Speed:0} m/s");
                break;
            }

            default:
                cmd = FlightController.Hold(ship);
                break;
        }
        return cmd;
    }

    /// <summary>Holds still after the world has loaded until the asteroids around it are listed and measured again,
    /// then goes on with what it was doing. To an asteroid that hasn't turned up again: on to the next one.</summary>
    private FlightCommand Resumed(in ShipState ship, double now)
    {
        var cmd = FlightController.Hold(ship);
        double waited = now - _resumeStart;
        bool known = _board.Known.Count > 0 && _board.Known.All(a => a.Measured);
        if (waited < ResumeSettleSeconds || (!known && waited < MeasureSeconds))
        {
            Headline = "Resuming";
            Detail = $"Picking up where it was when the world was saved - {_board.Known.Count} asteroid(s) known so far";
            return cmd;
        }
        _resuming = false;
        Log.Write($"Scout {Number}: going on with {Phase}{(_targetKey != null ? $" (asteroid {_targetKey})" : "")} after {waited:0.0} s, {_board.Known.Count} asteroid(s) known.");
        if (Phase is ScoutPhase.Travelling or ScoutPhase.Scanning && _board.Find(_targetKey) == null)
            NextTarget(now, ship.Position);
        else
            Enter(Phase, now);
        return cmd;
    }

    private string WithNote(string text) => _nav.Note.Length > 0 ? $"{text}, {_nav.Note}" : text;

    /// <summary>If the start point is in a tight spot (a dock, a hangar, on a rock), works out the clear way
    /// in and out once, while the ship is still there, so it comes back the same way.</summary>
    private void FindHomeGate(List<Obstacle> solid, Clearance room, Surroundings around)
    {
        if (_homeChecked)
            return;
        _homeChecked = true;
        if (RoutePlanner.InTightSpot(Home, solid, room))
            _homeGate = RoutePlanner.WayOut(Home, solid, room, around.Probe);
    }

    private void Skip(string key)
    {
        _skipped.Add(key);
        _board.Skip(Number, key);
    }

    private void NextTarget(double now, Vector3D from)
    {
        _scanRequested = false;
        if (_board.Next(Number, from) is AsteroidInfo next)
        {
            _targetKey = next.Key;
            _nothingLeft = false;
            Enter(ScoutPhase.Travelling, now);
            return;
        }
        _targetKey = null;
        _nothingLeft = true;
        _nextWorkCheck = now + 2;
        _reason = _board.InRangeCount == 0 ? "no asteroids within range"
            : _board.SurveyedCount >= _board.InRangeCount ? $"all {_board.InRangeCount} asteroid(s) in range surveyed"
            : _skipped.Count > 0 ? $"no asteroids left that it can reach ({_skipped.Count} skipped)"
            : "the other scouts are doing the rest";
        Enter(ScoutPhase.Returning, now);
    }

    private void Enter(ScoutPhase phase, double now)
    {
        Phase = phase;
        _phaseStart = now;
        _nav.Reset();
        _restedSince = null;
        _park = null;
        _travelDeadline = 0;
        if (phase == ScoutPhase.Scanning)
            _scanRequested = false;
    }
}
