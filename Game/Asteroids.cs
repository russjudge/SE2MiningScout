using System.Collections.Concurrent;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.GameSystems.ProceduralGeneration;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Voxels.Components;
using Keen.VRage.Voxels.Storage;
using SE2Core;

namespace SE2MiningScout.Game;

/// <summary>
/// Finds asteroid voxel bodies in a session. The client streams asteroids out to ~11 km, the server only
/// ~0.5 km around things, so the client lists them (for the route) and the server looks one up by key
/// when the ship has arrived (for the ore scan). Must run on that session's scene thread.
/// </summary>
internal static class Asteroids
{
    internal readonly record struct Body(AsteroidInfo Info, VoxelStorageComponentBase Storage);

    // Client and server scene threads both call List(): log once per side per world, under a lock.
    private static readonly object LogGate = new();
    private static Session? _loggedClient, _loggedServer;

    /// <summary>Real centre and radius of each rock in its own storage space (metres from the storage's
    /// corner), by asteroid key. Measured once; the voxel data is the same on both sides.</summary>
    private static readonly ConcurrentDictionary<string, (Vector3D Center, double Radius)> Measured = new();

    private static readonly ConcurrentDictionary<string, bool> BeingMeasured = new();
    private static readonly ConcurrentDictionary<string, int> FailedMeasures = new();
    private static int _world;

    /// <summary>New world: forget the measurements (keys can repeat between worlds).</summary>
    public static void Forget()
    {
        Interlocked.Increment(ref _world);
        Measured.Clear();
        BeingMeasured.Clear();
        FailedMeasures.Clear();
    }

    /// <param name="measure">Start measuring rocks that only have a generous guess for a size so far. It runs on
    /// a worker thread (voxel storage takes its own read lock), so it can't make the game stutter.</param>
    public static List<Body> List(Session session, bool measure = false)
    {
        var result = new List<Body>();
        if (!session.Scene.IsCurrentThreadDCS())
            return result;

        // GetEntitiesOfType matches the exact registered component type, so try the asteroid marker first
        // and fall back to the voxel physics body.
        IEnumerable<Entity> entities = session.GetEntitiesOfType<ProceduralVoxelEntityComponent>();
        string via = nameof(ProceduralVoxelEntityComponent);
        var list = entities.ToList();
        if (list.Count == 0)
        {
            list = session.GetEntitiesOfType<VoxelPhysicsComponent>().ToList();
            via = nameof(VoxelPhysicsComponent);
        }

        int planets = 0, failed = 0;
        foreach (var e in list)
        {
            try
            {
                VoxelStorageComponentBase? storage = null;
                ProceduralEntityComponentBase? procedural = null;
                bool planet = false;
                foreach (var c in e.Components)
                {
                    switch (c)
                    {
                        case VoxelPlanetComponent: planet = true; break;
                        case VoxelStorageComponentBase s: storage ??= s; break;
                        case ProceduralEntityComponentBase p: procedural ??= p; break;
                    }
                }
                if (planet)
                {
                    planets++;
                    continue;
                }
                if (storage?.Storage == null)
                    continue;
                // Despite its name this is the transform of the storage's CORNER (voxel 0,0,0), not its centre.
                WorldTransform corner = storage.ComputeCenteredTransform();
                Vector3I size = storage.Storage.Size;
                Vector3D middle = new Vector3D(size.X, size.Y, size.Z) * (storage.VoxelSize * 0.5);
                string key = KeyFor(procedural, WorldTransform.Transform(middle, corner));
                bool known = Measured.TryGetValue(key, out var rock);
                if (!known)
                {
                    rock = (middle, middle.Length()); // the whole storage box, corners included
                    if (measure && BeingMeasured.TryAdd(key, true))
                        MeasureInBackground(key, storage.Storage, storage.VoxelSize, rock);
                }
                result.Add(new Body(new AsteroidInfo(key, WorldTransform.Transform(rock.Center, corner), rock.Radius, known), storage));
            }
            catch
            {
                failed++; // bodies streaming out can throw while being torn down
            }
        }

        bool isServer = ReferenceEquals(session, Sessions.Server);
        bool first;
        lock (LogGate)
        {
            ref Session? seen = ref isServer ? ref _loggedServer : ref _loggedClient;
            first = !ReferenceEquals(seen, session);
            seen = session;
        }
        if (first)
        {
            string kind = isServer ? "server" : "client";
            Log.Write($"Asteroids ({kind}, via {via}): {result.Count} found, {planets} planet(s) skipped, {failed} unreadable.");
            foreach (var b in result.Take(3))
                Log.Write($"  {b.Info.Key}: centre {Fmt(b.Info.Center)}, radius ~{b.Info.Radius:0} m, voxel {b.Storage.VoxelSize} m, size {b.Storage.Storage.Size.X}x{b.Storage.Storage.Size.Y}x{b.Storage.Storage.Size.Z}");
        }
        return result;
    }

    // ------------------------------------------------------------------ measuring

    private static readonly SemaphoreSlim OneAtATime = new(1);

    /// <summary>
    /// Keeps an asteroid's voxels loaded until <see cref="LetGo"/>, for reading them off the scene thread. Reading them
    /// once unloaded is an assertion in the game, which it reports as a crash when it quits. Call it on the scene thread, and
    /// stop reading as soon as <see cref="IStorage.MarkedForClose"/> says the game wants to unload it.
    /// </summary>
    /// <returns>False if it is being unloaded already.</returns>
    public static bool TryHold(IStorage storage)
    {
        if (IsGone(storage))
            return false;
        storage.AddReference();
        return true;
    }

    public static void LetGo(IStorage storage)
    {
        try { storage.RemoveReference(); }   // unloads it here if the game wanted that meanwhile
        catch (Exception ex) { Log.Write($"Couldn't let go of an asteroid's voxels: {ex.Message}"); }
    }

    public static bool IsGone(IStorage storage) => storage.MarkedForClose || storage.Closed;

    private static void MeasureInBackground(string key, IStorage storage, double voxelSize, (Vector3D, double) guess)
    {
        int world = Volatile.Read(ref _world);
        if (!TryHold(storage))
        {
            BeingMeasured.TryRemove(key, out _);
            return;
        }
        System.Threading.Tasks.Task.Run(async () =>
        {
            await OneAtATime.WaitAsync();
            try
            {
                if (world != Volatile.Read(ref _world))
                    return;
                (Vector3D, double)? size = null;
                try
                {
                    size = Measure(storage, voxelSize);
                }
                catch (OperationCanceledException)
                {
                    if (world == Volatile.Read(ref _world))
                        BeingMeasured.TryRemove(key, out _);   // measured when it is next loaded
                    return;
                }
                catch (Exception ex)
                {
                    Log.Write($"Couldn't measure asteroid {key}: {ex.Message}");
                }
                if (world != Volatile.Read(ref _world))
                    return;
                // Nothing found usually means it was being unloaded just then: try a few times before settling
                // for its whole storage box.
                if (size == null && FailedMeasures.AddOrUpdate(key, 1, (_, n) => n + 1) < 4)
                    BeingMeasured.TryRemove(key, out _);
                else
                    Measured[key] = size ?? guess;
            }
            finally
            {
                LetGo(storage);
                OneAtATime.Release();
            }
        });
    }
    /// <summary>
    /// The sphere the rock really fits in, in metres from the storage's corner; null if the storage is empty.
    /// Finds the furthest voxel in each direction by splitting only the most promising box each time, so it
    /// takes about a thousand box tests rather than reading 100 million voxels.
    /// </summary>
    private static (Vector3D Center, double Radius)? Measure(IStorage storage, double voxelSize)
    {
        Vector3I size = storage.Size;
        int top = 1;
        while (top < Math.Max(size.X, Math.Max(size.Y, size.Z)))
            top *= 2;
        int grain = Math.Max(1, top / 64);

        double? x1 = Furthest(storage, top, grain, (min, s) => min.X + s), x0 = Furthest(storage, top, grain, (min, _) => -min.X);
        if (x1 == null || x0 == null)
            return null;
        double y1 = Furthest(storage, top, grain, (min, s) => min.Y + s)!.Value, y0 = Furthest(storage, top, grain, (min, _) => -min.Y)!.Value;
        double z1 = Furthest(storage, top, grain, (min, s) => min.Z + s)!.Value, z0 = Furthest(storage, top, grain, (min, _) => -min.Z)!.Value;
        var c = new Vector3D((x1.Value - x0.Value) / 2, (y1 - y0) / 2, (z1 - z0) / 2);
        double radius = Furthest(storage, top, grain, (min, s) =>
        {
            double dx = Math.Max(Math.Abs(min.X - c.X), Math.Abs(min.X + s - c.X));
            double dy = Math.Max(Math.Abs(min.Y - c.Y), Math.Abs(min.Y + s - c.Y));
            double dz = Math.Max(Math.Abs(min.Z - c.Z), Math.Abs(min.Z + s - c.Z));
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        })!.Value;
        return (c * voxelSize, radius * voxelSize);
    }

    /// <summary>The largest <paramref name="reach"/> of any box of size <paramref name="grain"/> that holds
    /// rock. <paramref name="reach"/> must be the upper bound for everything inside the box.</summary>
    private static double? Furthest(IStorage storage, int top, int grain, Func<Vector3I, int, double> reach)
    {
        // Furthest first; between equals the smallest, or it would open every box along a flat side.
        var open = new PriorityQueue<(Vector3I Min, int Size), (double, int)>();
        StopIfGone(storage);
        if (HasRock(storage, Vector3I.Zero, new Vector3I(top - 1, top - 1, top - 1)))
            open.Enqueue((Vector3I.Zero, top), (-reach(Vector3I.Zero, top), top));
        int steps = 0;
        while (open.TryDequeue(out var box, out var order))
        {
            // The first box off the queue bounds everything left, so stopping early is still safe, just looser.
            if (box.Size <= grain || ++steps > 1500)
                return -order.Item1;
            StopIfGone(storage);
            int half = box.Size / 2;
            for (int i = 0; i < 8; i++)
            {
                var min = new Vector3I(box.Min.X + (i & 1) * half, box.Min.Y + ((i >> 1) & 1) * half, box.Min.Z + ((i >> 2) & 1) * half);
                if (HasRock(storage, min, new Vector3I(min.X + half - 1, min.Y + half - 1, min.Z + half - 1)))
                    open.Enqueue((min, half), (-reach(min, half), half));
            }
        }
        return null;
    }

    private static void StopIfGone(IStorage storage)
    {
        if (IsGone(storage))
            throw new OperationCanceledException("the game is unloading it");
    }

    /// <summary>
    /// True if there may be rock in the box (voxel coordinates, both ends included). It can say yes just
    /// outside the surface, never no inside it. The storage's line sweep isn't used: it ignores the surface
    /// bumps of some shapes and the width of what is being swept.
    /// </summary>
    public static bool HasRock(IStorage storage, Vector3I min, Vector3I max)
    {
        Vector3I size = storage.Size;
        min = new Vector3I(Math.Max(min.X, 0), Math.Max(min.Y, 0), Math.Max(min.Z, 0));
        max = new Vector3I(Math.Min(max.X, size.X - 1), Math.Min(max.Y, size.Y - 1), Math.Min(max.Z, size.Z - 1));
        if (min.X > max.X || min.Y > max.Y || min.Z > max.Z)
            return false;
        var box = new BoundingBoxI(min, max);
        return storage.Intersect(in box, 0, false) is ContainmentType.Intersects or ContainmentType.Contains;
    }

    /// <summary>The procedural id (same on client and server), or a position key if there is none.</summary>
    private static string KeyFor(ProceduralEntityComponentBase? procedural, Vector3D center)
    {
        if (procedural?.ID is SpaceEntityId id)
            return $"{id.SectorID.X},{id.SectorID.Y},{id.SectorID.Z}#{id.EntityID}";
        return $"@{Math.Round(center.X / 10)},{Math.Round(center.Y / 10)},{Math.Round(center.Z / 10)}";
    }

    /// <summary>Server side: the loaded body for <paramref name="a"/> (by key, else nearest centre), or null.</summary>
    public static Body? Find(Session session, AsteroidInfo a)
    {
        Body? best = null;
        double bestDist = Math.Max(60, a.Radius * 0.5);
        foreach (var b in List(session))
        {
            if (b.Info.Key == a.Key)
                return b;
            double d = Vector3D.Distance(b.Info.Center, a.Center);
            if (d < bestDist)
            {
                bestDist = d;
                best = b;
            }
        }
        return best;
    }

    internal static string Fmt(Vector3D v) => $"({v.X:0}, {v.Y:0}, {v.Z:0})";
}
