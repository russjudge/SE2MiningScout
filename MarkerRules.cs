using Keen.VRage.Library.Mathematics;

namespace SE2MiningScout;

/// <summary>One GPS marker, reduced to what makes two of them the same: its name and where it is.</summary>
internal readonly record struct Marker(string Name, Vector3D Position);

/// <summary>
/// Which ore finds get a new marker. A find is already marked when the player has a marker with exactly the
/// same name ("{prefix} {ore}") within <see cref="SameSpot"/> of it, whoever placed it and whenever.
/// </summary>
internal static class MarkerRules
{
    /// <summary>
    /// Metres. A rescan of an untouched asteroid finds each deposit in exactly the same place, but the game
    /// trims a deposit's box to the ore that is left, so mining moves its centre. The scan itself counts ore of
    /// one kind within this distance as one find, so the same distance decides what is already marked.
    /// </summary>
    public const double SameSpot = 80;

    public static string NameFor(string prefix, string ore) => $"{prefix} {ore}";

    /// <summary>The markers to add for these finds, and the existing marker each other find is covered by.</summary>
    public static (List<Marker> Add, List<(Marker Find, Marker By)> Already) Sort(
        IEnumerable<OreFind> finds, string prefix, IReadOnlyList<Marker> existing)
    {
        var add = new List<Marker>();
        var already = new List<(Marker, Marker)>();
        foreach (var f in finds)
        {
            var wanted = new Marker(NameFor(prefix, f.Ore), f.Position);
            if (Nearest(wanted, existing) is Marker by)
                already.Add((wanted, by));
            else
                add.Add(wanted);
        }
        return (add, already);
    }

    private static Marker? Nearest(Marker wanted, IReadOnlyList<Marker> existing)
    {
        Marker? best = null;
        double bestDist = SameSpot;
        foreach (var m in existing)
        {
            if (!string.Equals(m.Name, wanted.Name, StringComparison.Ordinal))
                continue;
            double d = Vector3D.Distance(m.Position, wanted.Position);
            if (d < bestDist)
            {
                bestDist = d;
                best = m;
            }
        }
        return best;
    }
}
