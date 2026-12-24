using Keen.VRage.Library.Mathematics;

namespace SE2MiningScout;

/// <summary>An asteroid for a miner to go to.</summary>
/// <param name="Prospect">Nobody has tagged anything there: it goes to look.</param>
/// <param name="Ores">The ores it wants that are known to be there (none when prospecting).</param>
internal sealed record MinerJob(AsteroidInfo Rock, bool Prospect, IReadOnlyList<string> Ores);

/// <summary>
/// What all mining drones share: which asteroids there are, which ore is known to be at which of them, and who
/// is working where. Ore is known from the player's GPS markers - any marker whose name ends in an ore's name
/// and that lies on an asteroid, whoever placed it - and from the miners' own scans. One miner works an asteroid
/// at a time. Plain data, used from the server tick only.
/// </summary>
internal sealed class MinerBoard
{
    private const double MarkerReach = 40;   // m outside an asteroid's sphere a marker may lie and still be on it

    private readonly Dictionary<string, AsteroidInfo> _known = new();
    private readonly Dictionary<string, int> _claims = new();                 // asteroid -> the miner working it
    private Dictionary<string, HashSet<string>> _tagged = new();              // asteroid -> ores marked there
    private readonly Dictionary<string, HashSet<string>> _found = new();      // asteroid -> ores a miner's scan found there
    private readonly HashSet<string> _scanned = new();                        // asteroids a miner has scanned
    private readonly HashSet<(string Rock, string Ore)> _spent = new();       // none of this ore (left) at this asteroid
    private IReadOnlyList<AsteroidInfo>? _seenRocks;
    private IReadOnlyList<Marker>? _seenMarkers;
    private IReadOnlyList<string> _ores = Array.Empty<string>();

    /// <summary>Every asteroid seen so far (they are all obstacles).</summary>
    public IReadOnlyCollection<AsteroidInfo> Known => _known.Values;

    public AsteroidInfo? Find(string? key) => key != null && _known.TryGetValue(key, out var a) ? a : null;

    /// <summary>Once per tick, before the miners: the asteroids and markers there are now.</summary>
    public void Refresh(IReadOnlyList<AsteroidInfo> streamed, IReadOnlyList<Marker> markers, IReadOnlyList<string> oreNames)
    {
        bool rocks = !ReferenceEquals(streamed, _seenRocks);
        if (!rocks && ReferenceEquals(markers, _seenMarkers) && ReferenceEquals(oreNames, _ores))
            return;
        _seenRocks = streamed;
        _seenMarkers = markers;
        _ores = oreNames;
        if (rocks)
            foreach (var a in streamed)
                _known[a.Key] = a;

        var tagged = new Dictionary<string, HashSet<string>>();
        foreach (var m in markers)
        {
            if (OreOf(m.Name, oreNames) is not string ore || RockAt(m.Position) is not AsteroidInfo rock)
                continue;
            if (!tagged.TryGetValue(rock.Key, out var set))
                tagged[rock.Key] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            set.Add(ore);
        }
        _tagged = tagged;
    }

    /// <summary>The ore a marker is for: its name is the ore's, or ends with a space and the ore's ("Scout Iron").</summary>
    public static string? OreOf(string marker, IReadOnlyList<string> oreNames)
    {
        string? best = null;
        foreach (var ore in oreNames)
        {
            if (ore.Length == 0 || !marker.EndsWith(ore, StringComparison.OrdinalIgnoreCase))
                continue;
            int before = marker.Length - ore.Length - 1;
            if ((before < 0 || marker[before] == ' ') && (best == null || ore.Length > best.Length))
                best = ore;
        }
        return best;
    }

    private AsteroidInfo? RockAt(Vector3D position)
    {
        AsteroidInfo? best = null;
        double bestDepth = -MarkerReach;
        foreach (var a in _known.Values)
        {
            double depth = a.Radius - Vector3D.Distance(a.Center, position);
            if (depth > bestDepth)
                (bestDepth, best) = (depth, a);
        }
        return best;
    }

    /// <summary>The nearest asteroid with ore this miner wants, or (if it may prospect) the nearest one nobody has
    /// looked at. It is this miner's from then on, until it calls <see cref="Release"/>.</summary>
    /// <param name="home">Asteroids count if their centre is within <paramref name="range"/> of here.</param>
    /// <param name="skip">Asteroids this miner couldn't get to.</param>
    public MinerJob? Next(int miner, Vector3D home, Vector3D from, double range, IReadOnlyList<string> wanted, bool prospect, IReadOnlySet<string> skip)
    {
        Release(miner);
        MinerJob? best = null;
        double bestDist = double.MaxValue;
        foreach (bool looking in stackalloc[] { false, true })
        {
            if (looking && (!prospect || best != null))
                break;
            foreach (var a in _known.Values)
            {
                double d = Vector3D.Distance(a.Center, from);
                if (d >= bestDist || !a.Measured || Vector3D.Distance(a.Center, home) > range || _claims.ContainsKey(a.Key) || skip.Contains(a.Key))
                    continue;
                if (looking)
                {
                    if (!_tagged.ContainsKey(a.Key) && !_scanned.Contains(a.Key))
                        (bestDist, best) = (d, new MinerJob(a, true, Array.Empty<string>()));
                }
                else if (Wanted(a.Key, wanted) is { Count: > 0 } ores)
                    (bestDist, best) = (d, new MinerJob(a, false, ores));
            }
        }
        if (best != null)
            _claims[best.Rock.Key] = miner;
        return best;
    }

    /// <summary>The ores of <paramref name="wanted"/> that are known to be at an asteroid and not mined out.</summary>
    private List<string> Wanted(string rock, IReadOnlyList<string> wanted)
    {
        var ores = new List<string>();
        _tagged.TryGetValue(rock, out var tagged);
        _found.TryGetValue(rock, out var found);
        foreach (var ore in wanted)
            if ((tagged?.Contains(ore) == true || found?.Contains(ore) == true) && !_spent.Contains((rock, ore.ToLowerInvariant())))
                ores.Add(ore);
        return ores;
    }

    /// <summary>How much there is to do for these ores around <paramref name="home"/>: asteroids with such ore, and
    /// asteroids nobody has looked at.</summary>
    public (int WithOre, int Unknown) Work(Vector3D home, double range, IReadOnlyList<string> wanted)
    {
        int withOre = 0, unknown = 0;
        foreach (var a in _known.Values)
        {
            if (Vector3D.Distance(a.Center, home) > range)
                continue;
            if (Wanted(a.Key, wanted).Count > 0)
                withOre++;
            else if (!_tagged.ContainsKey(a.Key) && !_scanned.Contains(a.Key))
                unknown++;
        }
        return (withOre, unknown);
    }

    /// <summary>What the miners know and who works where, for the missions file. Ore markers aren't in it: those are
    /// the player's, saved with the world.</summary>
    public MinerBoardSave Save() => new()
    {
        Known = _known.Values.Select(AsteroidSave.Of).ToList(),
        Claims = new Dictionary<string, int>(_claims),
        Found = _found.ToDictionary(p => p.Key, p => p.Value.ToList()),
        Scanned = _scanned.ToList(),
        Spent = _spent.Select(p => new List<string> { p.Rock, p.Ore }).ToList(),
    };

    /// <summary>As it was when the world was saved. A miner that doesn't come back lets go of its asteroid with
    /// <see cref="Release"/>.</summary>
    public void Restore(MinerBoardSave s)
    {
        foreach (var a in s.Known)
            _known[a.Key] = a.ToInfo();
        foreach (var (rock, miner) in s.Claims)
            _claims[rock] = miner;
        foreach (var (rock, ores) in s.Found)
            _found[rock] = new HashSet<string>(ores, StringComparer.OrdinalIgnoreCase);
        _scanned.UnionWith(s.Scanned);
        foreach (var pair in s.Spent)
            if (pair.Count == 2)
                _spent.Add((pair[0], pair[1].ToLowerInvariant()));
        _seenRocks = null;   // the next Refresh takes the asteroids streamed in this session on top
    }

    /// <summary>Whether an asteroid has no ore marker at all.</summary>
    public bool Untagged(string rock) => !_tagged.ContainsKey(rock);

    public void Release(int miner)
    {
        foreach (var key in _claims.Where(c => c.Value == miner).Select(c => c.Key).ToList())
            _claims.Remove(key);
    }

    /// <summary>A miner has scanned an asteroid: these ores are there.</summary>
    public void Scanned(string rock, IEnumerable<string> ores)
    {
        _scanned.Add(rock);
        if (!_found.TryGetValue(rock, out var set))
            _found[rock] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ore in ores)
            set.Add(ore);
    }

    /// <summary>There is none of this ore (left) at an asteroid, whatever its markers say.</summary>
    public void Spent(string rock, string ore) => _spent.Add((rock, ore.ToLowerInvariant()));
}
