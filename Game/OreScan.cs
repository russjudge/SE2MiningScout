using System.Collections.Concurrent;
using System.Collections.Immutable;
using Keen.Game2.Simulation.WorldObjects.Tools.Voxels;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Collections;
using Keen.VRage.Library.Definitions;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Threading;
using Keen.VRage.Library.Utils;
using Keen.VRage.Voxels.Components;
using Keen.VRage.Voxels.Definitions;
using Keen.VRage.Voxels.Storage;
using SE2Core;
using KTask = Keen.VRage.Library.Threading.Task;

namespace SE2MiningScout.Game;

/// <summary>What a scan found at an asteroid, or why it failed.</summary>
/// <param name="World">The world it was made in.</param>
/// <param name="Flight">The scout that asked for it; it may have finished since.</param>
/// <param name="Deposits">Every deposit as the game reports it, before the ones close together are merged
/// into <paramref name="Finds"/>: one per ore and 32 m block of the asteroid.</param>
internal sealed record ScanResult(Session World, int Flight, string Key, List<OreFind>? Finds, string? Error, List<Deposit>? Deposits = null);

/// <summary>Where exactly the ore of some deposits is: the middle of every voxel of it, or why that couldn't be read.</summary>
internal sealed record OreReading(Session World, int Flight, string Key, List<Vector3D>? Ore, string? Error);

/// <summary>Looks an asteroid over for ore with the game's own ore-deposit query. Started on the server tick;
/// the query runs in the background and the answer lands in <see cref="Results"/>.</summary>
internal static class OreScan
{
    private static ImmutableArray<VoxelMaterialDefinition>? _ores;

    private const int BlockSize = 32;       // voxels: the game reports one deposit per ore and block of this size
    private const int MaxOreVoxels = 150000;

    /// <summary>One queue for all scouts, so ore found by one that has ended since still gets its markers.</summary>
    public static readonly ConcurrentQueue<ScanResult> Results = new();

    /// <summary>Scans the miners asked for: they decide themselves what gets a marker.</summary>
    public static readonly ConcurrentQueue<ScanResult> MinerResults = new();

    public static readonly ConcurrentQueue<OreReading> OreReadings = new();

    /// <summary>Another world was loaded (perhaps with other definitions).</summary>
    public static void Forget()
    {
        _ores = null;
        Results.Clear();
        MinerResults.Clear();
        OreReadings.Clear();
    }

    /// <summary>Every ore an Ore Detector can find, by the name scans and markers use.</summary>
    public static List<string> OreNames()
    {
        var names = Singleton<DefinitionManager>.Instance.GetPostProcessor<VoxelMaterialGameDefinitionPostProcessor>();
        return OreMaterials().Select(m => NameOf(names, m)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string NameOf(VoxelMaterialGameDefinitionPostProcessor names, VoxelMaterialDefinition material)
    {
        try { return names.Get(material).YieldType.DisplayName.EvaluateText(); }
        catch { return material.Name.ToString(); }
    }

    /// <param name="forMiner">The answer goes to <see cref="MinerResults"/>.</param>
    /// <returns>False if the server hasn't loaded the asteroid (yet).</returns>
    public static bool TryStart(Session server, AsteroidInfo target, int flight, bool forMiner = false)
    {
        var body = Asteroids.Find(server, target);
        if (body == null)
            return false;
        var ores = OreMaterials();
        double r = target.Radius + 25;   // the sphere the rock fits in, as measured by the client
        Vector3D c = target.Center;
        var box = new BoundingBoxD(c - new Vector3D(r, r, r), c + new Vector3D(r, r, r));
        Log.Write($"Scanning {target.Key} (server {body.Value.Info.Key}) for {ores.Length} ore types in a {2 * r:0} m box.");
        ScanAsync(server, flight, body.Value.Storage, box, ores, target.Key, c, forMiner ? MinerResults : Results).SkipWait();
        return true;
    }

    private static async KTask ScanAsync(Session world, int flight, VoxelStorageComponentBase storage, BoundingBoxD box, ImmutableArray<VoxelMaterialDefinition> ores, string key, Vector3D center,
                                         ConcurrentQueue<ScanResult> results)
    {
        try
        {
            await KTask.SetLifetime(storage);
            using var deposits = new PooledList<VoxelMaterialDeposit>();
            await storage.GetMaterialDeposits(box, ores, deposits).WaitAndHandleCancellations();
            var names = Singleton<DefinitionManager>.Instance.GetPostProcessor<VoxelMaterialGameDefinitionPostProcessor>();
            var raw = new List<OreFind>();
            foreach (var d in deposits)
            {
                if (d.Material == null)
                    continue;
                raw.Add(new OreFind(NameOf(names, d.Material), d.Bounds.Center));
            }
            var merged = Merge(raw, MarkerRules.SameSpot);
            Log.Write($"Scan {key}: {deposits.Count} deposit(s) -> {merged.Count} find(s): " +
                      string.Join(", ", merged.GroupBy(f => f.Ore).Select(g => $"{g.Key} x{g.Count()}")) +
                      (merged.Count > 0 ? $" (first {Vector3D.Distance(merged[0].Position, center):0} m from centre)" : ""));
            results.Enqueue(new ScanResult(world, flight, key, merged, null, raw.Select(f => new Deposit(f.Ore, f.Position)).ToList()));
        }
        catch (Exception ex)
        {
            Log.Write($"Scan {key} failed: {ex}");
            results.Enqueue(new ScanResult(world, flight, key, null, ex.Message));
        }
    }

    // ------------------------------------------------------------------ where exactly the ore is

    /// <summary>
    /// Reads every voxel of the blocks these deposits are in and lists the ones that are ore of the deposits'
    /// kinds. The reading is done on a worker thread, as the game does its own (the storage takes its own lock);
    /// the answer lands in <see cref="OreReadings"/>.
    /// </summary>
    /// <returns>False if the server hasn't loaded the asteroid (yet).</returns>
    public static bool TryRead(Session server, AsteroidInfo target, IReadOnlyList<Deposit> deposits, int flight)
    {
        var body = Asteroids.Find(server, target);
        if (body?.Storage.Storage is not IStorage storage)
            return false;
        var names = Singleton<DefinitionManager>.Instance.GetPostProcessor<VoxelMaterialGameDefinitionPostProcessor>();
        var wanted = deposits.Select(d => d.Ore).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var materials = new bool[256];
        foreach (var m in OreMaterials())
            if (wanted.Contains(NameOf(names, m)))
                materials[m.Index] = true;

        // Everything that needs the scene is read here; the worker only touches the voxel storage.
        double voxel = body.Value.Storage.VoxelSize;
        WorldTransform corner = body.Value.Storage.ComputeCenteredTransform();
        Vector3I size = storage.Size;
        var blocks = new HashSet<Vector3I>();
        foreach (var d in deposits)
        {
            Vector3D p = WorldTransform.TransformInv(d.Position, corner) / voxel;
            blocks.Add(new Vector3I((int)Math.Floor(p.X / BlockSize), (int)Math.Floor(p.Y / BlockSize), (int)Math.Floor(p.Z / BlockSize)));
        }
        string key = target.Key;
        if (!Asteroids.TryHold(storage))
            return false;
        System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                var ore = new List<Vector3D>();
                foreach (var block in blocks)
                {
                    if (Asteroids.IsGone(storage))
                        throw new OperationCanceledException("the game unloaded the asteroid meanwhile");
                    ReadBlock(storage, block, size, materials, voxel, corner, ore);
                }
                Log.Write($"Ore reading {key}: {ore.Count} voxel(s) of {string.Join(", ", wanted)} in {blocks.Count} block(s).");
                OreReadings.Enqueue(new OreReading(server, flight, key, ore, null));
            }
            catch (Exception ex)
            {
                Log.Write($"Ore reading {key} failed: {ex}");
                OreReadings.Enqueue(new OreReading(server, flight, key, null, ex.Message));
            }
            finally
            {
                Asteroids.LetGo(storage);
            }
        });
        return true;
    }

    private static void ReadBlock(IStorage storage, Vector3I block, Vector3I size, bool[] materials, double voxel, WorldTransform corner, List<Vector3D> ore)
    {
        Vector3I min = block * BlockSize;
        Vector3I max = new(Math.Min(min.X + BlockSize, size.X) - 1, Math.Min(min.Y + BlockSize, size.Y) - 1, Math.Min(min.Z + BlockSize, size.Z) - 1);
        if (min.X < 0 || min.Y < 0 || min.Z < 0 || max.X < min.X || max.Y < min.Y || max.Z < min.Z)
            return;
        Vector3I count = max - min + 1;
        var data = new StorageData(count, StorageDataTypeFlags.ContentAndMaterial, true, "MiningScout");
        try
        {
            storage.ReadRange(ref data, StorageDataTypeFlags.Content, 0, min, max);
            if (!data.ContainsVoxelsAboveIsoLevel())
                return;
            VoxelRequestFlags flags = 0;
            storage.ReadRange(ref data, StorageDataTypeFlags.Material, 0, min, max, ref flags);
            Vector3I p = default;
            for (p.Z = 0; p.Z < count.Z; p.Z++)
                for (p.Y = 0; p.Y < count.Y; p.Y++)
                    for (p.X = 0; p.X < count.X; p.X++)
                    {
                        int i = data.ComputeLinear(in p);
                        if (data.Content(i) > 127 && materials[data.Material(i)] && ore.Count < MaxOreVoxels)
                            ore.Add(WorldTransform.Transform(new Vector3D(min.X + p.X, min.Y + p.Y, min.Z + p.Z) * voxel, corner));
                    }
        }
        finally
        {
            data.Dispose();
        }
    }

    /// <summary>One find per ore type per cluster: deposits of the same ore within <paramref name="radius"/> m merge.</summary>
    private static List<OreFind> Merge(List<OreFind> finds, double radius)
    {
        var result = new List<OreFind>();
        foreach (var group in finds.GroupBy(f => f.Ore))
        {
            var clusters = new List<(Vector3D Sum, int N)>();
            foreach (var f in group)
            {
                int i = clusters.FindIndex(c => Vector3D.Distance(c.Sum / c.N, f.Position) < radius);
                if (i < 0)
                    clusters.Add((f.Position, 1));
                else
                    clusters[i] = (clusters[i].Sum + f.Position, clusters[i].N + 1);
            }
            result.AddRange(clusters.Select(c => new OreFind(group.Key, c.Sum / c.N)));
        }
        return result;
    }

    private static ImmutableArray<VoxelMaterialDefinition> OreMaterials()
    {
        if (_ores is { } cached)
            return cached;
        var set = new HashSet<VoxelMaterialDefinition>();
        foreach (var def in Singleton<DefinitionManager>.Instance.GetDefinitionsOfTypeAndDescendants<OreDetectorComponentDefinition>())
            foreach (var m in def.DetectableOreMaterials)
                set.Add(m);
        var arr = set.ToImmutableArray();
        _ores = arr;
        Log.Write($"Ore types: {arr.Length}.");
        return arr;
    }
}
