using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Filesystem.StorageManagers;
using Keen.VRage.Library.Mathematics;
using SE2Core;

namespace SE2MiningScout.Game;

/// <summary>
/// Keeps what the scouts and mining drones were doing with each save, and gives it back when that save is loaded.
///
/// Saving: every save - by hand, autosave, on the way out - captures the world in one go on the server's thread
/// (WorldSessionComponent.SaveSessionStateToContainerAsync, hooked at its CaptureSessionComponentsSnapshot). Right then,
/// before anything moves on, the missions are taken as they are (<see cref="Capturing"/>), so they fit the ships in the
/// save exactly. Should that ever not happen, the save keeps the last server tick's snapshot, at most a second or two older. When the save is written
/// and has its name - an autosave gets its slot only at the end - they go into a file under that name
/// (<see cref="Saved"/>, see <see cref="MissionFiles"/>). The game's save itself is never touched.
///
/// Loading: when a save has been loaded (<see cref="Loaded"/>) its file is read, and the server ticks of the scouts and
/// the miners each take their part (<see cref="TakeScouts"/>, <see cref="TakeMiners"/>), find the ships again by name
/// and place (<see cref="SavedShips"/>) and carry on.
/// </summary>
internal static class MissionSaves
{
    private const double FreshSeconds = 120;     // a load's missions are for the world that starts running within this long
    private const double SnapshotSeconds = 1;

    private static readonly object Gate = new();
    private static MissionFile? _captured;       // taken as the world was captured, waiting for the save's name
    private static MissionFile? _lastTick;       // the fallback: taken on the server tick, at most a second ago; null = nobody out
    private static MissionFile? _loaded;         // from the save just loaded, until the drones have taken their parts
    private static double _loadedAt, _nextSnapshot;
    private static bool _fallbackLogged;

    // ------------------------------------------------------------------ saving

    /// <summary>The game is about to capture the world for a save. On the server's own thread (checked) nothing of ours
    /// moves meanwhile: take the missions as they are now.</summary>
    public static void Capturing()
    {
        try
        {
            var server = Sessions.Server;
            if (server == null)
                return;
            MissionFile? file;
            bool now = server.Scene.IsCurrentThreadDCS();
            if (now)
                file = Build();
            else
            {
                // A copy: the tick may swap the last one meanwhile, and this one gets the save's name written into it.
                lock (Gate)
                    file = _lastTick is { } last ? new MissionFile { Scouts = last.Scouts, Miners = last.Miners, StatusCores = last.StatusCores } : null;
                if (!_fallbackLogged)
                {
                    _fallbackLogged = true;
                    Log.Write("The world is being saved from another thread than the server's: missions are taken from the last server tick, up to a second old.");
                }
            }
            file ??= new MissionFile();
            file.SavedUtc = DateTime.UtcNow;
            lock (Gate)
                _captured = file;
            Log.Write($"World being saved: {file.Describe()} out{(now ? "" : " (as of the last tick)")}.");
        }
        catch (Exception ex)
        {
            Log.Write($"Couldn't take the missions for this save: {ex}");
            lock (Gate)
                _captured = null;
        }
    }

    /// <summary>The save is written: keep the missions under its name, and its autosave slot if it is one.</summary>
    public static void Saved(ContainerId containerId, BackupId? backupId)
    {
        MissionFile? file;
        bool late = false;
        lock (Gate)
        {
            file = _captured;
            _captured = null;
            if (file == null && _lastTick is { } last)
            {
                // Not taken as the world was captured: the last server tick's snapshot is only a moment older, and far
                // better than leaving the drones stranded. A copy, as in Capturing.
                file = new MissionFile { Scouts = last.Scouts, Miners = last.Miners, StatusCores = last.StatusCores, SavedUtc = DateTime.UtcNow };
                late = true;
            }
        }
        string? save = containerId.ToString();
        if (string.IsNullOrEmpty(save))
        {
            Log.Write("A save was written without a name: no missions kept with it.");
            return;
        }
        string where = Where(save, backupId?.Id);
        try
        {
            if (file == null)
            {
                // Nothing taken for this one and nobody out on the last tick: an older record of the same save would no
                // longer fit its ships, so it goes.
                file = new MissionFile();
            }
            else if (late)
                Log.Write($"Saved {where} without the missions being taken as the world was captured: kept as of the last server tick.");
            file.Save = save;
            file.Slot = backupId?.Id;
            string path = MissionFiles.PathFor(save, file.Slot);
            MissionFiles.Write(path, file);
            Log.Write(file.Count() > 0 ? $"Saved {where}: {file.Describe()} kept in {path}." : $"Saved {where}: no drone out, nothing to keep.");
        }
        catch (Exception ex)
        {
            Log.Write($"Couldn't keep the missions with {where}: {ex}");
            ScoutBus.Tell($"Mining Scout couldn't keep the drones' missions with this save: {ex.Message}");
        }
    }

    /// <summary>Server tick: the fallback in case a save doesn't capture on the server's thread. Once a second, only
    /// while drones are out.</summary>
    public static void Tick(double now)
    {
        if (now < _nextSnapshot)
            return;
        _nextSnapshot = now + SnapshotSeconds;
        var file = ServerScout.Busy || ServerMiner.Busy || StatusCores.Busy ? Build() : null;
        lock (Gate)
            _lastTick = file;
    }

    private static MissionFile Build() => new() { Scouts = ServerScout.Save(), Miners = ServerMiner.Save(), StatusCores = StatusCores.Save() };

    // ------------------------------------------------------------------ loading

    /// <summary>A save has been loaded: read the missions kept with it, for the drones to take once the world runs.</summary>
    public static void Loaded(ContainerId containerId, BackupId? backupId)
    {
        string? save = containerId.ToString();
        string where = Where(save ?? "", backupId?.Id);
        MissionFile? file = null;
        try
        {
            if (!string.IsNullOrEmpty(save))
                file = MissionFiles.Read(MissionFiles.PathFor(save, backupId?.Id));
        }
        catch (Exception ex)
        {
            Log.Write($"Couldn't read the missions kept with {where}: {ex.Message}");
        }
        lock (Gate)
        {
            _loaded = file;
            _loadedAt = ServerScout.Now;
        }
        Log.Write(file == null ? $"Loaded {where}: no missions kept with it."
            : $"Loaded {where}: {file.Describe()} to pick up, kept {file.SavedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}.");
    }

    /// <summary>The scouts' part of the save just loaded, once.</summary>
    /// <param name="enteredAt">When the asking tick's world started running (<see cref="ServerScout.Now"/>).</param>
    public static ScoutsSave? TakeScouts(double enteredAt)
    {
        lock (Gate)
        {
            if (!Fresh(enteredAt))
                return null;
            var part = _loaded!.Scouts;
            _loaded.Scouts = null;
            return part;
        }
    }

    /// <summary>The miners' part of the save just loaded, once.</summary>
    /// <param name="enteredAt">When the asking tick's world started running (<see cref="ServerScout.Now"/>).</param>
    public static MinersSave? TakeMiners(double enteredAt)
    {
        lock (Gate)
        {
            if (!Fresh(enteredAt))
                return null;
            var part = _loaded!.Miners;
            _loaded.Miners = null;
            return part;
        }
    }

    /// <summary>The status cores' part of the save just loaded, once.</summary>
    /// <param name="enteredAt">When the asking tick's world started running (<see cref="ServerScout.Now"/>).</param>
    public static List<StatusCoreSave>? TakeStatusCores(double enteredAt)
    {
        lock (Gate)
        {
            if (!Fresh(enteredAt))
                return null;
            var part = _loaded!.StatusCores;
            _loaded.StatusCores = null;
            return part;
        }
    }

    /// <summary>Loaded a short while ago, and asked for by a world that has just started running - not by the one being
    /// left, which may still tick while the next loads.</summary>
    private static bool Fresh(double enteredAt)
    {
        double now = ServerScout.Now;
        return _loaded != null && now - _loadedAt < FreshSeconds && now - enteredAt < FreshSeconds;
    }

    private static string Where(string save, string? slot) => slot == null ? $"\"{save}\"" : $"\"{save}\" (autosave {slot})";
}

/// <summary>Finds the ships of a save again.</summary>
internal static class SavedShips
{
    private const double Slack = 10;           // m
    private const double DriftSeconds = 20;    // how long it may have flown on at the speed it had

    /// <summary>The grid a saved ship stands for: one with that name, nearest to where it was when the world was saved,
    /// and no further from there than it could have drifted since.</summary>
    /// <param name="taken">Ships that are somebody else's already.</param>
    public static (Entity Entity, CubeGridComponent Grid)? Find(Session server, ShipRef saved, IReadOnlySet<Entity> taken)
    {
        Vector3D at = saved.Origin.ToD();
        double reach = Slack + saved.Speed * DriftSeconds;
        (Entity, CubeGridComponent)? best = null;
        foreach (var (entity, grid) in ServerScout.Ships(server))
        {
            if (taken.Contains(entity) || grid.DisplayName.ToString() != saved.Name)
                continue;
            double d = Vector3D.Distance(entity.Data.GetWorldTransform().Position, at);
            if (d < reach)
                (reach, best) = (d, (entity, grid));
        }
        return best;
    }
}
