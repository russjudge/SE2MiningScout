using System.Collections.Immutable;
using System.Text.Json;
using SE2Core;

namespace SE2MiningScout;

/// <summary>
/// What one mining drone is to do. Each ship has its own, kept by the ship's name in miner-settings.json next
/// to the plugin DLL (two ships with the same name share one). Range, cruise speed, fuel and damage rules and
/// the marker prefix and colour are the scouts' settings: <see cref="ScoutSettings"/>.
/// </summary>
internal sealed record MinerSettings
{
    /// <summary>The ores to mine, as scans name them ("Iron"). None: it waits.</summary>
    public IReadOnlyList<string> Ores { get; init; } = Array.Empty<string>();

    /// <summary>Head home when the ore space is this full, percent.</summary>
    public double FullPercent { get; init; } = 90;

    public const double MinFull = 20, MaxFull = 98;

    public static readonly MinerSettings Default = new();

    public bool Wants(string ore) => Ores.Contains(ore, StringComparer.OrdinalIgnoreCase);

    public MinerSettings Sanitized() => this with
    {
        Ores = (Ores ?? Array.Empty<string>()).Where(o => !string.IsNullOrWhiteSpace(o)).Select(o => o.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(o => o, StringComparer.OrdinalIgnoreCase).ToArray(),
        FullPercent = Math.Clamp(double.IsFinite(FullPercent) ? FullPercent : 90, MinFull, MaxFull),
    };
}

/// <summary>Immutable snapshot swapped atomically: any thread reads, the UI thread saves.</summary>
internal static class MinerSettingsStore
{
    private static readonly object Gate = new();
    private static volatile ImmutableDictionary<string, MinerSettings>? _all;

    private static string FilePath =>
        Path.Combine(Path.GetDirectoryName(typeof(MinerSettingsStore).Assembly.Location) ?? AppContext.BaseDirectory, "miner-settings.json");

    private static ImmutableDictionary<string, MinerSettings> All
    {
        get
        {
            var all = _all;
            if (all != null)
                return all;
            lock (Gate)
                return _all ??= Load();
        }
    }

    public static MinerSettings For(string shipName) => All.TryGetValue(shipName, out var s) ? s : MinerSettings.Default;

    public static void Save(string shipName, MinerSettings settings)
    {
        settings = settings.Sanitized();
        lock (Gate)
        {
            var all = All.SetItem(shipName, settings);
            _all = all;
            try
            {
                File.WriteAllText(FilePath, JsonSerializer.Serialize(all, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex)
            {
                Log.Write($"Miner settings not saved ({ex.Message}); they last until the game closes.");
            }
        }
        Log.Write($"Miner \"{shipName}\": ores [{string.Join(", ", settings.Ores)}], return at {settings.FullPercent:0}% full.");
    }

    private static ImmutableDictionary<string, MinerSettings> Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var read = JsonSerializer.Deserialize<Dictionary<string, MinerSettings>>(File.ReadAllText(FilePath),
                    new JsonSerializerOptions { AllowTrailingCommas = true, ReadCommentHandling = JsonCommentHandling.Skip });
                if (read != null)
                    return read.Where(p => p.Value != null).ToImmutableDictionary(p => p.Key, p => p.Value.Sanitized());
            }
        }
        catch (Exception ex)
        {
            Log.Write($"miner-settings.json unreadable, starting with no ores chosen: {ex.Message}");
        }
        return ImmutableDictionary<string, MinerSettings>.Empty;
    }
}
