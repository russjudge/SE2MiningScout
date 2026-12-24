using System.Collections.Concurrent;
using System.Reflection;
using Avalonia.Threading;
using Keen.Game2.Client.GameSystems.GPS;
using Keen.Game2.Client.UI.MapScreen;
using Keen.Game2.Simulation.GameSystems.GPS;
using Keen.VRage.Core.Render;
using Keen.VRage.Library.Definitions;
using Keen.VRage.Library.Filesystem;
using Keen.VRage.Library.Filesystem.StorageManagers;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Utils;
using SE2Core;

namespace SE2MiningScout.Game;

/// <summary>
/// The icon of the scouts' GPS markers. They carry the game's own icon for a marker the player places (the pin in a
/// hexagon), so a save holds nothing but the game's own icon: without the plugin they look like any marker the player
/// made, and they can be copied and pasted like one.
/// The game draws a marker's icon as it is (only its name, distance and off-screen arrow take the marker's colour), so
/// while the plugin runs the icon of a scout's marker is swapped, as it is drawn on the HUD and in the GPS list, for a
/// copy of it in the marker's colour (<see cref="MarkerTint"/>). The copies are made on this PC from the game's own icon
/// - nothing of the game's is shipped - and kept in %APPDATA%\SpaceEngineers2\MiningScout\MarkerIcons.
/// Markers made by earlier builds carry the game's mission icon instead: they are given the player's one.
/// </summary>
internal static class MarkerIcons
{
    /// <summary>How a marker made by a scout starts its description: how they are told from the player's own.</summary>
    public const string Note = "Found by Mining Scout";

    private const double EverySeconds = 3;
    /// <summary>The copy's file name; it takes the extension of the game's icon file (the game's are DDS data in a .png).</summary>
    private const string FileStem = "ScoutMarker";
    private const int MaxTries = 3;

    private static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SpaceEngineers2", "MiningScout", "MarkerIcons");

    /// <summary>What the drawing swaps: the game's player-marker icon, and our copy of it for each colour that has one.
    /// Replaced whole, never changed: the drawing reads it on another thread.</summary>
    private sealed record Swap(ResourceHandle<TextureAsset> Stock, Dictionary<uint, ResourceHandle<TextureAsset>> ByColour);

    private static volatile Swap? _swap;

    /// <summary>Icons made on a worker thread (the file written, or null and why not), waiting to be registered on the engine thread.</summary>
    private static readonly ConcurrentQueue<(uint Colour, string? File, string Why)> Made = new();

    // Engine thread only.
    private static readonly HashSet<uint> Asked = new();
    private static readonly Dictionary<uint, int> Failures = new();
    private static readonly Dictionary<uint, string> Files = new();
    private static double _next;
    private static bool _noStockLogged, _drawnLogged;

    /// <summary>Set by the drawing the first time it shows one of our icons: proof in the log that the swap works.</summary>
    private static volatile bool _drawn;

    private static readonly object StockGate = new();
    private static byte[]? _stock;

    private static MethodBase? _fileHandle;
    private static PropertyInfo? _nativeFiles;

    public static void Declare(Feature f)
    {
        f.Prefix(typeof(GPSMarkerHelpers), "DrawIcon", typeof(MarkerIcons), nameof(DrawIconPrefix));
        f.Postfix(typeof(GPSMarkerViewModel), "get_Icon", typeof(MarkerIcons), nameof(ListIconPostfix));
        _fileHandle = f.NeedMethod(typeof(FileHandle), "CreateNormalizedFileHandle", new[] { typeof(RootPath), typeof(string) });
        _nativeFiles = f.NeedProperty("Keen.VRage.Library.Filesystem.NativeFileSystem", "Instance");
    }

    /// <summary>The HUD, every frame, for each marker on screen.</summary>
    private static void DrawIconPrefix(ColorSRGB color, ref ResourceHandle<TextureAsset> icon) => icon = Recoloured(color, icon);

    /// <summary>The GPS list in the map screen.</summary>
    private static void ListIconPostfix(GPSMarkerViewModel __instance, ref ResourceHandle<TextureAsset> __result) =>
        __result = Recoloured(__instance.GPSMarker.Color, __result);

    private static ResourceHandle<TextureAsset> Recoloured(ColorSRGB color, ResourceHandle<TextureAsset> icon)
    {
        var s = _swap;
        if (s == null || icon != s.Stock || !s.ByColour.TryGetValue(Key(color), out var mine))
            return icon;
        if (!_drawn)
            _drawn = true;
        return mine;
    }

    private static uint Key(ColorSRGB c) => (uint)(c.R << 16 | c.G << 8 | c.B);

    /// <summary>Saves refer to nothing of ours, so these only need to stay the same while the game runs.</summary>
    private static Guid GuidOf(uint colour) => new($"5c0d7a10-3e52-4b6f-9a42-000000{colour:x6}");

    /// <summary>Client tick (engine thread); does its work every few seconds.</summary>
    public static void Tick(Keen.VRage.Core.Game.Systems.Session client)
    {
        double now = ServerScout.Now;
        if (now < _next)
            return;
        _next = now + EverySeconds;
        var data = ClientScout.MarkerData(client);
        if (data == null)
            return;
        var cfg = Singleton<DefinitionManager>.Instance.GetConfiguration<GPSMarkersConfiguration>();
        List<GPSMarker> ours;
        try
        {
            ours = ClientScout.AllMarkers(data).Where(m => m.Description?.StartsWith(Note, StringComparison.Ordinal) == true).ToList();
        }
        catch (InvalidOperationException)
        {
            // The list changed while it was read (a marker just added on the UI thread, or by the server): next time.
            return;
        }
        if (_drawn && !_drawnLogged)
        {
            _drawnLogged = true;
            Log.Write("GPS: the HUD has drawn a scout's marker with its icon in the marker's colour.");
        }

        var old = ours.Where(m => m.Icon == cfg.DefaultIcon && m.Icon != cfg.PlayerCreatedMarkerIcon).ToList();
        if (old.Count > 0)
            Dispatcher.UIThread.Post(() => Hooks.Markers.Run(() => GivePlayerIcon(old, cfg)));

        Hooks.MarkerColour.Run(() => Colour(cfg, ours));
    }

    /// <summary>UI thread, as the game's own GPS screen changes a marker.</summary>
    private static void GivePlayerIcon(List<GPSMarker> markers, GPSMarkersConfiguration cfg)
    {
        int changed = 0;
        foreach (var m in markers)
        {
            if (m.Icon != cfg.DefaultIcon)
                continue;
            m.Icon = cfg.PlayerCreatedMarkerIcon;
            changed++;
        }
        if (changed > 0)
            Log.Write($"GPS: {changed} marker(s) the scouts made earlier had the game's mission icon: given the icon of a marker you place yourself.");
    }

    private static void Colour(GPSMarkersConfiguration cfg, List<GPSMarker> ours)
    {
        while (Made.TryDequeue(out var made))
            Publish(cfg.PlayerCreatedMarkerIcon, made);
        KeepRegistered();

        var wanted = new HashSet<uint>(ours.Select(m => Key(m.Color)));
        if (ScoutSettings.TryParseColor(ScoutSettingsStore.Current.ColorHex, out byte r, out byte g, out byte b))
            wanted.Add((uint)(r << 16 | g << 8 | b));
        foreach (uint colour in wanted)
            if (!Asked.Contains(colour) && Start(cfg.PlayerCreatedMarkerIcon, colour))
                Asked.Add(colour);
    }

    /// <summary>Starts making the icon in this colour on a worker thread. False if the game's icon can't be found.</summary>
    private static bool Start(ResourceHandle<TextureAsset> stock, uint colour)
    {
        if (!Singleton<FileSystem>.Instance.ContentCache.TryTranslateResourceHandle(stock, out FileHandle source))
        {
            if (!_noStockLogged)
                Log.Write("GPS: the game's icon for a marker you place yourself isn't in its files: the scouts' markers keep it uncoloured.");
            _noStockLogged = true;
            return false;
        }
        Task.Run(() =>
        {
            try
            {
                Made.Enqueue(Make(source, colour));
            }
            catch (Exception ex)
            {
                Made.Enqueue((colour, null, $"{ex.GetType().Name}: {ex.Message}"));
            }
        });
        return true;
    }

    /// <summary>Worker thread: the recoloured copy, written to its own folder.</summary>
    private static (uint Colour, string? File, string Why) Make(FileHandle source, uint colour)
    {
        byte[] stock;
        lock (StockGate)
        {
            if (_stock == null)
            {
                using var input = source.OpenRead();
                using var bytes = new MemoryStream();
                input.CopyTo(bytes);
                _stock = bytes.ToArray();
                Log.Write($"GPS: read the game's icon for a marker you place yourself ({source}, {_stock.Length} bytes) to colour the scouts' markers.");
            }
            stock = _stock;
        }
        var icon = MarkerTint.Recolour(stock, (byte)(colour >> 16), (byte)(colour >> 8), (byte)colour, out string why);
        if (icon == null)
            return (colour, null, $"the game's marker icon ({source}) can't be recoloured: {why}");
        string folder = Path.Combine(Root, colour.ToString("X6"));
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, FileStem + Path.GetExtension(source.Path));
        File.WriteAllBytes(file, icon);
        return (colour, file, "");
    }

    /// <summary>Engine thread: makes a finished icon readable through the game's file system, then lets the drawing use it.</summary>
    private static void Publish(ResourceHandle<TextureAsset> stock, (uint Colour, string? File, string Why) made)
    {
        if (made.File == null)
        {
            int failed = Failures[made.Colour] = Failures.GetValueOrDefault(made.Colour) + 1;
            bool again = failed < MaxTries;
            if (again)
                Asked.Remove(made.Colour);
            Log.Write($"GPS: no #{made.Colour:X6} marker icon - {made.Why}. " +
                      (again ? "Trying again in a moment." : "Markers in that colour keep the game's own icon."));
            return;
        }
        Files[made.Colour] = made.File;
        Register(made.Colour, made.File);
        var map = _swap is { } old ? new Dictionary<uint, ResourceHandle<TextureAsset>>(old.ByColour) : new();
        var guid = GuidOf(made.Colour);
        map[made.Colour] = new ResourceHandle<TextureAsset>(in guid);
        _swap = new Swap(stock, map);
        Log.Write($"GPS: marker icon in #{made.Colour:X6} ready ({made.File}): the scouts' markers in that colour show it.");
    }

    /// <summary>Loading a world can reset what the game's file system knows: put ours back if they are gone.</summary>
    private static void KeepRegistered()
    {
        foreach (var (colour, file) in Files)
            Register(colour, file);
    }

    private static void Register(uint colour, string file)
    {
        var guid = GuidOf(colour);
        var handle = new ResourceHandle(in guid);
        var cache = Singleton<FileSystem>.Instance.ContentCache;
        if (cache.TryTranslateResourceHandle(handle, out _))
            return;
        string mount = $"se2miningscout-marker-{colour:x6}", name = Path.GetFileName(file);
        var content = ContentStorageManager.Instance;
        if (!content.FileExists(Path.Combine(mount, name)))
            content.MountPath(mount, new LocalFileReader(Path.GetDirectoryName(file)!, (IFileReader)_nativeFiles!.GetValue(null)!), ignoreCaches: true);
        cache.SetMapping(handle, (FileHandle)_fileHandle!.Invoke(null, new object[] { RootPath.Content, Path.Combine(mount, name) })!);
    }
}
