using Keen.VRage.Library.Mathematics;

namespace SE2MiningScout;

/// <summary>A scout that is flying, as the other scouts need to know it.</summary>
/// <param name="Number">Lower numbers go first.</param>
/// <param name="Radius">Metres from its position to its furthest corner.</param>
/// <param name="Heading">Unit vector it is moving along; zero if it is (almost) standing still.</param>
/// <param name="StopLength">Metres it needs to come to a stop; 0 if it is (almost) standing still.</param>
/// <param name="LaneDir">Unit vector it wants to fly along next.</param>
/// <param name="LaneLength">How far it will go that way; 0 if it isn't going anywhere.</param>
/// <param name="Home">Where it will land again: the others keep off that spot.</param>
internal readonly record struct ScoutTrack(int Number, Vector3D Position, double Radius, Vector3D Heading, double StopLength, Vector3D LaneDir, double LaneLength, Vector3D Home)
{
    /// <summary>Standing still, so something to plan a route round rather than to give way to.</summary>
    public bool Parked => StopLength <= 0;
}

/// <summary>
/// Right of way between scouts. The look-ahead takes everything for standing still, which isn't enough for two
/// ships that close in on each other: both would brake too late. So:
///  - no scout flies into the space another one needs to stop in;
///  - a scout also keeps out of the stretch a scout with a lower number is about to fly, and waits beside it.
/// The lower number then finds the other one standing still and flies round it like round anything else. As the
/// numbers are all different, two scouts never wait for each other.
/// </summary>
internal static class Traffic
{
    private const double Gap = 15, TightGap = 3;  // m to keep between two scouts on top of their size

    /// <summary>How far the ship may go along the unit vector <paramref name="dir"/> before it gets into another
    /// scout's way; <see cref="double.MaxValue"/> if it doesn't.</summary>
    public static double Clear(Vector3D pos, Vector3D dir, double radius, int number, IReadOnlyList<ScoutTrack> scouts, bool tight, out int who)
    {
        double clear = double.MaxValue;
        who = 0;
        foreach (var s in scouts)
        {
            double least = radius + s.Radius + TightGap, room = tight ? least : radius + s.Radius + Gap;
            double d = Enter(pos, dir, s.Position, s.Position + s.Heading * s.StopLength, room, least, s.Position);
            if (s.Number < number && s.LaneLength > 0)
                d = Math.Min(d, Enter(pos, dir, s.Position, s.Position + s.LaneDir * s.LaneLength, room, least, s.Position));
            if (d < clear)
                (clear, who) = (d, s.Number);
        }
        return clear;
    }

    /// <summary>Distance along <paramref name="dir"/> to where the ship comes within <paramref name="room"/> of the
    /// line from <paramref name="a"/> to <paramref name="b"/>. If it is closer than that already, as close as it is now
    /// will do, but never less than <paramref name="least"/>.</summary>
    private static double Enter(Vector3D pos, Vector3D dir, Vector3D a, Vector3D b, double room, double least, Vector3D scout)
    {
        double now = Distance(pos, a, b);
        room = Math.Max(least, Math.Min(room, now - 0.5));
        if (now < room)
        {
            // In its way already (they start side by side, or it has just turned this way). Getting out is fine,
            // and so is flying on ahead of it; getting closer isn't.
            Vector3D to = scout - pos;
            bool closing = to.Length() > 0.1 && Vector3D.Dot(dir, to) > 0.3 * to.Length();
            return closing || Distance(pos + dir, a, b) < now - 0.05 ? 0 : double.MaxValue;
        }

        // First touch of a ray with a capsule: its side, or one of its ends.
        Vector3D line = b - a, from = pos - a;
        double len2 = Vector3D.Dot(line, line);
        double along = Vector3D.Dot(line, dir), start = Vector3D.Dot(line, from);
        double qa = len2 - along * along;
        if (len2 > 0.01 && qa > 1e-6 * len2)
        {
            double qb = len2 * Vector3D.Dot(dir, from) - start * along;
            double qc = len2 * Vector3D.Dot(from, from) - start * start - room * room * len2;
            double h = qb * qb - qa * qc;
            if (h < 0)
                return double.MaxValue;
            double t = (-qb - Math.Sqrt(h)) / qa;
            double where = start + t * along;
            if (where > 0 && where < len2)
                return t >= 0 ? t : double.MaxValue;
        }
        return Math.Min(Ball(pos, dir, a, room), Ball(pos, dir, b, room));
    }

    private static double Ball(Vector3D pos, Vector3D dir, Vector3D center, double radius)
    {
        Vector3D from = pos - center;
        double b = Vector3D.Dot(from, dir), h = b * b - Vector3D.Dot(from, from) + radius * radius;
        return b < 0 && h >= 0 ? -b - Math.Sqrt(h) : double.MaxValue;
    }

    private static double Distance(Vector3D p, Vector3D a, Vector3D b)
    {
        Vector3D line = b - a;
        double len2 = Vector3D.Dot(line, line);
        double t = len2 > 0.01 ? Math.Clamp(Vector3D.Dot(p - a, line) / len2, 0, 1) : 0;
        return Vector3D.Distance(p, a + line * t);
    }
}
