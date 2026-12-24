using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Keen.VRage.Library.Mathematics;
using SE2Core;

namespace SE2MiningScout;

// What the drones were doing when the world was saved, so a load picks up where they were. Plain data: the missions
// and boards write and read their own parts (Save / Resume / Restore), the Game\ side adds which ship each one is.
//
// Kept in a file of its own beside the plugin's log, one per save and autosave slot - never in the game's save, so a
// world loaded without the plugin is untouched by it.

/// <summary>A point or direction as the missions file keeps it.</summary>
internal readonly record struct V3(double X, double Y, double Z)
{
    public static V3 Of(Vector3D v) => new(v.X, v.Y, v.Z);
    public Vector3D ToD() => new(X, Y, Z);
}

/// <summary>Which ship a mission belongs to. Ships get no id that survives a save, so it is found again by its name and
/// where it was when the world was saved: a loaded ship starts exactly there.</summary>
internal sealed class ShipRef
{
    public string Name { get; set; } = "";
    /// <summary>The grid's origin, world.</summary>
    public V3 Origin { get; set; }
    /// <summary>m/s, for how far it may have drifted by the time it is looked for.</summary>
    public double Speed { get; set; }
}

internal sealed class AsteroidSave
{
    public string Key { get; set; } = "";
    public V3 Center { get; set; }
    public double Radius { get; set; }
    public bool Measured { get; set; }

    public static AsteroidSave Of(AsteroidInfo a) => new() { Key = a.Key, Center = V3.Of(a.Center), Radius = a.Radius, Measured = a.Measured };
    public AsteroidInfo ToInfo() => new(Key, Center.ToD(), Radius, Measured);
}

// ---------------------------------------------------------------------- scouts

internal sealed class ScoutSave
{
    public int Number { get; set; }
    public ShipRef Ship { get; set; } = new();
    public ScoutPhase Phase { get; set; }
    public V3 Home { get; set; }
    public V3 HomeAhead { get; set; }
    public bool HomeChecked { get; set; }
    public V3? HomeGate { get; set; }
    public string? Target { get; set; }
    public bool NothingLeft { get; set; }
    public string Reason { get; set; } = "";
    public List<string> Surveyed { get; set; } = new();
    public List<string> Skipped { get; set; } = new();
    public int Markers { get; set; }
    public int AlreadyMarked { get; set; }
}

internal sealed class SurveyMemberSave
{
    public int Number { get; set; }
    public V3 Home { get; set; }
    public V3 Position { get; set; }
    public string? Claim { get; set; }
    public List<string> Tour { get; set; } = new();
}

internal sealed class SurveySave
{
    public List<AsteroidSave> Known { get; set; } = new();
    public List<string> Surveyed { get; set; } = new();
    public Dictionary<string, List<int>> Skipped { get; set; } = new();
    public List<V3> Homes { get; set; } = new();
    public List<SurveyMemberSave> Members { get; set; } = new();
}

internal sealed class ScoutsSave
{
    public SurveySave Board { get; set; } = new();
    public List<ScoutSave> Scouts { get; set; } = new();
}

// ---------------------------------------------------------------------- miners

internal sealed class JobSave
{
    public AsteroidSave Rock { get; set; } = new();
    public bool Prospect { get; set; }
    public List<string> Ores { get; set; } = new();
}

internal sealed class BoreSave
{
    public V3 Line { get; set; }
    public double From { get; set; }
    public double To { get; set; }
    public int Voxels { get; set; }
}

/// <summary>The body of ore being mined and where in it the drone is: only while it is at the rock.</summary>
internal sealed class DrillingSave
{
    public V3 Dir { get; set; }
    public V3 Centre { get; set; }
    public int Voxels { get; set; }
    public List<BoreSave> Bores { get; set; } = new();
    /// <summary>The ore it read, x/y/z one after the other, metres from <see cref="Centre"/>.</summary>
    public double[] Ore { get; set; } = Array.Empty<double>();
    public string BodyOres { get; set; } = "";
    public int Bore { get; set; }
    public bool Lined { get; set; }
    public V3 Nose { get; set; }
    public V3 Up { get; set; }
    public V3 ToolOffset { get; set; }
    public V3 Line { get; set; }
    public double GateZ { get; set; }
    public double StageZ { get; set; }
    public double TouchZ { get; set; }
    public double TargetZ { get; set; }
    public double DugZ { get; set; }
    public double RoomZ { get; set; }
    public double? RoomAt { get; set; }
    public double StuckZ { get; set; }
    public int HeldUp { get; set; }
    public int BlockedHoles { get; set; }
    public string After { get; set; } = "";
    public V3? NextLine { get; set; }
}

/// <summary>Where it docks, in the dock's own frame (the dock may be a ship that has moved).</summary>
internal sealed class DockSave
{
    public ShipRef Grid { get; set; } = new();
    public V3 Position { get; set; }
    public V3 Nose { get; set; }
    public V3 Up { get; set; }
    public V3 Out { get; set; }
}

internal sealed class MinerSave
{
    public int Number { get; set; }
    public ShipRef Ship { get; set; } = new();
    public MinerPhase Phase { get; set; }
    public int Trips { get; set; }
    public string Reason { get; set; } = "";
    public bool GoHome { get; set; }
    public bool Finishing { get; set; }
    public bool EverLeft { get; set; }
    public bool Carrying { get; set; }
    public bool HomeChecked { get; set; }
    public V3? HomeGate { get; set; }
    public double BackOff { get; set; }
    public bool BackOffKnown { get; set; }
    public bool HasDock { get; set; }
    public V3 StartPosition { get; set; }
    public V3 StartNose { get; set; }
    public V3 StartUp { get; set; }
    public List<string> Skipped { get; set; } = new();
    public List<V3> GaveUp { get; set; } = new();
    public JobSave? Job { get; set; }
    public V3? LastBody { get; set; }
    public int LastBodyVoxels { get; set; }
    public int DockTries { get; set; }
    public DrillingSave? Drilling { get; set; }
    public DockSave? Dock { get; set; }
    /// <summary>Where on the ship the connector it docks with is, grid local.</summary>
    public V3? HomeConnector { get; set; }
}

internal sealed class MinerBoardSave
{
    public List<AsteroidSave> Known { get; set; } = new();
    public Dictionary<string, int> Claims { get; set; } = new();
    public Dictionary<string, List<string>> Found { get; set; } = new();
    public List<string> Scanned { get; set; } = new();
    /// <summary>[asteroid, ore] pairs.</summary>
    public List<List<string>> Spent { get; set; } = new();
}

internal sealed class MinersSave
{
    public MinerBoardSave Board { get; set; } = new();
    public List<MinerSave> Miners { get; set; } = new();
}

// ---------------------------------------------------------------------- status cores

/// <summary>A Mining Scout Status Core that was set up to show on a display: its grid (found again by name and place),
/// the core's cell on it, and the display's.</summary>
internal sealed class StatusCoreSave
{
    public ShipRef Grid { get; set; } = new();
    public Cell Core { get; set; }
    public Cell Display { get; set; }
    public int Surface { get; set; }
    public StatusLook Look { get; set; } = new();
}

// ---------------------------------------------------------------------- the file

internal sealed class MissionFile
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;
    public string Save { get; set; } = "";
    /// <summary>The autosave slot, or null for the save itself.</summary>
    public string? Slot { get; set; }
    public DateTime SavedUtc { get; set; }
    public ScoutsSave? Scouts { get; set; }
    public MinersSave? Miners { get; set; }
    /// <summary>Status cores set up to show on a display (null in files from before there were any).</summary>
    public List<StatusCoreSave>? StatusCores { get; set; }

    public int Count() => (Scouts?.Scouts.Count ?? 0) + (Miners?.Miners.Count ?? 0) + (StatusCores?.Count ?? 0);

    public string Describe() => $"{Scouts?.Scouts.Count ?? 0} scout(s), {Miners?.Miners.Count ?? 0} mining drone(s)" +
                                (StatusCores is { Count: > 0 } cores ? $", {cores.Count} status core(s)" : "");
}

/// <summary>Reads and writes the missions files: %APPDATA%\SpaceEngineers2\MiningScout\Missions\&lt;save&gt;\main.json for a
/// save, &lt;slot&gt;.json for each of its autosaves.</summary>
internal static class MissionFiles
{
    private const int KeepPerSave = 30;

    private static readonly JsonSerializerOptions Json = new()
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,   // -Infinity: "not dug yet"
        Converters = { new JsonStringEnumConverter() },
        AllowTrailingCommas = true,
    };

    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SpaceEngineers2", "MiningScout", "Missions");

    public static string PathFor(string save, string? slot) => Path.Combine(Folder, Safe(save), slot == null ? "main.json" : Safe(slot) + ".json");

    /// <summary>Writes the file, or removes it if no drone was out: then a load of that save has nothing to pick up.</summary>
    public static void Write(string path, MissionFile file)
    {
        if (file.Count() == 0)
        {
            if (File.Exists(path))
                File.Delete(path);
            return;
        }
        string dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        string temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(file, Json));
        File.Move(temp, path, overwrite: true);
        Prune(dir);
    }

    /// <returns>Null if there is none, or it can't be used (logged).</returns>
    public static MissionFile? Read(string path)
    {
        if (!File.Exists(path))
            return null;
        try
        {
            var file = JsonSerializer.Deserialize<MissionFile>(File.ReadAllText(path), Json);
            if (file?.Version != MissionFile.CurrentVersion)
            {
                Log.Write($"{path}: version {file?.Version} - this plugin reads version {MissionFile.CurrentVersion}; not picking those missions up.");
                return null;
            }
            return file;
        }
        catch (Exception ex)
        {
            Log.Write($"{path} unreadable, not picking those missions up: {ex.Message}");
            return null;
        }
    }

    /// <summary>The game drops old autosave slots; the files for them go too, the save's own excepted.</summary>
    private static void Prune(string dir)
    {
        var old = new DirectoryInfo(dir).GetFiles("*.json")
            .Where(f => !f.Name.Equals("main.json", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Skip(KeepPerSave);
        foreach (var f in old)
        {
            try { f.Delete(); }
            catch (Exception ex) { Log.Write($"Couldn't remove old missions file {f.Name}: {ex.Message}"); }
        }
    }

    /// <summary>A folder or file name for a save's name: readable, and unique however the name is spelt.</summary>
    private static string Safe(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        var clean = new StringBuilder(name.Length);
        foreach (char c in name.Trim())
            clean.Append(bad.Contains(c) ? '_' : c);
        string text = clean.Length > 60 ? clean.ToString(0, 60) : clean.ToString();
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)), 0, 4).ToLowerInvariant();
        return $"{text}-{hash}";
    }
}
