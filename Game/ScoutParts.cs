using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;

namespace SE2MiningScout.Game;

/// <summary>A block the scout can't do without, as found on a ship.</summary>
internal enum PartState { Missing, Unfinished, Off, Ready }

/// <summary>Whether a ship has the blocks scouting needs: a Scout Core and an Ore Detector.</summary>
internal readonly record struct ScoutParts(PartState Core, PartState Detector)
{
    // Ore Detector block definitions (small / large) in 4.1.
    private static readonly Guid OreDetectorSmall = new("1f458c5d-553a-4fe7-a120-c7622f868d95");
    private static readonly Guid OreDetectorLarge = new("e5202353-215a-4a62-a728-07044f8f43e9");

    public bool Ready => Core == PartState.Ready && Detector == PartState.Ready;

    /// <summary>What is missing, in the player's words, or null when the ship can scout.</summary>
    public string? Problem => Core == PartState.Off ? "This ship is switched off" // the Core uses no power of its own
        : Say("Scout Core", Core) ?? Say("Ore Detector", Detector);

    public string Describe() => $"Scout Core: {(Core == PartState.Off ? "ship switched off" : Word(Core))}    Ore Detector: {Word(Detector)}";

    internal static string? Say(string name, PartState s) => s switch
    {
        PartState.Missing => $"This ship needs {(name[0] == 'O' ? "an" : "a")} {name}",
        PartState.Unfinished => $"The {name} isn't finished or is too damaged - weld it up",
        PartState.Off => $"The {name} is switched off or has no power",
        _ => null,
    };

    internal static string Word(PartState s) => s switch
    {
        PartState.Missing => "none - fit one",
        PartState.Unfinished => "needs welding",
        PartState.Off => "off or no power",
        _ => "ready",
    };

    /// <summary>The best of each kind on this grid (a spare broken detector doesn't matter).</summary>
    public static ScoutParts Read(CubeGridComponent grid)
    {
        var (core, detector) = Read(grid, CoreBlocks.ScoutCoreId);
        return new ScoutParts(core, detector);
    }

    /// <summary>The state of the core block with this id, and of the Ore Detector.</summary>
    internal static (PartState Core, PartState Detector) Read(CubeGridComponent grid, Guid coreId)
    {
        PartState core = PartState.Missing, detector = PartState.Missing;
        grid.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
        {
            if (b.Definition == null || b.IsDestroyed)
                return;
            if (b.Definition.Guid == coreId)
                core = Best(core, b);
            else if (IsOreDetector(b))
                detector = Best(detector, b);
        }, false);
        return (core, detector);
    }

    public static bool HasCore(CubeGridComponent grid) => Read(grid).Core != PartState.Missing;

    internal static PartState State(CubeBlockComponent b) =>
        b is not FunctionalBlockComponent f ? PartState.Ready
        : !f.Functional ? PartState.Unfinished
        : !f.Working ? PartState.Off
        : PartState.Ready;

    internal static PartState Best(PartState sofar, CubeBlockComponent b)
    {
        var s = State(b);
        return s > sofar ? s : sofar;
    }

    internal static bool IsOreDetector(CubeBlockComponent b)
    {
        var g = b.Definition.Guid;
        if (g == OreDetectorSmall || g == OreDetectorLarge)
            return true;
        try { return b.Definition.UIData.Name.TextId.ToString().Contains("OreDetector", StringComparison.Ordinal); }
        catch { return false; }
    }
}

/// <summary>The blocks of a mining drone that both sides of the game can see: its Mining Core, and the Ore Detector
/// it may have. Its drills and connector only the server knows: see <see cref="MinerGear"/>.</summary>
internal readonly record struct MinerParts(PartState Core, PartState Detector)
{
    /// <summary>What is missing, in the player's words, or null.</summary>
    public string? Problem => Core == PartState.Off ? "This ship is switched off" : ScoutParts.Say("Mining Core", Core);

    public string Describe() =>
        $"Mining Core: {(Core == PartState.Off ? "ship switched off" : ScoutParts.Word(Core))}    " +
        $"Ore Detector: {(Detector == PartState.Missing ? "none (it only mines ore that is tagged)" : ScoutParts.Word(Detector))}";

    public static MinerParts Read(CubeGridComponent grid)
    {
        var (core, detector) = ScoutParts.Read(grid, CoreBlocks.MiningCoreId);
        return new MinerParts(core, detector);
    }

    public static bool HasCore(CubeGridComponent grid) => Read(grid).Core != PartState.Missing;
}
