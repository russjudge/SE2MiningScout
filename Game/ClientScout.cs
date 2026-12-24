using System.Diagnostics;
using Avalonia.Threading;
using Keen.Game2.Client.GameSystems.PlayerControl;
using Keen.Game2.Simulation.GameSystems.GPS;
using Keen.Game2.Simulation.GameSystems.Player;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.Physicss;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Definitions;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Utils;
using Keen.VRage.Multiplayer.NetworkStories;
using Keen.VRage.Physics.Data;
using SE2Core;

namespace SE2MiningScout.Game;

/// <summary>
/// Client scene tick: turns UI commands into server commands (with the ship's position, or its scout
/// number), keeps the asteroid list fresh while it matters, describes the ship whose terminal is open, and
/// places GPS markers for ore the server found.
/// </summary>
internal static class ClientScout
{
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static double _nextAsteroids, _nextDescribe, _nextCount, _nextMarkers;
    private static int _readyNearby;
    /// <summary>Markers on their way to the server and back, so not in the player's list yet.</summary>
    private static readonly List<(Marker Marker, double Until)> OnTheWay = new();
    private static Session? _session;
    private static bool _measuring = true;

    public static void Tick(Session client)
    {
        if (!ReferenceEquals(client, _session))
        {
            _session = client;
            OnTheWay.Clear();
            ScoutBus.MarkerRequests.Clear();   // left over from another world
            ScoutBus.MarkerResults.Clear();
            Asteroids.Forget();
            _measuring = true;
            ScoutBus.Asteroids = Array.Empty<AsteroidInfo>();
            ScoutBus.Markers = Array.Empty<Marker>();
            _nextMarkers = 0;
            Log.Write($"Blocks in this world: Scout Core {(CoreBlocks.ScoutCoreInWorld ? "available" : "NOT available")}, Mining Core {(CoreBlocks.MiningCoreInWorld ? "available" : "NOT available")}, " +
                      $"Mining Scout Status Core {(CoreBlocks.StatusCoreInWorld ? "available" : "NOT available")}.");
        }
        double now = Clock.Elapsed.TotalSeconds;

        while (ScoutBus.UiCommands.TryDequeue(out var c))
            Handle(client, c);

        if (now >= _nextMarkers && (ScoutBus.Miners.Active > 0 || ScoutBus.ViewedGrid != null))
        {
            // The miners find tagged ore by the player's markers.
            _nextMarkers = now + 2;
            if (PlayerMarkers(client, quiet: true) is { } markers)
                ScoutBus.Markers = markers;
        }
        if (now >= _nextAsteroids && (ScoutBus.Busy > 0 || ScoutBus.ViewedGrid != null))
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
            _nextDescribe = now + 0.5;
            try { ScoutBus.Viewed = Describe(client, viewed, now); }
            catch { ScoutBus.ViewedGrid = null; } // terminal closed on a ship that's gone
        }

        while (ScoutBus.MarkerRequests.TryDequeue(out var batch))
            Hooks.Markers.Run(() => Geotag(client, batch, now));
    }

    private static void Handle(Session client, UiCommand c)
    {
        var kind = c.Kind;
        var gridEntity = c.ClientGrid as Entity;
        var grid = gridEntity?.TryGet<CubeGridComponent>();
        if (kind is ScoutCommandKind.ReturnHome or ScoutCommandKind.Stop)
        {
            if (gridEntity == null)
            {
                ScoutBus.ServerCommands.Enqueue(new ScoutCommand(kind, c.Who));
                return;
            }
            // One ship: as the scout or as the miner it is, whichever tab the button was on.
            bool mining = c.Who == Drones.AllMiners;
            int who = grid == null ? 0 : mining ? IdentifyMiner(gridEntity, grid) : Identify(gridEntity, grid);
            if (who == 0)
            {
                ScoutBus.Tell(mining ? "This ship isn't out mining" : "This ship isn't out scouting");
                return;
            }
            ScoutBus.ServerCommands.Enqueue(new ScoutCommand(kind, who));
            return;
        }
        if (gridEntity == null || grid == null)
        {
            ScoutBus.Tell("Can't start: open the terminal on the ship you want to send");
            return;
        }
        string? problem = kind == ScoutCommandKind.Start ? ScoutParts.Read(grid).Problem
            : kind == ScoutCommandKind.StartMiner ? MinerParts.Read(grid).Problem : null;
        if (problem != null)
        {
            ScoutBus.Tell($"Can't start: {problem}");
            Log.Write($"Start refused: {problem}.");
            return;
        }
        ScoutBus.Asteroids = Asteroids.List(client, measure: true).Select(b => b.Info).ToList();
        _nextAsteroids = 0;
        if (kind == ScoutCommandKind.StartMiner && PlayerMarkers(client, quiet: false) is { } markers)
            ScoutBus.Markers = markers;
        ScoutBus.Tell("Starting...");
        ScoutBus.ServerCommands.Enqueue(new ScoutCommand(kind, 0, gridEntity.Data.GetWorldTransform().Position, grid.DisplayName.ToString()));
    }

    /// <summary>The ship's scout number, or 0 if it isn't one of the scouts that are flying.</summary>
    private static int Identify(Entity gridEntity, CubeGridComponent grid) =>
        ScoutBus.Fleet.Find(grid.DisplayName.ToString(), gridEntity.Data.GetWorldTransform().Position) is { Flying: true } s ? s.Number : 0;

    /// <summary>The ship's miner number, or 0 if it isn't one of the miners that are at work.</summary>
    private static int IdentifyMiner(Entity gridEntity, CubeGridComponent grid) =>
        ScoutBus.Miners.Find(grid.DisplayName.ToString(), gridEntity.Data.GetWorldTransform().Position) is { Active: true } m ? m.Number : 0;

    private static ViewedShip Describe(Session client, Entity gridEntity, double now)
    {
        var grid = gridEntity.TryGet<CubeGridComponent>();
        if (grid == null)
            return ViewedShip.None;
        var s = ScoutSettingsStore.Current;
        Vector3D pos = gridEntity.Data.GetWorldTransform().Position;
        if (now >= _nextCount || !ReferenceEquals(ScoutBus.Viewed.Grid, gridEntity))
        {
            _nextCount = now + 3;
            _readyNearby = CountReady(client, pos);
        }
        int inRange = ScoutBus.Asteroids.Count(a => Vector3D.Distance(a.Center, pos) <= s.RangeMeters);
        string name = grid.DisplayName.ToString();
        string rocks = $"Asteroids within {s.RangeMeters:0} m: {inRange} (of {ScoutBus.Asteroids.Count} the game has loaded nearby)";
        string info = $"{name}\n{ScoutParts.Read(grid).Describe()}\n{rocks}";
        var ores = ScoutBus.OreNames;
        int tagged = ScoutBus.Markers.Count(m => Vector3D.Distance(m.Position, pos) <= s.RangeMeters + 200 && MinerBoard.OreOf(m.Name, ores) != null);
        string minerInfo = $"{name}\n{MinerParts.Read(grid).Describe()}\n{rocks}, ore markers on them: {tagged}";
        return new ViewedShip(gridEntity, info, ScoutBus.Fleet.Find(name, pos)?.Number ?? 0, _readyNearby,
            minerInfo, ScoutBus.Miners.Find(name, pos)?.Number ?? 0, name);
    }

    /// <summary>Ships near here that "Start all" would send out.</summary>
    private static int CountReady(Session client, Vector3D near)
    {
        int ready = 0;
        foreach (var e in client.GetEntitiesOfType<CubeGridComponent>())
        {
            try
            {
                if (Vector3D.Distance(e.Data.GetWorldTransform().Position, near) <= ScoutBus.FleetRange && e.TryGet<CubeGridComponent>() is { } grid &&
                    ScoutParts.Read(grid).Ready && Identify(e, grid) == 0 && !IsStation(e) && !grid.GetAllGridsInShip().Any(IsStation))
                    ready++;
            }
            catch
            {
                // Just being unloaded: not a ship to count on.
            }
        }
        return ready;
    }

    private static bool IsStation(Entity e) => e.TryGet<GridPhysicsComponent>()?.GridMotionType == BodyArgs.Motion.Static;

    /// <summary>Marks the finds the player hasn't got a marker for yet.</summary>
    private static void Geotag(Session client, MarkerBatch batch, double now)
    {
        var s = ScoutSettingsStore.Current;
        OnTheWay.RemoveAll(m => now > m.Until);
        var listed = PlayerMarkers(client, quiet: false) ?? new List<Marker>();
        var existing = listed.Concat(OnTheWay.Select(m => m.Marker)).ToList();
        var (add, already) = MarkerRules.Sort(batch.Finds, s.Prefix, existing);

        OnTheWay.AddRange(add.Select(m => (m, now + 10)));
        ScoutBus.MarkerResults.Enqueue(new MarkerResult(batch.Flight, add.Count, already.Count));
        Log.Write($"GPS: {add.Count} marker(s) to add, {already.Count} already marked (checked against {listed.Count} marker(s)), prefix \"{s.Prefix}\", colour {s.ColorHex}." +
                  string.Concat(already.Select(a => $"\n    \"{a.Find.Name}\" is already marked {Vector3D.Distance(a.Find.Position, a.By.Position):0.0} m away")));
        if (add.Count > 0)
            Dispatcher.UIThread.Post(() => Hooks.Markers.Run(() => PlaceMarkers(client, add, s)));
    }

    /// <summary>Every marker in the player's GPS list, hidden ones and ones from earlier sessions included.
    /// Null if the list can't be read (just now).</summary>
    private static List<Marker>? PlayerMarkers(Session client, bool quiet)
    {
        try
        {
            if (MarkerData(client) is { } data)
                return AllMarkers(data).Select(m => new Marker(m.Name, m.Position)).ToList();
            if (!quiet)
                Log.Write("GPS: the game hasn't loaded the marker list yet, so duplicates can't be checked.");
        }
        catch (Exception ex)
        {
            // Better a marker too many than ore that isn't marked at all.
            if (!quiet)
                Log.Write($"GPS: couldn't read the marker list, so duplicates can't be checked: {ex.Message}");
        }
        return null;
    }

    /// <summary>The local player's GPS markers, or null until the game has them.</summary>
    internal static GPSMarkersData? MarkerData(Session client)
    {
        var data = client.Get<IPerPlayerDataClient>();
        return data.IsReplicated ? data.GetPerPlayerData<GPSMarkersData>(client.Get<ClientPlayersSessionComponent>().LocalPlayerIdentity) : null;
    }

    /// <summary>All of them: the ones the player has put in groups too.</summary>
    internal static IEnumerable<GPSMarker> AllMarkers(GPSMarkersData data) =>
        data.GPSMarkers.Concat(data.MarkersGroups.SelectMany(g => g.Markers));

    /// <summary>UI thread, like the game's own GPS screen. The icon is the game's own for a marker the player places
    /// (not its default, which is the mission marker's); <see cref="MarkerIcons"/> draws it in the marker's colour.</summary>
    private static void PlaceMarkers(Session client, List<Marker> markers, ScoutSettings s)
    {
        ScoutSettings.TryParseColor(s.ColorHex, out byte r, out byte g, out byte b);
        var color = new ColorSRGB(r, g, b, (byte)255);
        var cfg = Singleton<DefinitionManager>.Instance.GetConfiguration<GPSMarkersConfiguration>();
        foreach (var m in markers)
        {
            var p = new GPSMarkerParams(cfg.PlayerMadeMarkerType, m.Name, m.Position, cfg.PlayerCreatedMarkerIcon, color,
                $"{MarkerIcons.Note} {DateTime.Now:HH:mm}");
            GPSMarkersData.AddMarker(client, p).SkipWait();
        }
    }
}
