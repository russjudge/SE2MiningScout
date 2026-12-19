using System.Text.Json;
using SE2Core;

namespace SE2MiningScout;

/// <summary>
/// The scout block's parameters. One set for the prototype (single player, one scout at a time),
/// kept in scout-settings.json next to the plugin DLL so it survives restarts and can be tuned by hand.
/// Immutable: readers on any thread take <see cref="ScoutSettingsStore.Current"/>; the UI swaps in a new one.
/// </summary>
internal sealed record ScoutSettings
{
    /// <summary>Asteroids whose centre is within this distance of the start point are surveyed.
    /// The game streams asteroids to the client out to roughly 11 km, so more than ~10 km finds nothing extra.</summary>
    public double RangeMeters { get; init; } = 3000;

    /// <summary>GPS marker names are "{Prefix} {Ore}".</summary>
    public string Prefix { get; init; } = "Scout";

    /// <summary>GPS marker colour, #RRGGBB.</summary>
    public string ColorHex { get; init; } = "#FFB000";

    /// <summary>Head home when hydrogen (or, with no tanks, battery) falls below this percentage.</summary>
    public double ReturnFuelPercent { get; init; } = 25;

    /// <summary>Head home as soon as any block loses integrity or is destroyed.</summary>
    public bool ReturnOnDamage { get; init; } = true;

    /// <summary>Top speed while travelling, m/s.</summary>
    public double CruiseSpeed { get; init; } = 40;

    public const double MinRange = 200, MaxRange = 10000;
    public const double MinCruise = 5, MaxCruise = 100;

    public ScoutSettings Sanitized() => this with
    {
        RangeMeters = Math.Clamp(double.IsFinite(RangeMeters) ? RangeMeters : 3000, MinRange, MaxRange),
        Prefix = string.IsNullOrWhiteSpace(Prefix) ? "Scout" : Prefix.Trim()[..Math.Min(Prefix.Trim().Length, 32)],
        ColorHex = TryParseColor(ColorHex, out _, out _, out _) ? ColorHex.Trim().ToUpperInvariant() : "#FFB000",
        ReturnFuelPercent = Math.Clamp(double.IsFinite(ReturnFuelPercent) ? ReturnFuelPercent : 25, 0, 95),
        CruiseSpeed = Math.Clamp(double.IsFinite(CruiseSpeed) ? CruiseSpeed : 40, MinCruise, MaxCruise),
    };

    /// <summary>Parses "#RRGGBB" or "RRGGBB".</summary>
    public static bool TryParseColor(string? hex, out byte r, out byte g, out byte b)
    {
        r = g = b = 0;
        if (hex == null)
            return false;
        string s = hex.Trim().TrimStart('#');
        if (s.Length != 6 || !int.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out int v))
            return false;
        r = (byte)(v >> 16);
        g = (byte)(v >> 8);
        b = (byte)v;
        return true;
    }
}

internal static class ScoutSettingsStore
{
    private static readonly object Gate = new();
    private static volatile ScoutSettings? _current;

    private static string FilePath =>
        Path.Combine(Path.GetDirectoryName(typeof(ScoutSettingsStore).Assembly.Location) ?? AppContext.BaseDirectory, "scout-settings.json");

    public static ScoutSettings Current
    {
        get
        {
            var s = _current;
            if (s != null)
                return s;
            lock (Gate)
                return _current ??= Load();
        }
    }

    public static void Save(ScoutSettings settings)
    {
        settings = settings.Sanitized();
        lock (Gate)
        {
            _current = settings;
            try
            {
                File.WriteAllText(FilePath, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex)
            {
                Log.Write($"Settings not saved ({ex.Message}); they last until the game closes.");
            }
        }
        Log.Write($"Settings: range {settings.RangeMeters:0} m, prefix \"{settings.Prefix}\", colour {settings.ColorHex}, " +
                  $"fuel return {settings.ReturnFuelPercent:0}%, damage return {settings.ReturnOnDamage}, cruise {settings.CruiseSpeed:0} m/s");
    }

    private static ScoutSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var s = JsonSerializer.Deserialize<ScoutSettings>(File.ReadAllText(FilePath),
                    new JsonSerializerOptions { AllowTrailingCommas = true, ReadCommentHandling = JsonCommentHandling.Skip });
                if (s != null)
                    return s.Sanitized();
            }
        }
        catch (Exception ex)
        {
            Log.Write($"scout-settings.json unreadable, using defaults: {ex.Message}");
        }
        return new ScoutSettings();
    }
}
