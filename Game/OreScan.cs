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
using SE2Core;
using KTask = Keen.VRage.Library.Threading.Task;

namespace SE2MiningScout.Game;

/// <summary>What a scan found at an asteroid, or why it failed.</summary>
/// <param name="World">The world it was made in.</param>
/// <param name="Flight">The scout that asked for it; it may have finished since.</param>
internal sealed record ScanResult(Session World, int Flight, string Key, List<OreFind>? Finds, string? Error);

/// <summary>Looks an asteroid over for ore with the game's own ore-deposit query. Started on the server tick;
/// the query runs in the background and the answer lands in <see cref="Results"/>.</summary>
internal static class OreScan
{
    private static ImmutableArray<VoxelMaterialDefinition>? _ores;

    /// <summary>One queue for all scouts, so ore found by one that has ended since still gets its markers.</summary>
    public static readonly ConcurrentQueue<ScanResult> Results = new();

    /// <summary>Another world was loaded (perhaps with other definitions).</summary>
    public static void Forget()
    {
        _ores = null;
        Results.Clear();
    }

    /// <returns>False if the server hasn't loaded the asteroid (yet).</returns>
    public static bool TryStart(Session server, AsteroidInfo target, int flight)
    {
        var body = Asteroids.Find(server, target);
        if (body == null)
            return false;
        var ores = OreMaterials();
        double r = target.Radius + 25;   // the sphere the rock fits in, as measured by the client
        Vector3D c = target.Center;
        var box = new BoundingBoxD(c - new Vector3D(r, r, r), c + new Vector3D(r, r, r));
        Log.Write($"Scanning {target.Key} (server {body.Value.Info.Key}) for {ores.Length} ore types in a {2 * r:0} m box.");
        ScanAsync(server, flight, body.Value.Storage, box, ores, target.Key, c).SkipWait();
        return true;
    }

    private static async KTask ScanAsync(Session world, int flight, VoxelStorageComponentBase storage, BoundingBoxD box, ImmutableArray<VoxelMaterialDefinition> ores, string key, Vector3D center)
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
                string ore;
                try { ore = names.Get(d.Material).YieldType.DisplayName.EvaluateText(); }
                catch { ore = d.Material.Name.ToString(); }
                raw.Add(new OreFind(ore, d.Bounds.Center));
            }
            var merged = Merge(raw, MarkerRules.SameSpot);
            Log.Write($"Scan {key}: {deposits.Count} deposit(s) -> {merged.Count} find(s): " +
                      string.Join(", ", merged.GroupBy(f => f.Ore).Select(g => $"{g.Key} x{g.Count()}")) +
                      (merged.Count > 0 ? $" (first {Vector3D.Distance(merged[0].Position, center):0} m from centre)" : ""));
            Results.Enqueue(new ScanResult(world, flight, key, merged, null));
        }
        catch (Exception ex)
        {
            Log.Write($"Scan {key} failed: {ex}");
            Results.Enqueue(new ScanResult(world, flight, key, null, ex.Message));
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
