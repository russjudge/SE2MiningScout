using Keen.VRage.Library.Mathematics;

namespace SE2MiningScout;

/// <summary>What is around the ship this tick, read by the Game\ side.</summary>
/// <param name="ShipRadius">Metres from the ship's position to its furthest corner.</param>
/// <param name="Others">Other ships and stations, as spheres. Not the scouts that are flying.</param>
/// <param name="Scouts">The other scouts that are flying.</param>
internal readonly record struct Surroundings(double ShipRadius, IReadOnlyList<Obstacle> Others, ISpaceProbe Probe, IReadOnlyList<ScoutTrack> Scouts);

/// <summary>Where to go and how to arrive.</summary>
/// <param name="Gate">Known good approach point if the destination is in a tight spot.</param>
/// <param name="Face">Point to keep the nose on for the last stretch; null = look where it's going.</param>
internal readonly record struct Destination(Vector3D Point, double StopDistance, Vector3D? Gate = null, Vector3D? Face = null);

/// <summary>
/// Collision avoidance, in four layers:
///  1. a planned route round every known asteroid, ship and station (<see cref="RoutePlanner"/>);
///  2. a look-ahead that sweeps the ship through the real world ten times a second, both where it wants to go
///     and where it is actually drifting, and never allows more speed than it can brake off in that distance;
///  3. right of way between scouts (<see cref="Traffic"/>);
///  4. if it is still blocked or stuck, it marks the spot as an obstacle for a while and plans again.
/// </summary>
internal sealed class Navigator
{
    private const double PlanSeconds = 3;         // replan this often (things move, asteroids stream in)
    private const double LookSeconds = 0.1;
    private const double TightSpeed = 8;          // m/s on the straight way out of / into a tight spot
    private const double OpenGap = 8;             // m to stop short of something in the open
    private const double TightGap = 1.5;          // m in a tight spot
    private const double SideGap = 6;             // m to pass beside something in the open
    private const double BlockedSeconds = 1.5;
    private const double StuckSeconds = 5;
    private const double AvoidSpotSeconds = 90;   // how long a blocked spot is remembered
    private const int MaxTries = 7;               // blocked this often without getting anywhere: give up
    private const int MaxTriesInAll = 30;
    private const double WaitForScoutSeconds = 20;  // give way this long, then look for another way

    private readonly List<(Obstacle Spot, double Until)> _spots = new();
    private List<Waypoint> _route = new();
    private Vector3D _goal;
    private int _leg;
    private double _nextPlan, _nextLook;
    private double _blockedFor, _stuckFor, _waitedFor, _lastNow;
    private double _capAhead = double.MaxValue, _capDrift = double.MaxValue;
    private double _clearAhead;
    private string? _ahead;
    private Vector3D _lastBlockedAt;
    private int _triesInAll;
    private string? _planFailure;
    private static double _lastPlan = -1;         // when any scout last planned (they all fly on the same thread)

    /// <summary>The scout's number: it gives way to lower ones.</summary>
    public required int Number { get; init; }
    /// <summary>Which way it wants to go and how far, so the others can keep clear; length 0 if nowhere.</summary>
    public (Vector3D Dir, double Length) Lane { get; private set; }

    /// <summary>Times it was blocked since it last made real headway.</summary>
    public int Tries { get; private set; }
    /// <summary>Times it was blocked on the way to this destination.</summary>
    public int Blocks => _triesInAll;
    /// <summary>It can't get there.</summary>
    public bool GaveUp => Tries >= MaxTries || _triesInAll >= MaxTriesInAll;
    public double DistanceLeft { get; private set; }
    /// <summary>Short "what is it doing about obstacles" text for the status line; empty when flying free.</summary>
    public string Note { get; private set; } = "";

    public string Debug =>
        $"leg {Math.Min(_leg + 1, _route.Count)}/{_route.Count}, ahead {(_capAhead == double.MaxValue ? "clear" : $"{_ahead} in {_clearAhead:0} m, max {_capAhead:0.0} m/s")}" +
        (_capDrift == double.MaxValue ? "" : $", drifting at something (max {_capDrift:0.0} m/s)") +
        (_waitedFor > 0 ? $", gave way for {_waitedFor:0} s" : "") +
        (_triesInAll > 0 ? $", blocked {_triesInAll}x" : "") + (_route.Count == 0 && _planFailure != null ? $", no route: {_planFailure}" : "");

    /// <summary>Forget the route and the blocked spots (new destination).</summary>
    public void Reset()
    {
        _route.Clear();
        _spots.Clear();
        _leg = 0;
        Tries = 0;
        _triesInAll = 0;
        _blockedFor = _stuckFor = _waitedFor = 0;
        _nextPlan = _nextLook = 0;
        Lane = default;
        _capAhead = _capDrift = double.MaxValue;
        Note = "";
        _planFailure = null;
        DistanceLeft = 0;
    }

    /// <summary><paramref name="known"/> plus the spots where the ship was recently blocked.</summary>
    public List<Obstacle> WithBlockedSpots(IReadOnlyList<Obstacle> known, double now)
    {
        _spots.RemoveAll(s => s.Until < now);
        var all = new List<Obstacle>(known);
        all.AddRange(_spots.Select(s => s.Spot));
        return all;
    }

    /// <param name="obstacles">From <see cref="WithBlockedSpots"/>.</param>
    public FlightCommand Steer(in ShipState ship, Destination to, double cruise, List<Obstacle> obstacles, Surroundings around, double now)
    {
        double dt = Math.Clamp(now - _lastNow, 0, 0.5);
        _lastNow = now;
        var room = new Clearance(around.ShipRadius);
        Vector3D pos = ship.Position;
        double speed = ship.Velocity.Length();
        Lane = default;
        if (Tries > 0 && Vector3D.Distance(pos, _lastBlockedAt) > 150)
            Tries = 0; // got away from it

        if (Vector3D.Distance(to.Point, _goal) > 1)
        {
            _goal = to.Point;
            _route.Clear();
            _nextPlan = 0;
        }
        bool tight = _leg < _route.Count && _route[_leg].Exact;
        // A straight way out of (or into) a tight spot is flown to its end: planning again half way could flip it.
        // Nor is a route that still works replaced: an equally good one the other way round would make it dither.
        if (_route.Count > 0 && now >= _nextPlan && !tight && StillClear(pos, obstacles, room))
            _nextPlan = now + PlanSeconds;
        // A plan can take a good part of a tick, so only one scout makes one per tick.
        bool plan = now >= _nextPlan && !tight && now != _lastPlan;
        if (_route.Count == 0 && !plan)
            return Wait(ship, pos);
        if (plan)
        {
            _lastPlan = now;
            _nextPlan = now + PlanSeconds;
            var route = RoutePlanner.Plan(pos, to.Point, to.Gate, obstacles, room, around.Probe);
            _leg = 0;
            _nextLook = 0;
            if (route == null)
            {
                _route.Clear();
                CountTry(pos);
                _planFailure = RoutePlanner.WhyNot;
                return Wait(ship, pos);
            }
            _route = route;
        }

        Advance(pos, speed, obstacles, room);
        Waypoint leg = _route[_leg];
        tight = leg.Exact;
        bool last = _leg == _route.Count - 1;
        Vector3D toLeg = leg.Point - pos;
        double dist = toLeg.Length();
        DistanceLeft = dist;
        for (int i = _leg; i < _route.Count - 1; i++)
            DistanceLeft += Vector3D.Distance(_route[i].Point, _route[i + 1].Point);
        Vector3D dir = dist > 0.01 ? toLeg / dist : new Vector3D(0, 0, 0);

        double top = tight ? Math.Min(cruise, TightSpeed) : cruise;
        double arrive = last ? 0 : CornerSpeed(ship, dir, cruise, to.StopDistance);
        double stop = last ? to.StopDistance : 0;

        if (now >= _nextLook && dist > 0.01)
        {
            // After a new plan, scouts fall into step by their number, so they don't all look in the same tick.
            _nextLook = now + (_nextLook > 0 ? LookSeconds : LookSeconds * (1 - Number % 6 / 6.0));
            LookAhead(ship, dir, dist, top, speed, tight, last, around.Probe);
        }

        // Other scouts: how far it can go before it gets in the way of one, where it wants to go and where it is drifting.
        Lane = (dir, Math.Min(dist, StopLength(ship) + speed * 3 + 60));
        double stopFor = double.MaxValue;
        int waitFor = 0;
        double clearTraffic = around.Scouts.Count == 0 ? double.MaxValue
            : Traffic.Clear(pos, dir, around.ShipRadius, Number, around.Scouts, tight, out waitFor);
        double giveWay = SpeedFor(clearTraffic, FlightController.BrakeAccel(ship, dir), speed);
        if (around.Scouts.Count > 0 && speed > 0.7)
        {
            Vector3D drift = (Vector3D)ship.Velocity / speed;
            double ahead = Traffic.Clear(pos, drift, around.ShipRadius, Number, around.Scouts, tight, out int crossing);
            stopFor = SpeedFor(ahead, FlightController.BrakeAccel(ship, drift), speed);
            if (stopFor < giveWay)
                waitFor = crossing;
        }

        // Nose: along the route; held still in a tight spot (turning could scrape); on request for the last stretch.
        Vector3D aim = leg.Point;
        if (last && to.Face is Vector3D face && dist < 60)
            aim = face;
        else if (tight)
            aim = pos + (Vector3D)Vector3.Transform(new Vector3(0, 0, -1), ship.Orientation) * 1000;

        // Too fast for what is there: brake in a straight line. Turning while slowing down would swing the
        // ship into whatever is ahead, so only steer toward a blocked direction once slow enough for it.
        bool turning = speed > 0.7 && Vector3D.Dot((Vector3D)ship.Velocity, dir) < 0.985 * speed;
        bool brake = speed > Math.Min(_capDrift, stopFor) + 0.5 || (turning && speed > Math.Min(_capAhead, giveWay) + 0.5);
        double limit = Math.Min(top, Math.Min(_capAhead, giveWay));
        var cmd = brake
            ? FlightController.Brake(ship, aim)
            : FlightController.Fly(ship, leg.Point, aim, limit, stop, arrive);

        bool wantsToMove = dist > stop + 3;
        bool blocked = wantsToMove && speed < 1 && _capAhead < 1;
        bool stuck = wantsToMove && !blocked && !brake && limit > 1 && speed < 0.4;
        _blockedFor = blocked ? _blockedFor + dt : 0;
        _stuckFor = stuck ? _stuckFor + dt : 0;
        bool waiting = wantsToMove && speed < 1 && giveWay < 1;
        _waitedFor = waiting ? _waitedFor + dt : 0;
        if (_blockedFor > BlockedSeconds || _stuckFor > StuckSeconds)
            Blocked(pos, dir, stuck ? 0 : _clearAhead, around.ShipRadius, now);
        else if (_waitedFor > WaitForScoutSeconds)
            Blocked(pos, dir, clearTraffic, around.ShipRadius, now);

        Note = waitFor > 0 && Math.Min(giveWay, stopFor) < Math.Min(top * 0.95, _capAhead) ? $"giving way to scout {waitFor}"
            : brake || limit < top * 0.95 ? $"slowing for {_ahead ?? "something"} {_clearAhead:0} m ahead"
            : Tries > 0 ? "way was blocked, trying another"
            : tight && !last ? "moving clear first"
            : _route.Skip(_leg).Count(w => !w.Exact) > 1 ? "going round an obstacle"
            : "";
        return cmd;
    }

    /// <summary>Metres to come to a stop from the speed it has, with some to spare.</summary>
    public static double StopLength(in ShipState ship)
    {
        double speed = ship.Velocity.Length();
        return speed < 0.1 ? 0 : speed * speed / (2 * FlightController.BrakeAccel(ship, (Vector3D)ship.Velocity / speed)) * 1.2 + speed * 0.5;
    }

    /// <summary>The speed from which it can still stop within <paramref name="clear"/> metres.</summary>
    private static double SpeedFor(double clear, double brake, double speed) =>
        clear == double.MaxValue ? double.MaxValue : Math.Sqrt(2 * brake * Math.Max(0, clear - speed * 0.2));

    private bool StillClear(Vector3D pos, List<Obstacle> obstacles, Clearance room)
    {
        for (int i = _leg; i < _route.Count && !_route[i].Exact; i++)
            if (!RoutePlanner.InSight(i == _leg ? pos : _route[i - 1].Point, _route[i].Point, obstacles, room))
                return false;
        return true;
    }

    /// <summary>No route right now: hold position and look again shortly.</summary>
    private FlightCommand Wait(in ShipState ship, Vector3D pos)
    {
        Note = "no clear way through, looking again";
        return FlightController.Fly(ship, pos, pos, 0, 0, 0);
    }

    /// <summary>Moves on to the next leg when this one is done, or as soon as a later point is in sight.</summary>
    private void Advance(Vector3D pos, double speed, List<Obstacle> obstacles, Clearance room)
    {
        while (_leg < _route.Count - 1)
        {
            bool beforeTight = _route[_leg + 1].Exact;
            double reach = _route[_leg].Exact || beforeTight ? 5 : Math.Max(10, speed * 0.5);
            if (Vector3D.Distance(pos, _route[_leg].Point) < reach)
            {
                _leg++;
                _nextLook = 0;
                continue;
            }
            if (!_route[_leg].Exact && !beforeTight && RoutePlanner.InSight(pos, _route[_leg + 1].Point, obstacles, room))
            {
                _leg++;
                _nextLook = 0;
                continue;
            }
            break;
        }
    }

    /// <summary>Speed to have left at the end of this leg: full for a gentle bend, slow for a sharp one, and never
    /// more than it can brake off in the legs after it.</summary>
    private double CornerSpeed(in ShipState ship, Vector3D dir, double cruise, double stopDistance)
    {
        double brake = FlightController.NoseFirstBrakeAccel(ship);
        double speed = 0;                          // at the end of the route, then worked back to this leg's end
        for (int i = _route.Count - 2; i >= _leg; i--)
        {
            Vector3D next = _route[i + 1].Point - _route[i].Point;
            double length = next.Length();
            double room = i == _route.Count - 2 ? Math.Max(0, length - stopDistance) : length;
            speed = Math.Sqrt(speed * speed + 2 * brake * room);
            if (_route[i + 1].Exact)
                speed = Math.Min(speed, 2);
            Vector3D before = i == _leg ? dir : _route[i].Point - _route[i - 1].Point;
            double scale = length * before.Length();
            double cos = scale > 0.01 ? Math.Max(0, Vector3D.Dot(before, next) / scale) : 1;
            speed = Math.Min(speed, Math.Max(3, (_route[i].Exact ? Math.Min(cruise, TightSpeed) : cruise) * cos * cos));
        }
        return speed;
    }
    private void LookAhead(in ShipState ship, Vector3D dir, double dist, double top, double speed, bool tight, bool last, ISpaceProbe probe)
    {
        double gap = tight ? TightGap : OpenGap, side = tight ? 0 : SideGap;

        // Where it wants to go: no faster than it could stop from before the first thing in the way.
        double brake = FlightController.BrakeAccel(ship, dir);
        double look = Math.Min(dist, top * top / (2 * brake) * 1.25 + top * 0.3 + gap);
        _clearAhead = probe.Clear(ship.Position, dir, look, side, out _ahead);
        _capAhead = _clearAhead >= look - 0.01 ? double.MaxValue : Math.Sqrt(2 * brake * Math.Max(0, _clearAhead - gap));

        // Where it is really going (cutting a corner, drifting): brake hard if that ends in something.
        _capDrift = double.MaxValue;
        if (speed < 0.7)
            return;
        Vector3D drift = (Vector3D)ship.Velocity / speed;
        double driftBrake = FlightController.BrakeAccel(ship, drift);
        double driftGap = Math.Min(gap, 1 + speed * 0.5);
        double need = speed * speed / (2 * driftBrake) * 1.2 + speed * 0.3 + driftGap;
        if (last && Vector3D.Dot(drift, dir) > 0.98 && speed * speed / (2 * driftBrake) < dist)
            need = Math.Min(need, dist + 1);  // it will have stopped at the end of the last leg
        double clear = probe.Clear(ship.Position, drift, need, side, out string? what);
        Vector3D between = drift + dir;
        if (clear >= need - 0.01 && between.Length() is > 0.3 and < 1.97)
            // Bending from one way to the other sweeps the wedge between them: that has to be clear as well.
            clear = probe.Clear(ship.Position, between / between.Length(), need, side, out what);
        if (clear >= need - 0.01)
            return;
        _capDrift = Math.Sqrt(2 * driftBrake * Math.Max(0, clear - driftGap - speed * 0.1));
        if (_capDrift < _capAhead)
        {
            _ahead = what;
            _clearAhead = Math.Min(_clearAhead, clear);
        }
    }

    /// <summary>Can't go on this way: treat the spot as solid for a while (bigger each time) and plan again.</summary>
    private void Blocked(Vector3D pos, Vector3D dir, double clear, double shipRadius, double now)
    {
        CountTry(pos);
        double size = 25 * Math.Pow(2, Math.Min(Tries - 1, 3));
        _spots.Add((new Obstacle($"blocked{_triesInAll}", pos + dir * (clear + shipRadius + size), size), now + AvoidSpotSeconds));
        _blockedFor = _stuckFor = _waitedFor = 0;
        _route.Clear();
        _nextPlan = 0;
    }

    private void CountTry(Vector3D pos)
    {
        if (Vector3D.Distance(pos, _lastBlockedAt) > 150)
            Tries = 0;
        _lastBlockedAt = pos;
        Tries++;
        _triesInAll++;
    }
}
