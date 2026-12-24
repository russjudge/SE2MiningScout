using Keen.Game2.Simulation.Utils;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.Physicss;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Accessors;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Memory;
using Keen.VRage.Physics;
using Keen.VRage.Physics.Colliders;
using Keen.VRage.Physics.Data;
using Keen.VRage.Physics.Queries;
using Keen.VRage.Voxels.Components;
using Keen.VRage.Voxels.Storage;
using SE2Core;

namespace SE2MiningScout.Game;

/// <summary>
/// The scout ship's eyes: its own size, the ships and stations around it, and how far it can move in a
/// direction before touching something. Two looks, the nearer one wins:
///  - rock: box tests against the voxel data itself, which works at any distance (asteroids only get
///    physics colliders within about 100 m of a ship);
///  - everything: the ship's own box swept through the physics world, which sees other grids exactly.
/// Server scene thread only.
/// </summary>
internal sealed class ShipProbe : ISpaceProbe, IDisposable
{
    private const double OthersRange = 6000;   // ships and stations further than this don't matter yet
    private const double MaxPhysicsSweep = 2500;
    private const float WideMargin = 5;        // side room in the physics sweep when a margin is asked for

    private readonly Session _server;
    private readonly Entity _ship;
    private readonly CubeGridComponent _grid;
    private readonly Vector3 _middle;          // the point positions are given for, grid local (ShipControl.Middle)
    private readonly List<DEntity> _own = new();
    private readonly HashSet<Entity> _ownEntities = new();
    private readonly HashSet<string> _ignoredKinds = new();
    private List<Asteroids.Body> _rocks = new();
    private IPhysicsCollider? _box, _wideBox, _core;
    private BoundingBox _bounds;
    private int _physicsFailures, _sweepsToSkip, _hitsLogged;
    private bool _rocksFailed;
    private bool _hullOnly;                    // ClearOut is asking: the ship's whole box or nothing
    private int _otherGrids;

    /// <summary>Metres from the ship's middle to its furthest corner (all its connected grids).</summary>
    public double ShipRadius { get; private set; } = 10;
    /// <summary>The ship and every grid attached to it.</summary>
    public IReadOnlyCollection<Entity> Own => _ownEntities;
    /// <summary>Other ships and stations, and the asteroids the server has loaded (near any ship).</summary>
    public IReadOnlyList<Obstacle> Others { get; private set; } = Array.Empty<Obstacle>();
    public string Summary => $"radius {ShipRadius:0.0} m round its middle ({_bounds.Max.X - _bounds.Min.X:0.#} x {_bounds.Max.Y - _bounds.Min.Y:0.#} x {_bounds.Max.Z - _bounds.Min.Z:0.#} m, {_middle.Length():0.#} m from the grid's origin), {_own.Count} grid(s), {_otherGrids} other ship(s)/station(s) and {_rocks.Count} asteroid(s) near";

    public ShipProbe(Session server, Entity ship, CubeGridComponent grid, Vector3 middle)
    {
        _server = server;
        _ship = ship;
        _grid = grid;
        _middle = middle;
    }

    /// <summary>A docked ship and its station count as one ship, so the scout would be as big as the station.</summary>
    public bool AttachedToStation => _ownEntities.Any(e => e.Components.OfType<GridPhysicsComponent>().Any(p => p.GridMotionType == BodyArgs.Motion.Static));

    /// <summary>Once a second: the ship's size, what else is around.</summary>
    /// <param name="scouts">Scouts and miners that are out. They aren't listed in <see cref="Others"/>: the mission knows them.</param>
    /// <param name="shipOnly">The ship is docked: what it is attached to is not part of it (a miner's dock stays an
    /// obstacle like any other, for itself and for everyone else).</param>
    public void Refresh(IEnumerable<IDrone> scouts, bool shipOnly = false)
    {
        var flying = scouts.SelectMany(s => s.Grids).ToHashSet();
        WorldTransform wt = _ship.Data.GetWorldTransform();
        _own.Clear();
        _ownEntities.Clear();
        // The box round the ship's blocks, measured from its middle. (Not from the grid's origin, and not made
        // to include it: on a ship whose first block is long gone the origin is far outside the hull, and a box
        // reaching that far has half the dock inside it.)
        var bounds = BoundingBoxD.CreateInvalid();
        bool measured = false;
        foreach (var g in (shipOnly ? Enumerable.Empty<Entity>() : _grid.GetAllGridsInShip()).Append(_ship).Distinct().ToList())
        {
            _own.Add(g.DEntity);
            _ownEntities.Add(g);
            if (!g.Data.TryGet<BoundingBoxData>(out var bb))
                continue;
            WorldTransform gt = g.Data.GetWorldTransform();
            foreach (var corner in Corners(bb.BoundingBox))
                bounds = bounds.Include(WorldTransform.TransformInv(WorldTransform.Transform(corner, gt), wt) - (Vector3D)_middle);
            measured = true;
        }
        if (!measured)
            bounds = new BoundingBoxD(new Vector3D(-1, -1, -1), new Vector3D(1, 1, 1));
        ShipRadius = Corners(new BoundingBox((Vector3)bounds.Min, (Vector3)bounds.Max)).Max(c => c.Length());
        var box = new BoundingBox((Vector3)bounds.Min, (Vector3)bounds.Max);
        if (_box == null || (box.Min - _bounds.Min).Length() > 0.25f || (box.Max - _bounds.Max).Length() > 0.25f)
        {
            DisposeColliders();
            _bounds = box;
            // A little smaller than the ship, so resting against a dock doesn't count as already inside it.
            var physics = _server.Get<IPhysics>();
            Vector3 centre = (box.Min + box.Max) * 0.5f, half = (box.Max - box.Min) * 0.5f;
            _box = physics.AllocateCollider<BoxColliderArgs>(new BoxColliderArgs(centre, half * 0.92f));
            _core = physics.AllocateCollider<BoxColliderArgs>(new BoxColliderArgs(centre, half * 0.7f));
            _wideBox = physics.AllocateCollider<BoxColliderArgs>(new BoxColliderArgs(centre, half + new Vector3(WideMargin, WideMargin, WideMargin)));
        }

        var others = new List<Obstacle>();
        foreach (var e in _server.GetEntitiesOfType<CubeGridComponent>())
        {
            if (_ownEntities.Contains(e) || flying.Contains(e) || !e.Data.TryGet<BoundingBoxData>(out var bb))
                continue;
            Vector3 half = (bb.BoundingBox.Max - bb.BoundingBox.Min) * 0.5f;
            Vector3D center = WorldTransform.Transform((Vector3D)(bb.BoundingBox.Min + half), e.Data.GetWorldTransform());
            if (Vector3D.Distance(center, wt.Position) < OthersRange)
                others.Add(new Obstacle($"grid{others.Count}", center, half.Length()));
        }
        // Asteroids near the ship too, in case the client's list doesn't have one yet (same keys).
        _rocks = Asteroids.List(_server);
        _otherGrids = others.Count;
        others.AddRange(_rocks.Select(r => new Obstacle(r.Info.Key, r.Info.Center, r.Info.Radius)));
        Others = others;
    }

    /// <summary>
    /// Leaving a dock, the ship's box may start with a piece of the dock inside it - a connector set back into
    /// the hull has the dock's arm reaching in - and a sweep that starts like that says "no room at all" whichever
    /// way it goes. So step out along the way it leaves until the box is free, and count the room from there.
    /// Only for a short way: a box that is still in something after that isn't leaving it, it is going through it.
    /// </summary>
    public double ClearOut(Vector3D from, Vector3D dir, double length)
    {
        Vector3 local = (Vector3)WorldTransform.TransformDirectionInv(dir, _ship.Data.GetWorldTransform());
        Vector3 size = _bounds.Max - _bounds.Min;
        double through = Math.Abs(local.X) * size.X + Math.Abs(local.Y) * size.Y + Math.Abs(local.Z) * size.Z;
        double most = Math.Min(Math.Min(6, through * 0.4), length);
        _sweepsToSkip = 0;   // this look can't be left to the rock test alone
        for (double moved = 0; moved <= most; moved += 0.5)
        {
            double clear;
            string? what;
            _hullOnly = true;
            try { clear = Clear(from + dir * moved, dir, length - moved, 0, out what); }
            finally { _hullOnly = false; }
            if (clear > 0.05 || what == null)
            {
                if (moved > 0)
                    Log.Write($"Look-ahead: leaving the dock, the ship's box is clear of it after {moved:0.0} m; {clear:0.0} m of room from there.");
                return moved + clear;
            }
        }
        // Can't tell with the whole box. It came in this way, so go by what the ship's core has ahead of it.
        double core = Clear(from + dir * most, dir, length - most, 0, out string? ahead);
        Log.Write($"Look-ahead: leaving the dock, the ship's box is still in something after {most:0.0} m that way; its core has {core:0.0} m of room from there{(ahead != null ? $" (to {ahead})" : "")}.");
        return most + core;
    }

    public double Clear(Vector3D from, Vector3D dir, double length, double margin, out string? what)
    {
        what = null;
        double clear = length;
        foreach (var rock in _rocks)
        {
            try
            {
                double d = ClearOfRock(rock.Storage, from, dir, clear, margin);
                if (d < clear)
                {
                    clear = d;
                    what = "an asteroid";
                }
            }
            catch (Exception ex)
            {
                // A rock being unloaded mid-look can throw; the list is refreshed every second. Say it once.
                if (!_rocksFailed)
                    Log.Write($"Look-ahead: voxel test failed for {rock.Info.Key}: {ex}");
                _rocksFailed = true;
            }
        }

        if (clear < 0.01 || (_sweepsToSkip > 0 && _sweepsToSkip-- > 0))
            return clear;
        try
        {
            double d = ClearOfPhysics(from, dir, Math.Min(clear, MaxPhysicsSweep), margin, out string? hit);
            if (hit != null && d < clear)
            {
                clear = d;
                what = hit;
            }
        }
        catch (Exception ex)
        {
            // Could be something closing mid-look: leave it for a second or two and try again.
            _sweepsToSkip = 40;
            if (++_physicsFailures is 1 or 10 or 100)
                Log.Write($"Look-ahead: physics sweep failed ({_physicsFailures}x), other ships are only avoided by the route for a moment: {ex}");
        }
        return clear;
    }

    // ------------------------------------------------------------------ rock

    /// <summary>First contact of a ship-sized cube moving through one asteroid's voxels.</summary>
    private double ClearOfRock(VoxelStorageComponentBase body, Vector3D from, Vector3D dir, double length, double margin)
    {
        IStorage? storage = body.Storage;
        if (storage == null || Asteroids.IsGone(storage))   // unloaded since the last look round
            return length;
        double voxel = body.VoxelSize;
        WorldTransform corner = body.ComputeCenteredTransform();
        Vector3D p = WorldTransform.TransformInv(from, corner) / voxel;
        Vector3D v = WorldTransform.TransformDirectionInv(dir, corner) / voxel;   // voxels per metre travelled
        double half = (ShipRadius + margin) / voxel;
        Vector3I size = storage.Size;

        // Which part of the way is near this asteroid's box at all?
        double t0 = 0, t1 = length;
        if (!Slab(p.X, v.X, half, size.X, ref t0, ref t1) || !Slab(p.Y, v.Y, half, size.Y, ref t0, ref t1) || !Slab(p.Z, v.Z, half, size.Z, ref t0, ref t1))
            return length;

        // Already that close to rock (landed, or in a canyon)? Then look with a box that just fits: it may not
        // get any closer, and the last metres are left to the physics sweep, which has the ship's real shape
        // and colliders to test against.
        while (t0 <= 0 && half * voxel > 1.5 && Touches(storage, p, v, half, 0, 0))
            half *= 0.85;

        return FirstTouch(storage, p, v, half, t0, t1, Math.Max(1, half * voxel * 0.25)) ?? length;
    }

    /// <summary>Halves the stretch until the first piece (no longer than <paramref name="grain"/> m) that touches.</summary>
    private static double? FirstTouch(IStorage storage, Vector3D p, Vector3D v, double half, double t0, double t1, double grain)
    {
        if (!Touches(storage, p, v, half, t0, t1))
            return null;
        if (t1 - t0 <= grain)
            return t0;
        double mid = (t0 + t1) / 2;
        return FirstTouch(storage, p, v, half, t0, mid, grain) ?? FirstTouch(storage, p, v, half, mid, t1, grain);
    }

    private static bool Touches(IStorage storage, Vector3D p, Vector3D v, double half, double t0, double t1)
    {
        Vector3D a = p + v * t0, b = p + v * t1;
        return Asteroids.HasRock(storage,
            new Vector3I((int)Math.Floor(Math.Min(a.X, b.X) - half), (int)Math.Floor(Math.Min(a.Y, b.Y) - half), (int)Math.Floor(Math.Min(a.Z, b.Z) - half)),
            new Vector3I((int)Math.Ceiling(Math.Max(a.X, b.X) + half), (int)Math.Ceiling(Math.Max(a.Y, b.Y) + half), (int)Math.Ceiling(Math.Max(a.Z, b.Z) + half)));
    }

    private static bool Slab(double p, double v, double half, double size, ref double t0, ref double t1)
    {
        double lo = -half - p, hi = size + half - p;
        if (Math.Abs(v) < 1e-9)
            return lo <= 0 && hi >= 0;
        double a = lo / v, b = hi / v;
        t0 = Math.Max(t0, Math.Min(a, b));
        t1 = Math.Min(t1, Math.Max(a, b));
        return t0 <= t1;
    }

    // ------------------------------------------------------------------ physics

    private double ClearOfPhysics(Vector3D from, Vector3D dir, double length, double margin, out string? what)
    {
        if (margin > 0 && _wideBox != null)
        {
            double d = Sweep(_wideBox, from, dir, length, out what);
            if (d > 0.05 || what == null)
                return d;
            // Something is already within the margin: only the hull itself counts then.
        }
        double clear = Sweep(_box, from, dir, length, out what);
        // Resting against something counts as a hit whichever way it moves, also straight away from it. Then ask
        // again for the ship's core: that still sees what is really ahead.
        return clear < 0.05 && what != null && !_hullOnly ? Sweep(_core, from, dir, length, out what) : clear;
    }

    private double Sweep(IPhysicsCollider? box, Vector3D from, Vector3D dir, double length, out string? what)
    {
        what = null;
        if (box == null || length < 0.01)
            return length;
        var physics = _server.Get<IPhysics>();
        using Buffer<DEntity> ignored = default;
        foreach (var e in _own)
            ignored.Add(e);
        var transform = new WorldTransform(from, _ship.Data.GetWorldTransform().Orientation);
        // The closest hit may be something that doesn't matter (the pilot, loose items): look past it.
        for (int look = 0; look < 6; look++)
        {
            using Buffer<SweepQueryHit, Inline4<SweepQueryHit>> hits = default;
            var args = new ColliderCastArgs
            {
                Transform = transform,
                Direction = (Vector3)(dir * length),
                Collider = box,
                IgnoredEntities = ignored,
            };
            physics.CastCollider(hits, in args, CollisionPreset.Closest);
            if (hits.Count == 0)
                return length;
            SweepQueryHit hit = hits.Data[0];
            what = Describe(hit.Body);
            if (what != null)
            {
                double travel = Math.Clamp(hit.Fraction, 0, 1) * length;   // 0..1 of Direction, as the game's camera reads it
                if (_hitsLogged < 3 && !_hullOnly)   // ClearOut says what it found itself
                {
                    _hitsLogged++;
                    Log.Write($"Look-ahead: sweep hit {what} after {travel:0.0} of {length:0.0} m (fraction {hit.Fraction:0.000}, contact {Vector3D.Distance(hit.Position, from):0.0} m from the ship's centre).");
                }
                return travel;
            }
            ignored.Add(hit.Body);
        }
        return length;
    }

    /// <summary>What was hit, or null if it isn't worth stopping for.</summary>
    private string? Describe(DEntity body)
    {
        var entity = Entity.TryGetFromDataEntity(new DEntityContext(_server.Scene, body));
        if (entity == null || _ownEntities.Contains(entity))
            return null;
        if (entity.TryGet<CubeGridComponent>() != null)
            return "a ship or station";
        foreach (var c in entity.Components)
            if (c is VoxelStorageComponentBase or VoxelPhysicsComponent)
                return "an asteroid";
        string kind = string.Join("+", entity.Components.Take(4).Select(c => c.GetType().Name));
        if (_ignoredKinds.Count < 20 && _ignoredKinds.Add(kind))
            Log.Write($"Look-ahead: ignoring a body that isn't a ship or rock: {kind}");
        return null;
    }

    private static IEnumerable<Vector3D> Corners(BoundingBox b)
    {
        for (int i = 0; i < 8; i++)
            yield return new Vector3D((i & 1) == 0 ? b.Min.X : b.Max.X, (i & 2) == 0 ? b.Min.Y : b.Max.Y, (i & 4) == 0 ? b.Min.Z : b.Max.Z);
    }

    /// <summary>Only while its world is still loaded: the colliders belong to that world's physics.</summary>
    public void Dispose() => DisposeColliders();

    private void DisposeColliders()
    {
        var old = new[] { _box, _wideBox, _core };
        _box = _wideBox = _core = null;   // first, so a failure can't leave a dead collider in use
        foreach (var c in old)
            c?.Dispose();
    }
}
