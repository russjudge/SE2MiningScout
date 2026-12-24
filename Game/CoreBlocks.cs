using System.Reflection;
using Keen.Game2.Simulation.StreamedUI.Categories;
using Keen.VRage.Core.EngineComponents;
using Keen.VRage.DCS.Definitions;
using Keen.VRage.Library.Definitions;
using Keen.VRage.Library.Filesystem;
using Keen.VRage.Library.Filesystem.StorageManagers;
using Keen.VRage.Library.Utils;
using SE2Core;

namespace SE2MiningScout.Game;

/// <summary>
/// The Scout Core and the Mining Core: real 25 cm blocks, added while the game runs. No game file is touched.
/// Each block's definitions, models and icon sit in Content\<block> beside this DLL; when the game asks for
/// the list of world definitions, ours are merged into it with the same call the game uses to merge mods.
/// A bad entry in that list would stop every world from loading, so if any stock definition the blocks
/// build on is gone they are left out and the log says why.
/// Saves refer to the blocks by these GUIDs: never change them.
/// </summary>
internal static class CoreBlocks
{
    private const string WorldSet = "World";

    /// <summary>One of our blocks: where its files are and which GUIDs are its own.</summary>
    /// <param name="Stem">The part of its GUIDs before the last three digits.</param>
    /// <param name="Mount">The name its folder gets in the game's file system.</param>
    private sealed record Block(string Name, string FolderName, string Prefix, string Stem, string Mount)
    {
        public Guid Ours(int id) => new($"{Stem}{id:x3}");
        public string Folder => Path.Combine(Path.GetDirectoryName(typeof(CoreBlocks).Assembly.Location) ?? AppContext.BaseDirectory, "Content", FolderName);
        public string File(string suffix) => Prefix + suffix;
    }

    private static readonly Block Scout = new("Scout Core", "ScoutCore", "ScoutCore25", "5c0d7a10-3e52-4b6f-9a41-6d1f0c25e", "se2miningscout");
    private static readonly Block Miner = new("Mining Core", "MiningCore", "MiningCore25", "5c0d7a10-3e52-4b6f-9a41-6d1f0c26e", "se2miningscout-miner");
    private static readonly Block Status = new("Mining Scout Status Core", "StatusCore", "StatusCore25", "5c0d7a10-3e52-4b6f-9a41-6d1f0c27e", "se2miningscout-status");
    private static readonly Block[] Blocks = { Scout, Miner, Status };

    /// <summary>The functional block definition: what a placed Scout Core's Definition.Guid is.</summary>
    public static readonly Guid ScoutCoreId = Scout.Ours(0x006);
    /// <summary>The same for a placed Mining Core.</summary>
    public static readonly Guid MiningCoreId = Miner.Ours(0x006);
    /// <summary>The same for a placed Mining Scout Status Core.</summary>
    public static readonly Guid StatusCoreId = Status.Ours(0x006);

    private const int ServerComposition = 0x004, ClientComposition = 0x005;

    /// <summary>One of a block's definitions: its file (after the block's prefix), and the stock template it
    /// extends (or, with none, a stock definition of the same type to take the type from).</summary>
    private readonly record struct Entry(int Id, string Suffix, string? Parent);

    private static readonly Entry[] Definitions =
    {
        new(0x001, ".def", "3d1ed69d-e474-49c2-8d3c-7810710cd9f0"),
        new(0x002, "_Server.def", "69d6b4d6-589d-405d-b25a-fb45a99b3ac9"),
        new(0x003, "_Client.def", "b43855d8-9780-4343-9a5c-7d03c6973629"),
        new(ServerComposition, "_ServerComposition.def", "5c2e1b3e-f111-4918-8fcf-09c9ac0b42d3"),
        new(ClientComposition, "_ClientComposition.def", "dd94c0be-8cf1-4518-9c45-36c71f659a69"),
        new(0x006, "_FunctionalBlockDefinition.def", "ea3505ef-f162-4e25-8af3-eba6e68a186a"),
        new(0x007, "_BlockModelDefinition.def", "f104e970-bdcc-4a09-892d-8cc96e039998"),
        new(0x008, "_CubeBlockRecipeDefinition.def", "eef8dd23-6600-4fc8-bebb-3c50d3d34e37"),
        new(0x009, "_BlockKindDefinition.def", null),
        new(0x00a, "_BlockGroupDefinition.def", null),
    };

    /// <summary>Files that aren't definitions; {0} is the block's prefix.</summary>
    private static readonly (int Id, string File)[] Resources =
    {
        (0x010, "Models/{0}.vrm"),
        (0x011, "Models/{0}_Fractured.vrm"),
        (0x012, "Models/{0}_Deformed.vrm"),
        (0x013, "{0}_Icon.png"),
    };

    /// <summary>Stock world definitions our files point at.</summary>
    private static readonly string[] Needs =
    {
        "3dca2cf9-e9b5-4df4-99ed-f7d12f2fce7b", // density: hollow
        "30e09afc-4437-49fe-aff5-54553d05d3c4", // recipe efficiency
        "824e331b-a798-479e-9276-5d35dc02df35", // item: construction component
        "ea688c5e-3d20-4a08-a688-0d726a3554e4", // the Control Panel's sparks and sounds
        "2b1fbba1-2cf7-46b4-b1fa-4270eee6be44", // build menu: Automation > Controllers
        "b15d441f-88d0-4722-a377-7adfd75579e7", // dummy type: terminal
        "e9f28118-a0cf-4c6c-b6ad-2e0719e6cf5a", // dummy type: particles
        "4050183d-1340-4643-b8b9-124981f2121d", // construction stage materials
        "03a61f23-40d5-48bf-9fed-f9df6540fdf3",
    };

    /// <summary>Two worker threads may load definitions at once; the files must be registered once.</summary>
    private static readonly object Gate = new();

    private static FieldInfo? _mountedLists;
    private static MethodBase? _fileHandle;
    private static PropertyInfo? _nativeFiles;

    /// <summary>Every file of a block, with the GUID it is known by.</summary>
    private static IEnumerable<(int Id, string File)> Files(Block b) =>
        Definitions.Select(d => (d.Id, b.File(d.Suffix))).Concat(Resources.Select(r => (r.Id, string.Format(r.File, b.Prefix))));

    public static void Declare(Feature f)
    {
        f.Postfix(typeof(ProjectBasedDefinitionSetManagerComponent), "GetDefinitionLocator", typeof(CoreBlocks), nameof(LocatorPostfix));
        f.Postfix("Keen.Game2.Simulation.GameSystems.Progression.ProgressionSessionComponent", "IsBlockUnlocked", typeof(CoreBlocks), nameof(UnlockedPostfix));
        _mountedLists = f.NeedField(typeof(ProjectBasedDefinitionSetManagerComponent), "_mountedLists");
        _fileHandle = f.NeedMethod(typeof(FileHandle), "CreateNormalizedFileHandle", new[] { typeof(RootPath), typeof(string) });
        _nativeFiles = f.NeedProperty("Keen.VRage.Library.Filesystem.NativeFileSystem", "Instance");
        foreach (var b in Blocks)
            foreach (var (_, name) in Files(b))
                f.Need($"file Content\\{b.FolderName}\\{name}", () => File.Exists(Path.Combine(b.Folder, name)));
    }

    /// <summary>The game is about to load a definition set (a worker thread, at the main menu and again
    /// when a world changes the loaded mods).</summary>
    private static void LocatorPostfix(string setName, ProjectBasedDefinitionSetManagerComponent __instance, ref IDefinitionObjectBuilderLocator __result)
    {
        if (setName != WorldSet)
            return;
        var stock = __result;
        __result = Hooks.Block.Run(() => { lock (Gate) return WithOurBlocks(__instance) ?? stock; }, stock);
    }

    /// <summary>In survival the blocks need no research, like the Control Panel.</summary>
    private static void UnlockedPostfix(EntityCompositeDefinition block, ref bool __result)
    {
        if (__result || block == null)
            return;
        Guid g = block.Guid;
        foreach (var b in Blocks)
            if (g == b.Ours(ServerComposition) || g == b.Ours(ClientComposition))
                __result = true;
    }

    private static IDefinitionObjectBuilderLocator? WithOurBlocks(ProjectBasedDefinitionSetManagerComponent manager)
    {
        var world = ((Dictionary<string, DefinitionList>)_mountedLists!.GetValue(manager)!)[WorldSet];
        var stock = world.Definitions;

        var missing = Needs.Concat(Definitions.Where(d => d.Parent != null).Select(d => d.Parent!))
            .Where(g => !stock.ContainsKey(Guid.Parse(g))).ToList();
        if (missing.Count > 0)
        {
            Log.Write($"Scout Core, Mining Core and Mining Scout Status Core left out: this game build no longer has {string.Join(", ", missing)}. The blocks won't be in this world.");
            return null;
        }
        if (Blocks.Any(b => Definitions.Any(d => stock.ContainsKey(b.Ours(d.Id)))))
            return null; // already in the list

        foreach (var b in Blocks)
            RegisterFiles(b);

        var entries = new List<DefinitionLoadingData>();
        foreach (var d in Definitions)
        {
            if (d.Parent == null)
            {
                foreach (var b in Blocks)
                    entries.Add(new DefinitionLoadingData(b.Ours(d.Id), d.Suffix.Contains("Kind") ? typeof(BlockKindDefinition) : typeof(BlockGroupDefinition)));
                continue;
            }
            // Ours are more copies of the stock template, and the template has to list them as such: one entry
            // for the template with all of them, as a list can't hold the same definition twice.
            var parent = stock[Guid.Parse(d.Parent)];
            foreach (var b in Blocks)
                entries.Add(new DefinitionLoadingData(b.Ours(d.Id), parent.Type, PartialDefinitionKind.Copy, parent.Guid));
            entries.Add(new DefinitionLoadingData(parent.Guid, parent.Type, [], [.. Blocks.Select(b => b.Ours(d.Id))], parent.PartialKind, parent.BaseGuid, parent.Flags));
        }
        var merged = world.MergeWith(new DefinitionList(entries.ToArray()), out _);
        Log.Write($"Scout Core, Mining Core and Mining Scout Status Core added to the world's blocks ({stock.Count} -> {merged.Definitions.Count} definitions).");
        return new DefinitionListLocator(merged);
    }

    /// <summary>Makes a block's folder readable through the game's own file system and names each file's GUID.</summary>
    private static void RegisterFiles(Block b)
    {
        var content = ContentStorageManager.Instance;
        var cache = Singleton<FileSystem>.Instance.ContentCache;
        if (!content.FileExists(Path.Combine(b.Mount, b.File(Definitions[0].Suffix))))
            content.MountPath(b.Mount, new LocalFileReader(b.Folder, (IFileReader)_nativeFiles!.GetValue(null)!), ignoreCaches: true);
        foreach (var (id, file) in Files(b))
        {
            Guid guid = b.Ours(id);
            var handle = new ResourceHandle(in guid);
            if (!cache.TryTranslateResourceHandle(handle, out _))
                cache.SetMapping(handle, (FileHandle)_fileHandle!.Invoke(null, new object[] { RootPath.Content, Path.Combine(b.Mount, file) })!);
        }
    }

    /// <summary>For the log: are the blocks really there once a world is running?</summary>
    public static bool ScoutCoreInWorld => Singleton<DefinitionManager>.Instance.TryGetDefinition(ScoutCoreId, out Definition? _);
    public static bool MiningCoreInWorld => Singleton<DefinitionManager>.Instance.TryGetDefinition(MiningCoreId, out Definition? _);
    public static bool StatusCoreInWorld => Singleton<DefinitionManager>.Instance.TryGetDefinition(StatusCoreId, out Definition? _);
}
