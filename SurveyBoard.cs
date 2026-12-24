using System.Diagnostics;
using Keen.VRage.Library.Mathematics;

namespace SE2MiningScout;

/// <summary>
/// The survey all scouts share: which asteroids there are, which are done, and whose turn it is to do the rest.
/// Every asteroid belongs to one scout at a time, so no two ever fly to the same one. Plain data, used from the
/// server tick only.
///
/// How the work is shared out: the asteroids are grouped by the direction they lie in, one group per scout, and
/// each scout gets the group that is closest to it. Then asteroids are handed over from the scout with the most
/// flying left to one that can do them sooner, until that doesn't help any more. It is shared out again when a
/// scout joins; when one leaves, or runs out of work, the others' lists are evened out.
/// </summary>
internal sealed class SurveyBoard
{
    private const double StopCost = 400;          // a stop costs as much time as flying this many metres
    private const double MaxMilliseconds = 4;     // it runs on the simulation thread; it goes on next time
    private const double SameBase = 500;          // scouts that start this close together cover each other's range too
    private const int GiveUpAfter = 2;            // scouts that couldn't do an asteroid before nobody tries again

    private sealed class Member
    {
        public required int Number;
        public required Vector3D Home;
        public Vector3D Position;
        public string? Claim;                     // the one it is flying to or scanning; never taken away
        public List<AsteroidInfo> Tour = new();   // the rest of its work, in flying order
        public double Cost;                       // metres left to fly, stops included
    }

    private readonly Dictionary<string, AsteroidInfo> _known = new();
    private readonly HashSet<string> _surveyed = new();
    private readonly Dictionary<string, HashSet<int>> _skipped = new();
    private readonly SortedDictionary<int, Member> _members = new();
    private readonly List<Vector3D> _homes = new();     // of every scout that took part
    private IReadOnlyList<AsteroidInfo>? _seen;
    private double _range;
    private bool _shareOut;                             // someone joined: share everything out again
    private bool _unshared = true;                      // something may have no owner yet

    /// <summary>Every asteroid seen during this survey, in range or not (they are all obstacles).</summary>
    public IReadOnlyCollection<AsteroidInfo> Known => _known.Values;
    public int SurveyedCount => _surveyed.Count;
    /// <summary>Asteroids within range of any scout's start point.</summary>
    public int InRangeCount { get; private set; }
    public bool Active => _members.Count > 0;

    /// <summary>Once per tick, before the scouts: the asteroids there are now.</summary>
    public void Refresh(IReadOnlyList<AsteroidInfo> streamed, double range)
    {
        if (ReferenceEquals(streamed, _seen) && range == _range)
            return;
        _seen = streamed;
        _range = range;
        foreach (var a in streamed)
            _known[a.Key] = a;
        _unshared = true;
        Count();
    }

    private void Count() => InRangeCount = _known.Values.Count(a => _homes.Any(h => Vector3D.Distance(a.Center, h) <= _range));

    /// <summary>A scout takes part from here. The first one starts a new survey.</summary>
    public void Join(int number, Vector3D home)
    {
        if (_members.Count == 0)
        {
            _known.Clear();
            _surveyed.Clear();
            _skipped.Clear();
            _homes.Clear();
            foreach (var a in _seen ?? Array.Empty<AsteroidInfo>())
                _known[a.Key] = a;
        }
        _members[number] = new Member { Number = number, Home = home, Position = home };
        _homes.Add(home);
        _shareOut = true;
        Count();
    }

    /// <summary>The survey as it is, for the missions file.</summary>
    public SurveySave Save() => new()
    {
        Known = _known.Values.Select(AsteroidSave.Of).ToList(),
        Surveyed = _surveyed.ToList(),
        Skipped = _skipped.ToDictionary(p => p.Key, p => p.Value.ToList()),
        Homes = _homes.Select(V3.Of).ToList(),
        Members = _members.Values.Select(m => new SurveyMemberSave
        {
            Number = m.Number,
            Home = V3.Of(m.Home),
            Position = V3.Of(m.Position),
            Claim = m.Claim,
            Tour = m.Tour.Select(a => a.Key).ToList(),
        }).ToList(),
    };

    /// <summary>The survey as it was when the world was saved, its scouts included, each with the work it had. A scout
    /// that doesn't come back is taken off with <see cref="Leave"/>, and the others share its work.</summary>
    public void Restore(SurveySave s)
    {
        _known.Clear();
        _surveyed.Clear();
        _skipped.Clear();
        _members.Clear();
        _homes.Clear();
        foreach (var a in s.Known)
            _known[a.Key] = a.ToInfo();
        _surveyed.UnionWith(s.Surveyed);
        foreach (var (key, who) in s.Skipped)
            _skipped[key] = new HashSet<int>(who);
        _homes.AddRange(s.Homes.Select(h => h.ToD()));
        foreach (var m in s.Members)
            _members[m.Number] = new Member
            {
                Number = m.Number,
                Home = m.Home.ToD(),
                Position = m.Position.ToD(),
                Claim = m.Claim,
                Tour = m.Tour.Select(k => Find(k)).Where(a => a.HasValue).Select(a => a!.Value).ToList(),
            };
        _seen = null;      // the next Refresh takes the asteroids streamed in this session on top
        _shareOut = false; // each keeps its own work...
        _unshared = true;  // ... and what nobody had gets an owner
        Count();
    }

    /// <summary>A scout stops taking part; what it hadn't done goes to the others.</summary>
    public void Leave(int number)
    {
        if (_members.Remove(number))
            _unshared = true;
    }

    public void MovedTo(int number, Vector3D position)
    {
        if (_members.TryGetValue(number, out var m))
            m.Position = position;
    }

    public AsteroidInfo? Find(string? key) => key != null && _known.TryGetValue(key, out var a) ? a : null;

    /// <summary>The asteroid is surveyed (also if the scout had moved on, or somebody had given up on it).</summary>
    public void Done(int number, string key)
    {
        _surveyed.Add(key);
        _skipped.Remove(key);
        Release(number, key);
        foreach (var m in _members.Values)
            m.Tour.RemoveAll(a => a.Key == key);
    }

    /// <summary>This scout can't do it. Another one may still try.</summary>
    public void Skip(int number, string key)
    {
        if (!_skipped.TryGetValue(key, out var who))
            _skipped[key] = who = new HashSet<int>();
        who.Add(number);
        Release(number, key);
        _unshared = true;
    }

    private void Release(int number, string key)
    {
        if (_members.TryGetValue(number, out var m) && m.Claim == key)
            m.Claim = null;
    }

    /// <summary>How many asteroids this scout still has to do, the current one included.</summary>
    public int Left(int number) => _members.TryGetValue(number, out var m) ? m.Tour.Count + (m.Claim != null ? 1 : 0) : 0;

    /// <summary>Whether something has turned up for a scout that had nothing left to do.</summary>
    public bool HasWork(int number)
    {
        if (!_members.TryGetValue(number, out var m))
            return false;
        Share();
        return m.Tour.Count > 0;
    }

    /// <summary>The next asteroid for this scout, which is then its own until it is done or skipped. Null: nothing
    /// is left, or the others will have done the rest sooner.</summary>
    public AsteroidInfo? Next(int number, Vector3D from)
    {
        if (!_members.TryGetValue(number, out var m))
            return null;
        m.Claim = null;
        m.Position = from;
        Share();
        if (m.Tour.Count == 0 && _members.Count > 1)
            EvenOut();
        if (m.Tour.Count == 0)
            return null;
        Plan(m);
        var next = m.Tour[0];
        m.Tour.RemoveAt(0);
        m.Claim = next.Key;
        return next;
    }

    // ------------------------------------------------------------------ sharing out

    private bool MayDo(Member m, AsteroidInfo a) =>
        _homes.Any(h => Vector3D.Distance(a.Center, h) <= _range && Vector3D.Distance(h, m.Home) <= SameBase) &&
        !(_skipped.TryGetValue(a.Key, out var who) && who.Contains(m.Number));

    /// <summary>Gives every asteroid that is left an owner.</summary>
    private void Share()
    {
        if (!_shareOut && !_unshared)
            return;
        var claimed = _members.Values.Where(m => m.Claim != null).Select(m => m.Claim!).ToHashSet();
        var left = _known.Values.Where(a => !_surveyed.Contains(a.Key) && !claimed.Contains(a.Key) &&
                                            !(_skipped.TryGetValue(a.Key, out var who) && who.Count >= GiveUpAfter)).ToList();
        var owners = new Dictionary<string, Member>();
        if (_shareOut && _members.Count > 1)
            ByDirection(left, owners);
        else
            foreach (var m in _members.Values)
                foreach (var a in m.Tour)
                    if (MayDo(m, a))
                        owners[a.Key] = m;

        foreach (var m in _members.Values)
            m.Tour.Clear();
        var orphans = new List<AsteroidInfo>();
        foreach (var a in left)
            if (owners.TryGetValue(a.Key, out var m))
                m.Tour.Add(a);          // with its latest position and size
            else
                orphans.Add(a);
        foreach (var m in _members.Values)
            Plan(m);
        foreach (var a in orphans)
        {
            Member? best = null;
            double least = double.MaxValue;
            int where = 0;
            foreach (var m in _members.Values)
            {
                if (!MayDo(m, a))
                    continue;
                var (at, extra) = CheapestPlace(m, a);
                if (m.Cost + extra < least)
                    (best, least, where) = (m, m.Cost + extra, at);
            }
            if (best == null)
                continue;
            best.Tour.Insert(where, a);
            best.Cost = least;
        }
        _shareOut = _unshared = false;
        if (_members.Count > 1)
            EvenOut();
    }

    /// <summary>One group of neighbouring directions per scout (k-means on the directions, as seen from the middle of
    /// the start points), each group to the scout closest to it.</summary>
    private void ByDirection(List<AsteroidInfo> left, Dictionary<string, Member> owners)
    {
        var members = _members.Values.ToList();
        int groups = Math.Min(members.Count, left.Count);
        if (groups == 0)
            return;
        Vector3D middle = Vector3D.Zero;
        foreach (var m in members)
            middle += m.Home / members.Count;
        var dirs = left.Select(a => Unit(a.Center - middle)).ToList();

        // Start from directions as far apart as possible, beginning with the furthest asteroid.
        var axes = new List<Vector3D> { dirs[Best(left.Count, i => Vector3D.Distance(left[i].Center, middle))] };
        while (axes.Count < groups)
            axes.Add(dirs[Best(left.Count, i => -axes.Max(x => Vector3D.Dot(x, dirs[i])))]);
        var group = new int[left.Count];
        for (int round = 0; round < 10; round++)
        {
            for (int i = 0; i < left.Count; i++)
                group[i] = Best(groups, g => Vector3D.Dot(axes[g], dirs[i]));
            for (int g = 0; g < groups; g++)
            {
                var sum = Vector3D.Zero;
                for (int i = 0; i < left.Count; i++)
                    if (group[i] == g)
                        sum += dirs[i];
                if (sum.Length() > 0.01)
                    axes[g] = sum / sum.Length();
            }
        }

        // Which scout takes which group: the cheapest pairs first, then swap while that helps.
        var centers = new Vector3D[groups];
        for (int g = 0; g < groups; g++)
        {
            var mine = Enumerable.Range(0, left.Count).Where(i => group[i] == g).ToList();
            foreach (int i in mine)
                centers[g] += left[i].Center / mine.Count;
        }
        double Far(int m, int g) => g < 0 ? 0 : Vector3D.Distance(members[m].Position, centers[g]);
        var takes = Enumerable.Repeat(-1, members.Count).ToArray();
        var pairs = from m in Enumerable.Range(0, members.Count)
                    from g in Enumerable.Range(0, groups)
                    orderby Far(m, g)
                    select (m, g);
        foreach (var (m, g) in pairs)
            if (takes[m] < 0 && !takes.Contains(g))
                takes[m] = g;
        for (bool better = true; better;)
        {
            better = false;
            for (int a = 0; a < takes.Length; a++)
                for (int b = a + 1; b < takes.Length; b++)
                    if (Far(a, takes[b]) + Far(b, takes[a]) < Far(a, takes[a]) + Far(b, takes[b]) - 1)
                    {
                        (takes[a], takes[b]) = (takes[b], takes[a]);
                        better = true;
                    }
        }
        for (int i = 0; i < left.Count; i++)
        {
            int who = Array.IndexOf(takes, group[i]);
            if (who >= 0 && MayDo(members[who], left[i]))
                owners[left[i].Key] = members[who];
        }
    }

    /// <summary>Hands asteroids over from the scout that would be home last, as long as that gets everyone home sooner.</summary>
    private void EvenOut()
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed.TotalMilliseconds < MaxMilliseconds)
        {
            Member last = _members.Values.MaxBy(m => m.Cost)!;
            Member? to = null;
            int from = 0, at = 0;
            double soonest = last.Cost - 1, added = 0, flown = double.MaxValue;
            for (int i = 0; i < last.Tour.Count; i++)
            {
                double without = last.Cost - Detour(last, i);
                foreach (var m in _members.Values)
                {
                    if (m == last || !MayDo(m, last.Tour[i]))
                        continue;
                    var (place, extra) = CheapestPlace(m, last.Tour[i]);
                    double latest = Math.Max(without, m.Cost + extra);
                    // What gets home sooner; if that is the same, what is less flying.
                    if (latest < soonest - 1 || (latest <= soonest && without + extra < flown))
                        (to, from, at, soonest, added, flown) = (m, i, place, latest, extra, without + extra);
                }
            }
            if (to == null)
                return;
            var moved = last.Tour[from];
            last.Tour.RemoveAt(from);
            to.Tour.Insert(at, moved);
            to.Cost += added;
            Plan(last);
            Plan(to);
        }
    }

    // ------------------------------------------------------------------ one scout's tour

    /// <summary>Where its tour begins: where it is, or the asteroid it is busy with.</summary>
    private Vector3D From(Member m) => Find(m.Claim)?.Center ?? m.Position;

    private Vector3D At(Member m, int i) => i < 0 ? From(m) : i >= m.Tour.Count ? m.Home : m.Tour[i].Center;

    /// <summary>What leaving out stop <paramref name="i"/> would save.</summary>
    private double Detour(Member m, int i)
    {
        Vector3D a = At(m, i - 1), b = At(m, i), c = At(m, i + 1);
        return Vector3D.Distance(a, b) + Vector3D.Distance(b, c) - Vector3D.Distance(a, c) + StopCost;
    }

    private (int At, double Extra) CheapestPlace(Member m, AsteroidInfo rock)
    {
        int at = 0;
        double least = double.MaxValue;
        Vector3D before = From(m);
        for (int i = 0; i <= m.Tour.Count; i++)
        {
            Vector3D after = At(m, i);
            double extra = Vector3D.Distance(before, rock.Center) + Vector3D.Distance(rock.Center, after) - Vector3D.Distance(before, after);
            if (extra < least)
                (at, least) = (i, extra);
            before = after;
        }
        return (at, least + StopCost);
    }

    /// <summary>Puts the tour in a short order (nearest first, then untangled) and works out what it costs.</summary>
    private void Plan(Member m)
    {
        var tour = m.Tour;
        Vector3D here = From(m);
        for (int i = 0; i < tour.Count; i++)
        {
            int near = i;
            for (int j = i + 1; j < tour.Count; j++)
                if (Vector3D.Distance(here, tour[j].Center) < Vector3D.Distance(here, tour[near].Center))
                    near = j;
            (tour[i], tour[near]) = (tour[near], tour[i]);
            here = tour[i].Center;
        }
        // 2-opt: turn a stretch round wherever that makes the way shorter.
        for (int round = 0; round < 20; round++)
        {
            bool better = false;
            for (int i = 0; i < tour.Count - 1; i++)
                for (int j = i + 1; j < tour.Count; j++)
                {
                    Vector3D a = At(m, i - 1), b = At(m, i), c = At(m, j), d = At(m, j + 1);
                    if (Vector3D.Distance(a, c) + Vector3D.Distance(b, d) < Vector3D.Distance(a, b) + Vector3D.Distance(c, d) - 1)
                    {
                        tour.Reverse(i, j - i + 1);
                        better = true;
                    }
                }
            if (!better)
                break;
        }
        double cost = Vector3D.Distance(m.Position, From(m)) + StopCost * tour.Count;
        for (int i = 0; i <= tour.Count; i++)
            cost += Vector3D.Distance(At(m, i - 1), At(m, i));
        m.Cost = cost;
    }

    private static int Best(int count, Func<int, double> score)
    {
        int best = 0;
        double top = double.MinValue;
        for (int i = 0; i < count; i++)
        {
            double s = score(i);
            if (s > top)
                (best, top) = (i, s);
        }
        return best;
    }

    private static Vector3D Unit(Vector3D v) => v.Length() > 0.01 ? v / v.Length() : new Vector3D(0, 1, 0);
}
