using Keen.VRage.Library.Mathematics;
using SE2Core;

namespace SE2MiningScout;

/// <summary>
/// The scout's brain, on plain data. Runs on the server tick: each tick it gets the ship state, the
/// asteroids the client can see, fuel and damage, and returns the stick input for that tick. Ore scanning
/// is a handshake: while <see cref="ScanRequest"/> is set the Game\ side queries the asteroid and reports
/// back through <see cref="ScanFinished"/>.
/// </summary>
internal sealed class ScoutMission
{
    private const double Standoff = 120;          // m beyond the asteroid's surface to park for the scan
    private const double SearchSeconds = 4;       // wait this long for the asteroid list before giving up
    private const double MeasureSeconds = 20;     // ... or this long if their sizes aren't in yet
    private const double ScanTimeoutSeconds = 30;

    private readonly Navigator _nav = new();
    private readonly Dictionary<string, AsteroidInfo> _known = new();
    private readonly HashSet<string> _surveyed = new();
    private readonly HashSet<string> _skipped = new();   // couldn't get there, or the scan didn't work
    private Vector3D? _park;                             // where to stop for the current asteroid
    private (string Key, Vector3D Center, double Radius, int Blocks) _parkFor;
    private double _travelDeadline;
    private bool _homeChecked;
    private Vector3D? _homeGate;                         // way in and out, if the ship started in a tight spot
    private Vector3D _homeAhead;                         // which way it was facing there
    private List<AsteroidInfo> _inRange = new();
    private string? _targetKey;
    private bool _scanRequested;
    private double _phaseStart;
    private string _reason = "";
    private int _markers, _alreadyMarked;

    public ScoutPhase Phase { get; private set; } = ScoutPhase.Idle;
    public Vector3D Home { get; private set; }
    public string GridName { get; private set; } = "";
    public bool Flying => Phase is ScoutPhase.Searching or ScoutPhase.Travelling or ScoutPhase.Scanning or ScoutPhase.Returning;

    /// <summary>Set while the current asteroid needs an ore scan that hasn't been started.</summary>
    public AsteroidInfo? ScanRequest =>
        Phase == ScoutPhase.Scanning && !_scanRequested && _targetKey != null && _known.TryGetValue(_targetKey, out var a) ? a : null;

    public string Headline { get; private set; } = "Idle";
    public string Detail { get; private set; } = "";
    public int Surveyed => _surveyed.Count;
    /// <summary>What the collision avoidance is doing, for the log.</summary>
    public string NavDebug => Phase is ScoutPhase.Travelling or ScoutPhase.Returning ? _nav.Debug : "-";
    private int Visited => _surveyed.Count + _skipped.Count;
    private string Tally => $"{_surveyed.Count} asteroid(s) surveyed, {_markers} new ore marker(s)" + (_alreadyMarked > 0 ? $", {_alreadyMarked} already marked" : "") + (_skipped.Count > 0 ? $", {_skipped.Count} skipped" : "");
    public int KnownInRange { get; private set; }
    public int Markers => _markers;
    public int AlreadyMarked => _alreadyMarked;

    public void Start(in ShipState ship, string gridName, double now)
    {
        _known.Clear();
        _surveyed.Clear();
        _skipped.Clear();
        _targetKey = null;
        _markers = _alreadyMarked = 0;
        _reason = "";
        Home = ship.Position;
        _homeAhead = (Vector3D)Vector3.Transform(new Vector3(0, 0, -1), ship.Orientation);
        _homeGate = null;
        _homeChecked = false;
        GridName = gridName;
        Enter(ScoutPhase.Searching, now);
    }

    public void ReturnHome(string reason, double now)
    {
        if (!Flying || Phase == ScoutPhase.Returning)
            return;
        _reason = reason;
        _targetKey = null;
        Enter(ScoutPhase.Returning, now);
    }

    public void Stop(string reason)
    {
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
            _skipped.Add(key);
        else
        {
            _surveyed.Add(key);
            _skipped.Remove(key); // it had timed out, but the result came in after all
        }
        if (Phase != ScoutPhase.Scanning || key != _targetKey)
            return;
        Detail = error != null ? $"Scan failed: {error}" : $"{found} ore deposit(s) at that asteroid";
        NextTarget(now);
    }

    /// <summary>The client's answer, a moment after a scan: how many of the finds needed a new marker.</summary>
    public void MarkersHandled(int added, int already)
    {
        _markers += added;
        _alreadyMarked += already;
    }

    public FlightCommand Tick(in ShipState ship, double now, ScoutSettings s, IReadOnlyList<AsteroidInfo> streamed,
                              double fuelPercent, string? damage, Surroundings around)
    {
        foreach (var a in streamed)
            _known[a.Key] = a;
        var inRange = _known.Values.Where(a => Vector3D.Distance(a.Center, Home) <= s.RangeMeters).ToList();
        _inRange = inRange;
        KnownInRange = inRange.Count;

        if (Phase is ScoutPhase.Searching or ScoutPhase.Travelling or ScoutPhase.Scanning)
        {
            if (!double.IsNaN(fuelPercent) && fuelPercent < s.ReturnFuelPercent)
                ReturnHome($"fuel low, {fuelPercent:0}%", now);
            else if (s.ReturnOnDamage && damage != null)
                ReturnHome($"damage: {damage}", now);
        }

        // Everything known is an obstacle, not just the asteroids being surveyed.
        var solid = new List<Obstacle>(_known.Count + around.Others.Count);
        foreach (var a in _known.Values)
            solid.Add(new Obstacle(a.Key, a.Center, a.Radius));
        solid.AddRange(around.Others.Where(o => !_known.ContainsKey(o.Key)));
        var obstacles = _nav.WithBlockedSpots(solid, now);
        var room = new Clearance(around.ShipRadius);

        FlightCommand cmd;
        switch (Phase)
        {
            case ScoutPhase.Searching:
                cmd = FlightController.Hold(ship);
                Headline = "Looking for asteroids";
                Detail = $"{inRange.Count} within {s.RangeMeters:0} m so far";
                // Planning needs the rocks' real sizes; that normally takes well under the search time.
                if (now - _phaseStart > (streamed.All(a => a.Measured) ? SearchSeconds : MeasureSeconds))
                {
                    FindHomeGate(solid, room, around);
                    NextTarget(now, inRange, ship.Position);
                }
                break;

            case ScoutPhase.Travelling:
            {
                var rock = _known[_targetKey!];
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
                    _skipped.Add(rock.Key);
                    Log.Write($"Skipping asteroid {rock.Key}: {(_park == null ? "nowhere clear to park" : _nav.GaveUp ? "no way through" : "took too long")} ({_nav.Debug}).");
                    NextTarget(now, inRange, ship.Position);
                    break;
                }
                cmd = _nav.Steer(ship, new Destination(park, 5, Face: rock.Center), s.CruiseSpeed, obstacles, around, now);
                double parkDist = Vector3D.Distance(ship.Position, park);
                Headline = $"Flying to asteroid {Visited + 1} of {Math.Max(inRange.Count, Visited + 1)}";
                Detail = WithNote($"{Math.Max(parkDist, _nav.DistanceLeft):0} m, {cmd.Speed:0} m/s");
                if (parkDist < 40 && cmd.Speed < 3)
                    Enter(ScoutPhase.Scanning, now);
                break;
            }

            case ScoutPhase.Scanning:
            {
                var rock = _known[_targetKey!];
                // Brake to a stop and keep the nose on the rock while the scan runs.
                cmd = FlightController.Fly(ship, ship.Position, rock.Center, 0, 0, 0);
                Headline = $"Scanning asteroid {Visited + 1} of {Math.Max(inRange.Count, Visited + 1)}";
                Detail = "Looking for ore...";
                if (now - _phaseStart > ScanTimeoutSeconds)
                {
                    _skipped.Add(rock.Key);
                    Detail = "Scan timed out, moving on";
                    NextTarget(now, inRange, ship.Position);
                }
                break;
            }

            case ScoutPhase.Returning:
            {
                FindHomeGate(solid, room, around);
                double homeDist = Vector3D.Distance(ship.Position, Home);
                if (homeDist < 15 && ship.Velocity.Length() < 1)
                {
                    cmd = FlightController.Hold(ship);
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
    private void NextTarget(double now) => NextTarget(now, null, null);

    private void NextTarget(double now, List<AsteroidInfo>? inRange, Vector3D? from)
    {
        _scanRequested = false;
        inRange ??= _inRange;
        Vector3D origin = from ?? (_targetKey != null && _known.TryGetValue(_targetKey, out var cur) ? cur.Center : Home);
        AsteroidInfo? best = null;
        double bestDist = double.MaxValue;
        foreach (var a in inRange)
        {
            if (_surveyed.Contains(a.Key) || _skipped.Contains(a.Key))
                continue;
            double d = Vector3D.Distance(origin, a.Center);
            if (d < bestDist)
            {
                bestDist = d;
                best = a;
            }
        }
        if (best is AsteroidInfo next)
        {
            _targetKey = next.Key;
            Enter(ScoutPhase.Travelling, now);
            return;
        }
        _targetKey = null;
        _reason = Visited == 0 ? "no asteroids within range"
            : _skipped.Count > 0 ? $"no asteroids left that it can reach ({_skipped.Count} skipped)"
            : $"all {_surveyed.Count} asteroid(s) in range surveyed";
        Enter(ScoutPhase.Returning, now);
    }

    private void Enter(ScoutPhase phase, double now)
    {
        Phase = phase;
        _phaseStart = now;
        _nav.Reset();
        _park = null;
        _travelDeadline = 0;
        if (phase == ScoutPhase.Scanning)
            _scanRequested = false;
    }
}
