using System.Diagnostics;
using Avalonia.Threading;
using Keen.Game2.Client.GameSystems.PlayerControl;
using Keen.Game2.Simulation.GameSystems.GPS;
using Keen.Game2.Simulation.GameSystems.Player;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.VRage.Core.Game.Components;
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
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static double _nextAsteroids, _nextDescribe;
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
            Log.Write(ScoutBlock.InWorld ? "Scout Core block: available in this world." : "Scout Core block: NOT available in this world.");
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

        while (ScoutBus.MarkerRequests.TryDequeue(out var batch))
            Hooks.Markers.Run(() => Geotag(client, batch, now));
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
        if (ScoutParts.Read(grid).Problem is string problem)
        {
            ScoutBus.Status = ScoutStatus.Idle with { Headline = "Can't start", Detail = problem };
            Log.Write($"Start refused: {problem}.");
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
        var s = ScoutSettingsStore.Current;
        Vector3D pos = gridEntity.Data.GetWorldTransform().Position;
        int inRange = ScoutBus.Asteroids.Count(a => Vector3D.Distance(a.Center, pos) <= s.RangeMeters);
        return $"{grid.DisplayName}\n{ScoutParts.Read(grid).Describe()}\nAsteroids within {s.RangeMeters:0} m: {inRange} (of {ScoutBus.Asteroids.Count} the game has loaded nearby)";
    }

    /// <summary>Marks the finds the player hasn't got a marker for yet.</summary>
    private static void Geotag(Session client, MarkerBatch batch, double now)
    {
        var s = ScoutSettingsStore.Current;
        OnTheWay.RemoveAll(m => now > m.Until);
        var listed = PlayerMarkers(client);
        var existing = listed.Concat(OnTheWay.Select(m => m.Marker)).ToList();
        var (add, already) = MarkerRules.Sort(batch.Finds, s.Prefix, existing);

        OnTheWay.AddRange(add.Select(m => (m, now + 10)));
        ScoutBus.MarkerResults.Enqueue(new MarkerResult(batch.Mission, add.Count, already.Count));
        Log.Write($"GPS: {add.Count} marker(s) to add, {already.Count} already marked (checked against {listed.Count} marker(s)), prefix \"{s.Prefix}\", colour {s.ColorHex}." +
                  string.Concat(already.Select(a => $"\n    \"{a.Find.Name}\" is already marked {Vector3D.Distance(a.Find.Position, a.By.Position):0.0} m away")));
        if (add.Count > 0)
            Dispatcher.UIThread.Post(() => Hooks.Markers.Run(() => PlaceMarkers(client, add, s)));
    }

    /// <summary>Every marker in the player's GPS list, hidden ones and ones from earlier sessions included.</summary>
    private static List<Marker> PlayerMarkers(Session client)
    {
        try
        {
            var data = client.Get<IPerPlayerDataClient>();
            if (data.IsReplicated)
                return data.GetPerPlayerData<GPSMarkersData>(client.Get<ClientPlayersSessionComponent>().LocalPlayerIdentity)
                    .GPSMarkers.Select(m => new Marker(m.Name, m.Position)).ToList();
            Log.Write("GPS: the game hasn't loaded the marker list yet, so duplicates can't be checked.");
        }
        catch (Exception ex)
        {
            // Better a marker too many than ore that isn't marked at all.
            Log.Write($"GPS: couldn't read the marker list, so duplicates can't be checked: {ex.Message}");
        }
        return new List<Marker>();
    }

    /// <summary>UI thread, like the game's own GPS screen.</summary>
    private static void PlaceMarkers(Session client, List<Marker> markers, ScoutSettings s)
    {
        ScoutSettings.TryParseColor(s.ColorHex, out byte r, out byte g, out byte b);
        var color = new ColorSRGB(r, g, b, (byte)255);
        var cfg = Singleton<DefinitionManager>.Instance.GetConfiguration<GPSMarkersConfiguration>();
        foreach (var m in markers)
        {
            var p = new GPSMarkerParams(cfg.PlayerMadeMarkerType, m.Name, m.Position, cfg.DefaultIcon, color,
                $"Found by Mining Scout {DateTime.Now:HH:mm}");
            GPSMarkersData.AddMarker(client, p).SkipWait();
        }
    }
}
