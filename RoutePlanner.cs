using System.Diagnostics;
using Keen.VRage.Library.Mathematics;

namespace SE2MiningScout;

/// <summary>Something solid to fly round, as a sphere (its real size - clearance is added by the planner).</summary>
internal readonly record struct Obstacle(string Key, Vector3D Center, double Radius);

/// <summary>Looks at the real world around the ship (voxels and physics), where the planner only knows spheres.</summary>
internal interface ISpaceProbe
{
    /// <summary>How far the ship's hull can move from <paramref name="from"/> along the unit vector
    /// <paramref name="dir"/> before it touches something; <paramref name="length"/> if nothing is in the way.
    /// <paramref name="margin"/> is room to keep on all sides on top of the hull (as much of it as there is now).</summary>
    double Clear(Vector3D from, Vector3D dir, double length, double margin, out string? what);

    /// <summary>The same for a ship leaving its dock straight along <paramref name="dir"/>: there it may start
    /// touching the dock, or with a piece of it inside its outline, and still be free to go. Counted from where
    /// the ship is clear of what it started in.</summary>
    double ClearOut(Vector3D from, Vector3D dir, double length) => Clear(from, dir, length, 0, out _);
}

/// <summary>One leg's end point. <paramref name="Exact"/> legs are flown straight and slowly from end to end
/// (out of, or into, a tight spot); other points may be cut as soon as the next one is in sight.</summary>
internal readonly record struct Waypoint(Vector3D Point, bool Exact);

/// <summary>How much room the ship needs.</summary>
/// <param name="ShipRadius">Radius of the ship round its own position, whichever way it is turned.</param>
internal readonly record struct Clearance(double ShipRadius)
{
    /// <summary>Distance the planner keeps between an obstacle's surface and the ship's position.</summary>
    public double Wide => ShipRadius * 1.75 + 25;
    /// <summary>Closer than this counts as a tight spot: leave it straight and slowly first.</summary>
    public double Tight => ShipRadius + 12;
}

/// <summary>
/// Finds a way through a field of spheres that may overlap: A* over points placed round the obstacles that
/// are actually in the way. Pure maths, no game state.
/// </summary>
internal static class RoutePlanner
{
    private const int SurfacePoints = 34;
    private const int RingPoints = 12;
    private const int MaxActive = 14;         // obstacles given points of their own in one plan
    private const int MaxExpansions = 500;
    private const double MaxMilliseconds = 15;  // it runs on the simulation thread

    private static readonly Vector3D[] Directions = Fibonacci(SurfacePoints);
    private static readonly Vector3D[] FineDirections = Fibonacci(60);

    /// <summary>Why the last <see cref="Plan"/> returned null, for the log (server thread only).</summary>
    public static string? WhyNot { get; private set; }

    /// <summary>
    /// A route from <paramref name="from"/> to <paramref name="to"/>, ending with <paramref name="to"/>, or null
    /// if there is no way through. <paramref name="gate"/> is the known good approach point for a destination
    /// in a tight spot.
    /// </summary>
    public static List<Waypoint>? Plan(Vector3D from, Vector3D to, Vector3D? gate, IReadOnlyList<Obstacle> obstacles,
                                       Clearance room, ISpaceProbe? probe)
    {
        var route = new List<Waypoint>();
        Vector3D start = from;
        if (InTightSpot(from, obstacles, room))
        {
            // Already going home from right beside it: just go.
            if (Vector3D.Distance(from, to) < room.Wide && IsClear(probe, from, to))
                return new List<Waypoint> { new(to, true) };
            if (WayOut(from, obstacles, room, probe) is not Vector3D exit)
            {
                WhyNot = "boxed in where it is";
                return null;
            }
            route.Add(new Waypoint(exit, true));
            start = exit;
        }

        Vector3D end = to;
        bool tightEnd = InTightSpot(to, obstacles, room);
        if (tightEnd)
        {
            Vector3D? way = gate is Vector3D g && !InTightSpot(g, obstacles, room) ? g : WayOut(to, obstacles, room, probe);
            if (way is not Vector3D entry)
            {
                WhyNot = "no way in to the destination";
                return null;
            }
            end = entry;
        }

        var spheres = Inflate(obstacles, room.Wide, start, end);
        var middle = Search(start, end, spheres);
        if (middle == null)
        {
            WhyNot = "closed off, or too much in the way to sort out";
            return null;
        }
        foreach (var p in middle)
            route.Add(new Waypoint(p, false));
        if (tightEnd)
            route.Add(new Waypoint(to, true));
        return route;
    }

    /// <summary>True if <paramref name="p"/> is too close to something to just turn and go.</summary>
    public static bool InTightSpot(Vector3D p, IReadOnlyList<Obstacle> obstacles, Clearance room)
    {
        foreach (var o in obstacles)
            if (Vector3D.Distance(p, o.Center) < o.Radius + room.Tight)
                return true;
        return false;
    }

    /// <summary>True if the straight line clears every obstacle (one the ship is already near shrinks to fit).</summary>
    public static bool InSight(Vector3D from, Vector3D to, IReadOnlyList<Obstacle> obstacles, Clearance room)
    {
        foreach (var o in obstacles)
            if (Crosses(from, to, o.Center, Fit(o, room.Wide, from, to)))
                return false;
        return true;
    }

    /// <summary>The nearest open spot that can be reached in a straight line from a tight one.</summary>
    public static Vector3D? WayOut(Vector3D from, IReadOnlyList<Obstacle> obstacles, Clearance room, ISpaceProbe? probe)
    {
        var around = obstacles.Where(o => Vector3D.Distance(from, o.Center) < o.Radius + room.Wide).ToList();
        var dirs = new List<Vector3D>();
        var sum = Vector3D.Zero;
        foreach (var o in around)
        {
            Vector3D away = from - o.Center;
            if (away.Length() < 0.1)
                continue;
            away /= away.Length();
            dirs.Add(away);
            sum += away;
        }
        if (sum.Length() > 0.1)
            dirs.Add(sum / sum.Length());
        dirs.AddRange(FineDirections);

        var options = new List<(Vector3D Dir, double Length, double Score)>();
        foreach (var dir in dirs)
        {
            double length = ExitDistance(from, dir, obstacles, room.Wide);
            // Prefer leaving away from whatever is close; crossing it is a last resort.
            double against = 0;
            foreach (var o in around)
            {
                Vector3D away = from - o.Center;
                double d = away.Length();
                if (d > 0.1)
                    against = Math.Max(against, -Vector3D.Dot(dir, away / d));
            }
            options.Add((dir, length, length * (1 + 4 * against)));
        }
        options.Sort((a, b) => a.Score.CompareTo(b.Score));
        if (probe == null)
            return from + options[0].Dir * options[0].Length;

        (Vector3D Dir, double Clear) best = (default, 0);
        foreach (var o in options.Take(24))
        {
            double clear = probe.Clear(from, o.Dir, o.Length, 0, out _);
            if (clear >= o.Length - 0.5)
                return from + o.Dir * o.Length;
            if (clear > best.Clear)
                best = (o.Dir, clear);
        }
        // Boxed in as far as the spheres go: take the longest clear way and look again from there.
        return best.Clear > 12 ? from + best.Dir * (best.Clear - 6) : null;
    }

    /// <summary>Where to stop beside <paramref name="rock"/>: the nearest point at <paramref name="standoff"/>
    /// from its surface that isn't inside some other obstacle's clearance. Null if it is hemmed in.</summary>
    public static Vector3D? ParkPoint(Vector3D from, Obstacle rock, double standoff, IReadOnlyList<Obstacle> obstacles, Clearance room)
    {
        standoff = Math.Max(standoff, room.Wide + 10);
        Vector3D away = from - rock.Center;
        var dirs = new List<Vector3D>();
        if (away.Length() > 1)
            dirs.Add(away / away.Length());
        dirs.AddRange(FineDirections);
        foreach (double scale in stackalloc[] { 1.0, 1.4, 1.9 })
        {
            Vector3D? best = null;
            double bestDist = double.MaxValue;
            foreach (var dir in dirs)
            {
                Vector3D p = rock.Center + dir * (rock.Radius + standoff * scale);
                double d = Vector3D.Distance(from, p);
                if (d < bestDist && obstacles.All(o => Vector3D.Distance(p, o.Center) > o.Radius + room.Wide))
                {
                    bestDist = d;
                    best = p;
                }
            }
            if (best != null)
                return best;
        }
        return null;
    }

    // ------------------------------------------------------------------ search

    private static List<Vector3D>? Search(Vector3D start, Vector3D goal, List<(Vector3D C, double R)> spheres)
    {
        if (FirstHit(start, goal, spheres) < 0)
            return new List<Vector3D> { goal };

        var nodes = new List<Vector3D> { start, goal };
        AddPointsAway(start, spheres, nodes);
        AddPointsAway(goal, spheres, nodes);
        var active = new HashSet<int>();
        var wanted = new HashSet<int> { FirstHit(start, goal, spheres) };
        long deadline = Stopwatch.GetTimestamp() + (long)(MaxMilliseconds / 1000 * Stopwatch.Frequency);
        while (wanted.Count > 0 && active.Count < MaxActive && Stopwatch.GetTimestamp() < deadline)
        {
            foreach (int i in wanted.OrderBy(i => Vector3D.Distance(start, spheres[i].C)))
            {
                if (active.Count >= MaxActive)
                    break;
                active.Add(i);
                AddPointsRound(spheres[i], start, goal, spheres, nodes);
            }
            wanted.Clear();
            var path = AStar(nodes, spheres, active, wanted, deadline);
            if (path != null)
                return Straighten(start, path, spheres);
        }
        return null;
    }

    /// <summary>From right up against something (worst: the notch between two things) hardly anything else is in
    /// sight, so add a few points straight away from it.</summary>
    private static void AddPointsAway(Vector3D p, List<(Vector3D C, double R)> spheres, List<Vector3D> nodes)
    {
        Vector3D sum = Vector3D.Zero;
        double size = 0;
        foreach (var (c, r) in spheres)
        {
            Vector3D away = p - c;
            double d = away.Length();
            if (d > 0.1 && d < r * 1.3 + 20)
            {
                sum += away / d;
                size = Math.Max(size, r);
            }
        }
        double len = sum.Length();
        if (len < 0.05)
            return;
        foreach (double far in stackalloc[] { 0.15, 0.4, 0.9, 1.6 })
        {
            Vector3D q = p + sum / len * (size * far + 10);
            if (spheres.All(o => Vector3D.Distance(q, o.C) > o.R))
                nodes.Add(q);
        }
    }

    private static void AddPointsRound((Vector3D C, double R) s, Vector3D start, Vector3D goal, List<(Vector3D C, double R)> spheres, List<Vector3D> nodes)
    {
        void Add(Vector3D p)
        {
            foreach (var o in spheres)
                if (Vector3D.Distance(p, o.C) <= o.R)
                    return;
            nodes.Add(p);
        }
        foreach (var d in Directions)
        {
            Add(s.C + d * (s.R * 1.18 + 2));
            Add(s.C + d * (s.R * 1.6 + 10));   // further out, to get over the neighbours in a cluster
        }
        // A ring square to the direct line gives the shortest way round a single rock.
        Vector3D line = goal - start;
        Vector3D side = Vector3D.Cross(line, new Vector3D(0, 1, 0));
        if (side.Length() < 1e-3 * line.Length())
            side = Vector3D.Cross(line, new Vector3D(1, 0, 0));
        Vector3D up = Vector3D.Cross(line, side);
        side /= side.Length();
        up /= up.Length();
        for (int i = 0; i < RingPoints; i++)
        {
            double a = i * 2 * Math.PI / RingPoints;
            Add(s.C + (side * Math.Cos(a) + up * Math.Sin(a)) * (s.R * 1.06 + 2));
        }
    }

    private static List<Vector3D>? AStar(List<Vector3D> nodes, List<(Vector3D C, double R)> spheres, HashSet<int> active, HashSet<int> blockers, long deadline)
    {
        int n = nodes.Count;
        var cost = new double[n];
        var parent = new int[n];
        var closed = new bool[n];
        Array.Fill(cost, double.MaxValue);
        cost[0] = 0;
        parent[0] = -1;
        var open = new PriorityQueue<int, double>();
        open.Enqueue(0, Vector3D.Distance(nodes[0], nodes[1]));
        int expansions = 0;
        while (open.TryDequeue(out int cur, out _) && expansions < MaxExpansions && Stopwatch.GetTimestamp() < deadline)
        {
            if (closed[cur])
                continue;
            if (cur == 1)
            {
                var path = new List<Vector3D>();
                for (int i = 1; i > 0; i = parent[i])
                    path.Add(nodes[i]);
                path.Reverse();
                return path;
            }
            closed[cur] = true;
            expansions++;
            for (int next = 1; next < n; next++)
            {
                if (closed[next])
                    continue;
                double g = cost[cur] + Vector3D.Distance(nodes[cur], nodes[next]);
                if (g >= cost[next])
                    continue;
                int hit = FirstHit(nodes[cur], nodes[next], spheres);
                if (hit >= 0)
                {
                    if (!active.Contains(hit))
                        blockers.Add(hit);
                    continue;
                }
                cost[next] = g;
                parent[next] = cur;
                open.Enqueue(next, g + Vector3D.Distance(nodes[next], nodes[1]));
            }
        }
        return null;
    }

    private static List<Vector3D> Straighten(Vector3D start, List<Vector3D> path, List<(Vector3D C, double R)> spheres)
    {
        var result = new List<Vector3D>();
        Vector3D from = start;
        int i = 0;
        while (i < path.Count)
        {
            int far = i;
            for (int j = path.Count - 1; j > i; j--)
                if (FirstHit(from, path[j], spheres) < 0)
                {
                    far = j;
                    break;
                }
            result.Add(path[far]);
            from = path[far];
            i = far + 1;
        }
        return result;
    }

    // ------------------------------------------------------------------ geometry

    /// <summary>Obstacles with clearance added, shrunk where an end point is already (a little) inside it.</summary>
    private static List<(Vector3D C, double R)> Inflate(IReadOnlyList<Obstacle> obstacles, double clearance, Vector3D a, Vector3D b)
    {
        var list = new List<(Vector3D C, double R)>(obstacles.Count);
        foreach (var o in obstacles)
            list.Add((o.Center, Fit(o, clearance, a, b)));
        return list;
    }

    private static double Fit(in Obstacle o, double clearance, Vector3D a, Vector3D b)
    {
        double nearest = Math.Min(Vector3D.Distance(a, o.Center), Vector3D.Distance(b, o.Center));
        return Math.Max(0, Math.Min(o.Radius + clearance, nearest - 0.5));
    }

    /// <summary>Index of the sphere the segment meets first (by its closest approach), or -1.</summary>
    private static int FirstHit(Vector3D a, Vector3D b, List<(Vector3D C, double R)> spheres)
    {
        Vector3D d = b - a;
        double len2 = Vector3D.Dot(d, d);
        int hit = -1;
        double best = double.MaxValue;
        for (int i = 0; i < spheres.Count; i++)
        {
            var (c, r) = spheres[i];
            double t = len2 > 0 ? Math.Clamp(Vector3D.Dot(c - a, d) / len2, 0, 1) : 0;
            Vector3D off = a + d * t - c;
            if (Vector3D.Dot(off, off) < r * r && t < best)
            {
                best = t;
                hit = i;
            }
        }
        return hit;
    }

    private static bool Crosses(Vector3D a, Vector3D b, Vector3D c, double r)
    {
        Vector3D d = b - a;
        double len2 = Vector3D.Dot(d, d);
        double t = len2 > 0 ? Math.Clamp(Vector3D.Dot(c - a, d) / len2, 0, 1) : 0;
        Vector3D off = a + d * t - c;
        return Vector3D.Dot(off, off) < r * r;
    }

    /// <summary>How far along <paramref name="dir"/> until the point is outside every obstacle's clearance.</summary>
    private static double ExitDistance(Vector3D from, Vector3D dir, IReadOnlyList<Obstacle> obstacles, double clearance)
    {
        double t = 0;
        for (int pass = 0; pass < 24; pass++)
        {
            bool moved = false;
            foreach (var o in obstacles)
            {
                double r = o.Radius + clearance;
                Vector3D rel = from + dir * t - o.Center;
                double d2 = Vector3D.Dot(rel, rel);
                if (d2 >= r * r)
                    continue;
                double b = Vector3D.Dot(rel, dir);
                t += -b + Math.Sqrt(Math.Max(0, b * b - d2 + r * r)) + 2;
                moved = true;
            }
            if (!moved)
                break;
        }
        return t;
    }

    private static bool IsClear(ISpaceProbe? probe, Vector3D from, Vector3D to)
    {
        Vector3D d = to - from;
        double len = d.Length();
        return len < 0.5 || probe == null || probe.Clear(from, d / len, len, 0, out _) >= len - 0.5;
    }

    private static Vector3D[] Fibonacci(int n)
    {
        var result = new Vector3D[n];
        double golden = Math.PI * (3 - Math.Sqrt(5));
        for (int i = 0; i < n; i++)
        {
            double y = 1 - 2 * (i + 0.5) / n;
            double r = Math.Sqrt(1 - y * y);
            result[i] = new Vector3D(Math.Cos(golden * i) * r, y, Math.Sin(golden * i) * r);
        }
        return result;
    }
}
