using System.Collections.Concurrent;
using Keen.VRage.Library.Mathematics;

namespace SE2MiningScout;

/// <summary>An asteroid as the scout sees it: a stable key (procedural id, same on client and server),
/// and the sphere the rock fits in (world centre, radius in metres). Until it is <paramref name="Measured"/>
/// that sphere is only a generous guess.</summary>
internal readonly record struct AsteroidInfo(string Key, Vector3D Center, double Radius, bool Measured = true);

/// <summary>One ore find to geotag: ore name and world position.</summary>
internal readonly record struct OreFind(string Ore, Vector3D Position);

/// <summary>What one asteroid's scan found. The flight number says which scout's.</summary>
internal sealed record MarkerBatch(int Flight, IReadOnlyList<OreFind> Finds);

/// <summary>What became of a <see cref="MarkerBatch"/>: new markers, and finds that were already marked.</summary>
internal readonly record struct MarkerResult(int Flight, int Added, int Already);

internal enum ScoutPhase { Idle, Searching, Travelling, Scanning, Returning, Home, Stopped }

/// <summary>What one scout is doing, for the terminal tab and the HUD. Immutable snapshot.</summary>
/// <param name="Number">1 for the first scout, and so on.</param>
/// <param name="Surveyed">Asteroids this scout has surveyed...</param>
/// <param name="Share">... of those it has to do.</param>
/// <param name="Since">When it got into this phase.</param>
internal sealed record ScoutStatus(
    int Number,
    string GridName,
    Vector3D Position,
    double Speed,
    ScoutPhase Phase,
    DateTime Since,
    string Headline,
    string Detail,
    int Surveyed,
    int Share,
    int Markers,
    int AlreadyMarked,
    double FuelPercent)
{
    public bool Flying => Phase is ScoutPhase.Searching or ScoutPhase.Travelling or ScoutPhase.Scanning or ScoutPhase.Returning;
    public string MarkerCount => Count(Markers, AlreadyMarked);

    /// <summary>"3 new, 5 already marked".</summary>
    public static string Count(int added, int already) => already > 0 ? $"{added} new, {already} already marked" : $"{added}";
}

/// <summary>All scouts of this survey, the ones that are back included. Immutable snapshot.</summary>
/// <param name="Surveyed">Asteroids surveyed by all of them together...</param>
/// <param name="InRange">... of those in range of their start points.</param>
internal sealed record FleetStatus(IReadOnlyList<ScoutStatus> Scouts, int Surveyed, int InRange)
{
    public static readonly FleetStatus None = new(Array.Empty<ScoutStatus>(), 0, 0);
    public int Flying => Scouts.Count(s => s.Flying);
    public string MarkerCount => ScoutStatus.Count(Scouts.Sum(s => s.Markers), Scouts.Sum(s => s.AlreadyMarked));

    /// <summary>The scout that is this ship. Its name and place are all the two sides of the game have in common:
    /// the client sees a moving ship a little later than the server.</summary>
    public ScoutStatus? Find(string gridName, Vector3D position) => Scouts
        .Where(s => s.GridName == gridName && Vector3D.Distance(s.Position, position) < 5 + s.Speed * 0.5)
        .MinBy(s => Vector3D.Distance(s.Position, position));
}

/// <summary>Something to tell the player that isn't about a scout in flight ("Can't start: ...").</summary>
internal sealed record Notice(string Text, DateTime At)
{
    public static readonly Notice None = new("", DateTime.MinValue);
}

internal enum ScoutCommandKind
{
    /// <summary>Start the ship at the given position.</summary>
    Start,
    /// <summary>Start every ship with a Scout Core near the given position.</summary>
    StartAll,
    ReturnHome,
    Stop,
}

/// <summary>Client tick -> server tick.</summary>
/// <param name="Scout">For ReturnHome and Stop: which scout; 0 = all of them.</param>
/// <param name="Position">For Start and StartAll.</param>
internal readonly record struct ScoutCommand(ScoutCommandKind Kind, int Scout = 0, Vector3D Position = default, string GridName = "");

/// <summary>
/// Hand-off points between the three threads involved:
///  - UI thread (terminal tab, HUD, keys) posts commands and reads <see cref="Fleet"/>;
///  - client scene tick lists asteroids (the client streams them out to ~11 km) and places GPS markers;
///  - server scene tick flies the ships, reads fuel/damage and scans ore.
/// Everything here is either a concurrent queue or an immutable snapshot swapped atomically.
/// </summary>
internal static class ScoutBus
{
    /// <summary>"Start all" takes ships this far around the one whose terminal is open, in metres.</summary>
    public const double FleetRange = 2500;

    /// <summary>UI -> client tick. ClientGrid is the ship the terminal is open on (opaque here); for ReturnHome and
    /// Stop, null means every scout.</summary>
    public static readonly ConcurrentQueue<(ScoutCommandKind Kind, object? ClientGrid)> UiCommands = new();

    public static readonly ConcurrentQueue<ScoutCommand> ServerCommands = new();

    /// <summary>Server tick -> client tick: ore to geotag.</summary>
    public static readonly ConcurrentQueue<MarkerBatch> MarkerRequests = new();

    /// <summary>Client tick -> server tick: how many of those were new.</summary>
    public static readonly ConcurrentQueue<MarkerResult> MarkerResults = new();

    private static volatile IReadOnlyList<AsteroidInfo> _asteroids = Array.Empty<AsteroidInfo>();
    private static volatile FleetStatus _fleet = FleetStatus.None;
    private static volatile Notice _notice = SE2MiningScout.Notice.None;
    private static volatile object? _viewedGrid;
    private static volatile ViewedShip _viewed = ViewedShip.None;

    /// <summary>Asteroids the client currently has streamed in (published by the client tick).</summary>
    public static IReadOnlyList<AsteroidInfo> Asteroids { get => _asteroids; set => _asteroids = value; }

    /// <summary>Published by the server tick.</summary>
    public static FleetStatus Fleet { get => _fleet; set => _fleet = value; }

    /// <summary>The last thing to tell the player (client or server tick).</summary>
    public static Notice Notice => _notice;
    public static void Tell(string text) => _notice = new Notice(text, DateTime.UtcNow);

    /// <summary>The client grid whose terminal tab is open (so the client tick can describe it).</summary>
    public static object? ViewedGrid { get => _viewedGrid; set => _viewedGrid = value; }

    /// <summary>Client tick's description of <see cref="ViewedGrid"/>.</summary>
    public static ViewedShip Viewed { get => _viewed; set => _viewed = value; }
}

/// <summary>What the terminal tab shows about the ship it is open on.</summary>
/// <param name="Grid">The client grid this is about.</param>
/// <param name="Info">"Ore Detector: ready" etc.</param>
/// <param name="Scout">Its number if it is one of the scouts in <see cref="ScoutBus.Fleet"/>, else 0.</param>
/// <param name="ReadyNearby">Ships "Start all" would start, this one included.</param>
internal sealed record ViewedShip(object? Grid, string Info, int Scout, int ReadyNearby)
{
    public static readonly ViewedShip None = new(null, "", 0, 0);
}
