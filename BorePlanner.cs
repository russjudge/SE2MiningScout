using Keen.VRage.Library.Mathematics;

namespace SE2MiningScout;

/// <summary>One ship drill as the Game\ side reads it. Grid local, metres.</summary>
/// <param name="Brush">Centre of the sphere it clears.</param>
/// <param name="Axis">Unit vector it points along.</param>
/// <param name="MineRadius">Radius of that sphere when mining (the ore is collected).</param>
/// <param name="DigRadius">Radius when digging (the rock is just removed).</param>
internal readonly record struct DrillHead(Vector3 Brush, Vector3 Axis, double MineRadius, double DigRadius);

/// <summary>A box of the ship's hull - a block, or one part of a block - grid local, metres.</summary>
/// <param name="Block">What the player calls the block it belongs to.</param>
internal readonly record struct HullBox(Vector3 Min, Vector3 Max, string Block);

/// <summary>
/// A ship's drills taken together, as the mission needs them: which way they point, where the middle of what
/// they clear is, how wide a hole they cut and whether the ship gets through it.
/// </summary>
/// <param name="Nose">Unit vector the drills point along, grid local.</param>
/// <param name="Tool">The middle of the drills' brushes, along the ship's nose, "up" and side axes (see <see cref="ShipState.UpAxis"/>).</param>
/// <param name="MineRadius">Radius round <paramref name="Tool"/> that mining clears for certain.</param>
/// <param name="DigRadius">The same for digging.</param>
/// <param name="FitsMine">The whole ship passes through the hole mining leaves, so it needs to dig only to get to the ore.</param>
/// <param name="DigsRoom">It doesn't, but digging gives the hull room: the mission backs up and digs as it goes.
/// When neither holds the ship mines straight on and sees how far it gets (<see cref="Warning"/> says what is in the way).</param>
/// <param name="Problem">Why this ship can't mine at all, or null.</param>
/// <param name="Advance">When <paramref name="DigsRoom"/>: how far past the spot it last dug at the drills can go, mining
/// only, before its hull meets rock that hasn't been dug away.</param>
/// <param name="Spacing">... and how far apart at most the spots it digs at may be, for the hole to stay wide enough between them.</param>
/// <param name="Reach">How far from <paramref name="Tool"/> the drills remove rock at most, seen from the front.</param>
internal sealed record DrillRig(Vector3 Nose, Vector3D Tool, double MineRadius, double DigRadius, bool FitsMine, bool DigsRoom, int Drills, string? Problem,
                                double Advance = double.MaxValue, double Spacing = double.MaxValue, double Reach = 0)
{
    // m to spare between the hull and the wall of the hole. Small on purpose: a ship wrongly taken to fit backs up
    // and digs where its hull is held up, one wrongly taken not to fit digs away ore all the way for nothing.
    public const double Margin = 0.1;
    public const double LeastRoom = 0.5;     // a ship that can't get this far on what it digs gets nothing from backing up to dig
    private const double Sample = 0.25;      // m between the points the hull is measured at
    private const double MostRoom = 6;

    /// <summary>What may not get through the hole, in the player's words, or null. The ship mines all the same:
    /// this is a calculation, the rock has the last word.</summary>
    public string? Warning { get; init; }

    /// <summary>The ship and its hole as seen from the front, for the player and the log.</summary>
    public string Sizes { get; init; } = "";

    private readonly record struct Ball(Vector3D At, double Mine, double Dig)
    {
        public double Radius(bool mining) => mining ? Mine : Dig;
    }

    /// <param name="heads">Every drill that runs, whichever way it points.</param>
    /// <param name="hull">The ship's blocks.</param>
    public static DrillRig From(IReadOnlyList<DrillHead> heads, IReadOnlyList<HullBox> hull)
    {
        if (heads.Count == 0)
            return new DrillRig(new Vector3(0, 0, -1), default, 0, 0, false, false, 0, "This ship needs a ship drill");
        // It bores the way most of its drills point.
        Vector3 nose = heads.GroupBy(h => Snap(h.Axis)).OrderByDescending(g => g.Count()).First().Key;
        var frame = new ShipState { Nose = nose };
        Vector3 up = frame.UpAxis, side = Vector3.Cross(nose, up);
        Vector3D Along(Vector3 p) => new(Vector3.Dot(p, nose), Vector3.Dot(p, up), Vector3.Dot(p, side));

        // A drill clears a ball round its head whichever way it points, and all of them run while the ship bores:
        // the ones that point sideways widen the hole for what comes behind them.
        var balls = heads.Select(h => new Ball(Along(h.Brush), h.MineRadius, h.DigRadius)).ToList();
        var front = heads.Where(h => Snap(h.Axis) == nose).Select(h => Along(h.Brush)).ToList();

        // The hole is planned round the middle of the drills that point forward - unless that is in a gap
        // between them: then round the one of them that clears the most round itself.
        var tool = new Vector3D(front.Average(b => b.X), front.Average(b => b.Y), front.Average(b => b.Z));
        double mine = Inscribed(tool, balls, true);
        if (mine < 0.75 * balls.Min(b => b.Mine))
        {
            Vector3D middle = tool;
            foreach (var b in front.OrderBy(b => Vector3D.DistanceSquared(b, middle)))
            {
                double r = Inscribed(b, balls, true);
                if (r > mine + 0.01)
                    (mine, tool) = (r, b);
            }
        }
        double dig = Math.Max(mine, Inscribed(tool, balls, false));

        // The hull seen from the front: at every spot, how far forward it comes there and which block that is.
        // (What is behind a spot follows it through the same rock, so the foremost part is the one that counts.)
        var outline = new Dictionary<(int, int), (Vector3D At, string Block)>();
        foreach (var box in hull)
        {
            Vector3D a = Along(box.Min), b = Along(box.Max);
            double x = Math.Max(a.X, b.X), y0 = Math.Min(a.Y, b.Y), y1 = Math.Max(a.Y, b.Y), z0 = Math.Min(a.Z, b.Z), z1 = Math.Max(a.Z, b.Z);
            int ny = Math.Max(1, (int)Math.Ceiling((y1 - y0) / Sample - 1e-6)), nz = Math.Max(1, (int)Math.Ceiling((z1 - z0) / Sample - 1e-6));
            for (int i = 0; i <= ny; i++)
            {
                for (int j = 0; j <= nz; j++)
                {
                    var p = new Vector3D(x, y0 + (y1 - y0) * i / ny, z0 + (z1 - z0) * j / nz);
                    var key = ((int)Math.Round(p.Y * 8), (int)Math.Round(p.Z * 8));
                    if (!outline.TryGetValue(key, out var have) || x > have.At.X)
                        outline[key] = (p, box.Block);
                }
            }
        }

        // Where the hull is inside what mining clears there is nothing to it. Where it isn't, digging has to
        // make the room: at one spot that clears a stretch along the line the point moves on, and the point
        // can follow the drills as far as that stretch goes.
        double advance = MostRoom, spacing = MostRoom, worst = double.MinValue;
        int needRoom = 0, stuck = 0;
        (Vector3D At, string Block) worstPart = default, tightPart = default;
        var stretches = new List<(double From, double To)>();
        foreach (var part in outline.Values)
        {
            Vector3D p = part.At;
            if (Clearance(p, balls, true) >= Margin)
                continue;
            stretches.Clear();
            foreach (var b in balls)
            {
                double r = b.Dig - Margin, apart2 = (p.Y - b.At.Y) * (p.Y - b.At.Y) + (p.Z - b.At.Z) * (p.Z - b.At.Z);
                if (r <= 0 || apart2 >= r * r)
                    continue;
                double half = Math.Sqrt(r * r - apart2);
                stretches.Add((b.At.X - half, b.At.X + half));
            }
            // The foremost stretch, with the ones that join on to it behind.
            stretches.Sort((s, t) => t.To.CompareTo(s.To));
            double to = stretches.Count > 0 ? stretches[0].To : double.MinValue, from = to;
            foreach (var s in stretches)
            {
                if (s.To < from)
                    break;
                from = Math.Min(from, s.From);
            }
            if (stretches.Count == 0 || p.X > to)
            {
                // Outside what digging clears as well: nothing the drills do makes room for this.
                stuck++;
                double beyond = -Clearance(p, balls, false);
                if (beyond > worst)
                    (worst, worstPart) = (beyond, part);
                continue;
            }
            needRoom++;
            if (Math.Min(to - p.X, to - from) < Math.Min(advance, spacing))
                tightPart = part;
            advance = Math.Min(advance, to - p.X);
            spacing = Math.Min(spacing, to - from);
        }
        // Planned digging only where the sums say it is all the ship needs: where they say it doesn't get through
        // at all they may as well be wrong, and then it does best mining straight on and digging where it is held up.
        bool digsRoom = needRoom > 0 && stuck == 0 && Math.Min(advance, spacing) >= LeastRoom;

        // Sizes as seen from the front, side to side by top to bottom.
        string Size(double wide, double high) => $"{wide:0.#} x {high:0.#} m";
        string Hole(bool mining) => Size(balls.Max(b => b.At.Z + b.Radius(mining)) - balls.Min(b => b.At.Z - b.Radius(mining)),
                                         balls.Max(b => b.At.Y + b.Radius(mining)) - balls.Min(b => b.At.Y - b.Radius(mining)));
        string ship = outline.Count == 0 ? "?" : Size(outline.Values.Max(o => o.At.Z) - outline.Values.Min(o => o.At.Z),
                                                      outline.Values.Max(o => o.At.Y) - outline.Values.Min(o => o.At.Y));
        string sizes = $"ship {ship}, hole {Hole(true)} mining and {Hole(false)} digging";

        string? warning = null;
        if (stuck > 0)
        {
            double behind = tool.X - worstPart.At.X;
            bool ahead = balls.Any(b => Math.Sqrt((worstPart.At.Y - b.At.Y) * (worstPart.At.Y - b.At.Y) + (worstPart.At.Z - b.At.Z) * (worstPart.At.Z - b.At.Z)) < b.Dig - Margin);
            string what = ahead ? $"its {worstPart.Block} is ahead of where the drills cut"
                : $"its {worstPart.Block} sticks out about {Math.Max(0.1, worst):0.#} m past it" + (behind > 2 ? $", {behind:0} m behind the drill heads" : "");
            warning = $"This ship might not fit the hole its drills cut: {what} ({sizes}). It tries all the same, and gives a hole up where its hull is held up.";
        }
        else if (needRoom > 0 && !digsRoom)
            warning = $"This ship might not fit the hole its drills cut: its {tightPart.Block} is too near the drill heads for digging to give it room ({sizes}). " +
                      "It tries all the same, and gives a hole up where its hull is held up.";

        double reach = balls.Max(b => Math.Sqrt((b.At.Y - tool.Y) * (b.At.Y - tool.Y) + (b.At.Z - tool.Z) * (b.At.Z - tool.Z)) + Math.Max(b.Mine, b.Dig));
        return new DrillRig(nose, tool, mine, dig, needRoom == 0 && stuck == 0, digsRoom, heads.Count, null,
                            digsRoom ? advance : double.MaxValue, digsRoom ? spacing : double.MaxValue, reach)
        {
            Warning = warning,
            Sizes = sizes,
        };
    }

    /// <summary>
    /// How far inside the hole a point of the hull is (negative: outside). Going forward, each drill clears a
    /// tunnel as wide as its ball, round-ended at the front: a point behind a drill's head needs only to be
    /// within the tunnel's width, one further forward has to be inside the ball itself.
    /// </summary>
    private static double Clearance(Vector3D p, List<Ball> balls, bool mining)
    {
        double best = double.MinValue;
        foreach (var b in balls)
        {
            double apart = Math.Sqrt((p.Y - b.At.Y) * (p.Y - b.At.Y) + (p.Z - b.At.Z) * (p.Z - b.At.Z)), ahead = p.X - b.At.X;
            best = Math.Max(best, b.Radius(mining) - (ahead <= 0 ? apart : Math.Sqrt(apart * apart + ahead * ahead)));
        }
        return best;
    }

    /// <summary>The nearest of the six grid directions.</summary>
    private static Vector3 Snap(Vector3 v)
    {
        float x = Math.Abs(v.X), y = Math.Abs(v.Y), z = Math.Abs(v.Z);
        return x >= y && x >= z ? new Vector3(Math.Sign(v.X), 0, 0) : y >= z ? new Vector3(0, Math.Sign(v.Y), 0) : new Vector3(0, 0, Math.Sign(v.Z));
    }

    /// <summary>The largest circle round <paramref name="tool"/> (seen along the nose) that lies inside the drills' holes.</summary>
    private static double Inscribed(Vector3D tool, List<Ball> balls, bool mining)
    {
        double least = double.MaxValue;
        for (int i = 0; i < 48; i++)
        {
            double a = i * Math.PI / 24, reach = 0;
            for (double t = 0; t < 40; t += 0.05)
            {
                double y = tool.Y + Math.Cos(a) * t, z = tool.Z + Math.Sin(a) * t;
                bool inside = false;
                foreach (var b in balls)
                {
                    double r = b.Radius(mining);
                    inside |= (b.At.Y - y) * (b.At.Y - y) + (b.At.Z - z) * (b.At.Z - z) <= r * r;
                }
                if (!inside)
                    break;
                reach = t;
            }
            least = Math.Min(least, reach);
        }
        return least;
    }
}

/// <summary>One straight hole to drill.</summary>
/// <param name="Line">Where the middle of the drills' brushes crosses the plan's plane (through <see cref="BorePlan.Centre"/>).</param>
/// <param name="From">Metres along the plan's direction, from that plane, to where this hole's ore begins.</param>
/// <param name="To">... and to where it ends.</param>
/// <param name="Voxels">Ore within reach of this hole.</param>
internal readonly record struct Bore(Vector3D Line, double From, double To, int Voxels);

/// <summary>How to mine one body of ore: parallel holes, in the order to drill them.</summary>
/// <param name="Dir">Unit vector every hole is drilled along, into the rock.</param>
/// <param name="Centre">The middle of the ore.</param>
internal sealed record BorePlan(Vector3D Dir, Vector3D Centre, IReadOnlyList<Bore> Bores, int Voxels);

/// <summary>
/// Lays out the holes for a body of ore. They all run the same way - from the nearest side of the asteroid
/// straight toward its middle - on a honeycomb pattern seen from that side, one hole wherever there is ore.
/// </summary>
internal static class BorePlanner
{
    public const int MaxBores = 80;

    /// <param name="ore">The middle of every ore voxel, world.</param>
    /// <param name="from">Where the ship is: the first hole is the one nearest to it.</param>
    /// <param name="reach">How far from a hole's middle line the drills collect ore.</param>
    /// <param name="pitch">Distance between two holes.</param>
    public static BorePlan? Plan(IReadOnlyList<Vector3D> ore, Vector3D rockCentre, Vector3D from, double reach, double pitch)
    {
        if (ore.Count == 0)
            return null;
        Vector3D centre = default;
        foreach (var p in ore)
            centre += p;
        centre /= ore.Count;

        // From the side the ore is nearest to; ore in the very middle, from where the ship is.
        Vector3D dir = rockCentre - centre;
        if (dir.Length() < 3)
            dir = rockCentre - from;
        if (dir.Length() < 1e-3)
            dir = new Vector3D(0, 0, -1);
        dir /= dir.Length();
        Vector3D u = Vector3D.Cross(dir, Math.Abs(dir.Y) < 0.9 ? new Vector3D(0, 1, 0) : new Vector3D(1, 0, 0));
        u /= u.Length();
        Vector3D v = Vector3D.Cross(dir, u);

        // Each voxel goes to the hole whose honeycomb cell it is in.
        double rowHeight = pitch * Math.Sqrt(3) / 2;
        var cells = new Dictionary<(int Q, int R), (double From, double To, int Voxels)>();
        foreach (var p in ore)
        {
            Vector3D rel = p - centre;
            double x = Vector3D.Dot(rel, u), y = Vector3D.Dot(rel, v), z = Vector3D.Dot(rel, dir);
            var cell = Cell(x, y, pitch, rowHeight);
            var (cx, cy) = Middle(cell, pitch, rowHeight);
            if ((x - cx) * (x - cx) + (y - cy) * (y - cy) > reach * reach)
                continue;   // between two holes of a ship that has to dig itself room: lost
            cells[cell] = cells.TryGetValue(cell, out var c) ? (Math.Min(c.From, z), Math.Max(c.To, z), c.Voxels + 1) : (z, z, 1);
        }
        if (cells.Count == 0)
            return null;

        // Nearest first, then always the nearest one that is left.
        Vector3D start = from - centre;
        double atX = Vector3D.Dot(start, u), atY = Vector3D.Dot(start, v);
        var left = cells.OrderByDescending(c => c.Value.Voxels).Take(MaxBores).ToDictionary(c => c.Key, c => c.Value);
        var bores = new List<Bore>(left.Count);
        while (left.Count > 0)
        {
            var next = left.MinBy(c => Square(Middle(c.Key, pitch, rowHeight), atX, atY));
            left.Remove(next.Key);
            (atX, atY) = Middle(next.Key, pitch, rowHeight);
            bores.Add(new Bore(centre + u * atX + v * atY, next.Value.From, next.Value.To, next.Value.Voxels));
        }
        return new BorePlan(dir, centre, bores, bores.Sum(b => b.Voxels));
    }

    private static double Square((double X, double Y) p, double x, double y) => (p.X - x) * (p.X - x) + (p.Y - y) * (p.Y - y);

    private static (double X, double Y) Middle((int Q, int R) cell, double pitch, double rowHeight) =>
        (pitch * (cell.Q + cell.R / 2.0), rowHeight * cell.R);

    /// <summary>The honeycomb cell a point is in.</summary>
    private static (int Q, int R) Cell(double x, double y, double pitch, double rowHeight)
    {
        double r = y / rowHeight, q = x / pitch - r / 2, s = -q - r;
        double rq = Math.Round(q), rr = Math.Round(r), rs = Math.Round(s);
        double dq = Math.Abs(rq - q), dr = Math.Abs(rr - r), ds = Math.Abs(rs - s);
        if (dq > dr && dq > ds)
            rq = -rr - rs;
        else if (dr > ds)
            rr = -rq - rs;
        return ((int)rq, (int)rr);
    }
}

/// <summary>Ore voxels in buckets, to ask quickly whether there is ore near a point.</summary>
internal sealed class OreField
{
    private const double Bucket = 4;
    private readonly Dictionary<(int, int, int), List<Vector3D>> _buckets = new();

    public int Count { get; }

    public OreField(IReadOnlyList<Vector3D> ore)
    {
        Count = ore.Count;
        foreach (var p in ore)
        {
            var key = Key(p);
            if (!_buckets.TryGetValue(key, out var list))
                _buckets[key] = list = new List<Vector3D>();
            list.Add(p);
        }
    }

    private static (int, int, int) Key(Vector3D p) => ((int)Math.Floor(p.X / Bucket), (int)Math.Floor(p.Y / Bucket), (int)Math.Floor(p.Z / Bucket));

    public bool Near(Vector3D point, double radius)
    {
        int reach = (int)Math.Ceiling(radius / Bucket);
        var (x, y, z) = Key(point);
        for (int i = x - reach; i <= x + reach; i++)
            for (int j = y - reach; j <= y + reach; j++)
                for (int k = z - reach; k <= z + reach; k++)
                    if (_buckets.TryGetValue((i, j, k), out var list))
                        foreach (var p in list)
                            if (Vector3D.DistanceSquared(p, point) <= radius * radius)
                                return true;
        return false;
    }
}
