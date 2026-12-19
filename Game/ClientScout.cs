using System.Diagnostics;
using Avalonia.Threading;
using Keen.Game2.Simulation.GameSystems.GPS;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Definitions;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Utils;
using Keen.VRage.Multiplayer.NetworkStories;
using SE2Core;

namespace SE2MiningScout.Game;

/// <summary>
/// Client scene tick: turns UI commands into server commands (with the ship's position), keeps the
/// asteroid list fresh while it matters, describes the ship whose terminal is open, and places GPS
/// markers for ore the server found.
/// </summary>
internal static class ClientScout
{
    // Ore Detector block definitions (small / large grid) in 4.1.
    private static readonly Guid OreDetectorSmall = new("1f458c5d-553a-4fe7-a120-c7622f868d95");
    private static readonly Guid OreDetectorLarge = new("e5202353-215a-4a62-a728-07044f8f43e9");

    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static double _nextAsteroids, _nextDescribe;
    private static readonly HashSet<string> Placed = new();
    private static Session? _session;
    private static bool _measuring = true;

    public static void Tick(Session client)
    {
        if (!ReferenceEquals(client, _session))
        {
            _session = client;
            lock (Placed)
                Placed.Clear();
            ScoutBus.MarkerRequests.Clear();   // left over from another world
            Asteroids.Forget();
            _measuring = true;
            ScoutBus.Asteroids = Array.Empty<AsteroidInfo>();
        }
        double now = Clock.Elapsed.TotalSeconds;

        while (ScoutBus.UiCommands.TryDequeue(out var c))
            Handle(c.Kind, c.ClientGrid as Entity);

        if (now >= _nextAsteroids && (ScoutBus.Status.Flying || ScoutBus.ViewedGrid != null))
        {
            var rocks = Asteroids.List(client, measure: true).Select(b => b.Info).ToList();
            ScoutBus.Asteroids = rocks;
            bool all = rocks.All(a => a.Measured);
            _nextAsteroids = now + (all ? 2 : 0.25);
            if (_measuring && all && rocks.Count > 0)
            {
                _measuring = false;
                Log.Write($"Measured {rocks.Count} asteroid(s): radius {rocks.Min(a => a.Radius):0}-{rocks.Max(a => a.Radius):0} m.");
            }
        }
        if (now >= _nextDescribe && ScoutBus.ViewedGrid is Entity viewed)
        {
            _nextDescribe = now + 1;
            try { ScoutBus.ViewedGridInfo = Describe(viewed); }
            catch { ScoutBus.ViewedGrid = null; } // terminal closed on a ship that's gone
        }

        if (!ScoutBus.MarkerRequests.IsEmpty)
        {
            var batch = new List<OreFind>();
            while (ScoutBus.MarkerRequests.TryDequeue(out var f))
                batch.Add(f);
            Hooks.Markers.Run(() => Dispatcher.UIThread.Post(() => Hooks.Markers.Run(() => PlaceMarkers(client, batch))));
        }
    }

    private static void Handle(ScoutCommandKind kind, Entity? gridEntity)
    {
        if (kind != ScoutCommandKind.Start)
        {
            ScoutBus.ServerCommands.Enqueue((kind, default, ""));
            return;
        }
        var grid = gridEntity?.TryGet<CubeGridComponent>();
        if (gridEntity == null || grid == null)
        {
            ScoutBus.Status = ScoutStatus.Idle with { Headline = "Can't start", Detail = "Open the terminal on the ship you want to send" };
            return;
        }
        if (!HasOreDetector(grid))
        {
            ScoutBus.Status = ScoutStatus.Idle with { Headline = "Can't start", Detail = "This ship needs an Ore Detector - that's the scout block" };
            return;
        }
        string name = grid.DisplayName.ToString();
        Vector3D pos = gridEntity.Data.GetWorldTransform().Position;
        ScoutBus.Asteroids = Asteroids.List(_session!, measure: true).Select(b => b.Info).ToList();
        _nextAsteroids = 0;
        ScoutBus.Status = ScoutStatus.Idle with { Phase = ScoutPhase.Searching, Headline = "Starting...", GridName = name };
        ScoutBus.ServerCommands.Enqueue((ScoutCommandKind.Start, pos, name));
    }

    private static string Describe(Entity gridEntity)
    {
        var grid = gridEntity.TryGet<CubeGridComponent>();
        if (grid == null)
            return "";
        string detector = HasOreDetector(grid) ? "Scout block (Ore Detector): fitted" : "Scout block: none - fit an Ore Detector to this ship";
        var s = ScoutSettingsStore.Current;
        Vector3D pos = gridEntity.Data.GetWorldTransform().Position;
        int inRange = ScoutBus.Asteroids.Count(a => Vector3D.Distance(a.Center, pos) <= s.RangeMeters);
        return $"{grid.DisplayName}\n{detector}\nAsteroids within {s.RangeMeters:0} m: {inRange} (of {ScoutBus.Asteroids.Count} the game has loaded nearby)";
    }

    private static bool HasOreDetector(CubeGridComponent grid)
    {
        bool found = false;
        grid.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
        {
            if (found || b.Definition == null)
                return;
            var g = b.Definition.Guid;
            if (g == OreDetectorSmall || g == OreDetectorLarge)
                found = true;
            else
            {
                try { found = b.Definition.UIData.Name.ToString().Contains("OreDetector", StringComparison.Ordinal); }
                catch { }
            }
        }, false);
        return found;
    }

    /// <summary>UI thread, like the game's own GPS screen.</summary>
    private static void PlaceMarkers(Session client, List<OreFind> finds)
    {
        var s = ScoutSettingsStore.Current;
        ScoutSettings.TryParseColor(s.ColorHex, out byte r, out byte g, out byte b);
        var color = new ColorSRGB(r, g, b, (byte)255);
        var cfg = Singleton<DefinitionManager>.Instance.GetConfiguration<GPSMarkersConfiguration>();
        int added = 0;
        foreach (var f in finds)
        {
            // Same ore within 25 m of one we already placed this session: skip.
            string key = $"{f.Ore}|{Math.Round(f.Position.X / 25)},{Math.Round(f.Position.Y / 25)},{Math.Round(f.Position.Z / 25)}";
            lock (Placed)
                if (!Placed.Add(key))
                    continue;
            var p = new GPSMarkerParams(cfg.PlayerMadeMarkerType, $"{s.Prefix} {f.Ore}", f.Position, cfg.DefaultIcon, color,
                $"Found by Mining Scout {DateTime.Now:HH:mm}");
            GPSMarkersData.AddMarker(client, p).SkipWait();
            added++;
        }
        Interlocked.Add(ref ScoutBus.MarkersPlaced, added);
        Log.Write($"GPS: {added} marker(s) added ({finds.Count - added} duplicate(s) skipped), prefix \"{s.Prefix}\", colour {s.ColorHex}.");
    }
}
