using System.Collections.Concurrent;
using Keen.VRage.Library.Mathematics;

namespace SE2MiningScout;

/// <summary>An asteroid as the scout sees it: a stable key (procedural id, same on client and server),
/// and the sphere the rock fits in (world centre, radius in metres). Until it is <paramref name="Measured"/>
/// that sphere is only a generous guess.</summary>
internal readonly record struct AsteroidInfo(string Key, Vector3D Center, double Radius, bool Measured = true);

/// <summary>One ore find to geotag: ore name and world position.</summary>
internal readonly record struct OreFind(string Ore, Vector3D Position);

/// <summary>What one asteroid's scan found. The mission number tells an earlier survey's leftovers apart.</summary>
internal sealed record MarkerBatch(int Mission, IReadOnlyList<OreFind> Finds);

/// <summary>What became of a <see cref="MarkerBatch"/>: new markers, and finds that were already marked.</summary>
internal readonly record struct MarkerResult(int Mission, int Added, int Already);

internal enum ScoutPhase { Idle, Searching, Travelling, Scanning, Returning, Home, Stopped }

/// <summary>What the scout is doing, for the terminal tab and the HUD. Immutable snapshot.</summary>
internal sealed record ScoutStatus(
    ScoutPhase Phase,
    string Headline,
    string Detail,
    int Surveyed,
    int Known,
    int Markers,
    int AlreadyMarked,
    double FuelPercent,
    string GridName)
{
    public static readonly ScoutStatus Idle = new(ScoutPhase.Idle, "Idle", "", 0, 0, 0, 0, double.NaN, "");
    /// <summary>"3 new, 5 already marked".</summary>
    public string MarkerCount => AlreadyMarked > 0 ? $"{Markers} new, {AlreadyMarked} already marked" : $"{Markers}";
    public bool Flying => Phase is ScoutPhase.Searching or ScoutPhase.Travelling or ScoutPhase.Scanning or ScoutPhase.Returning;
}

internal enum ScoutCommandKind { Start, ReturnHome, Stop }

/// <summary>
/// Hand-off points between the three threads involved:
///  - UI thread (terminal tab, HUD, keys) posts commands and reads <see cref="Status"/>;
///  - client scene tick lists asteroids (the client streams them out to ~11 km) and places GPS markers;
///  - server scene tick flies the ship, reads fuel/damage and scans ore.
/// Everything here is either a concurrent queue or an immutable snapshot swapped atomically.
/// </summary>
internal static class ScoutBus
{
    /// <summary>UI -> client tick. The payload is the client grid entity (opaque here).</summary>
    public static readonly ConcurrentQueue<(ScoutCommandKind Kind, object? ClientGrid)> UiCommands = new();

    /// <summary>Client tick -> server tick. Start carries the grid's world position and name.</summary>
    public static readonly ConcurrentQueue<(ScoutCommandKind Kind, Vector3D GridPosition, string GridName)> ServerCommands = new();

    /// <summary>Server tick -> client tick: ore to geotag.</summary>
    public static readonly ConcurrentQueue<MarkerBatch> MarkerRequests = new();

    /// <summary>Client tick -> server tick: how many of those were new.</summary>
    public static readonly ConcurrentQueue<MarkerResult> MarkerResults = new();

    private static volatile IReadOnlyList<AsteroidInfo> _asteroids = Array.Empty<AsteroidInfo>();
    private static volatile ScoutStatus _status = ScoutStatus.Idle;
    private static volatile object? _viewedGrid;
    private static volatile string _viewedGridInfo = "";

    /// <summary>Asteroids the client currently has streamed in (published by the client tick).</summary>
    public static IReadOnlyList<AsteroidInfo> Asteroids { get => _asteroids; set => _asteroids = value; }

    /// <summary>Published by the server tick.</summary>
    public static ScoutStatus Status { get => _status; set => _status = value; }

    /// <summary>The client grid whose terminal tab is open (so the client tick can describe it).</summary>
    public static object? ViewedGrid { get => _viewedGrid; set => _viewedGrid = value; }

    /// <summary>Client tick's description of <see cref="ViewedGrid"/> ("Ore Detector: yes" etc).</summary>
    public static string ViewedGridInfo { get => _viewedGridInfo; set => _viewedGridInfo = value; }
}
