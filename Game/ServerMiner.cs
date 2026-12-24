using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using SE2Core;

namespace SE2MiningScout.Game;

/// <summary>
/// Server scene tick, after the scouts': keeps the list of mining drones, puts ships to work, gives each its turn
/// every tick, hands them the scans they asked for, and publishes what they are doing. The work itself is in
/// <see cref="MinerShip"/>; which miner goes to which asteroid is in <see cref="MinerBoard"/>.
/// </summary>
internal static class ServerMiner
{
    private const double PublishSeconds = 0.1;
    private const double SettleSeconds = 2;   // after a world loads, until its ships are looked over
    private const double ResumeSeconds = 15;  // after that, how long the ships of miners kept with the save are looked for

    /// <summary>Miners by number, the ones that have stopped included until they start again.</summary>
    private static readonly SortedDictionary<int, MinerShip> Miners = new();
    private static MinerBoard _board = new();
    private static Session? _session;
    private static double _nextPublish, _lookOverAt, _nextNames;
    private static bool _lookedOver;
    /// <summary>Miners kept with the save just loaded whose ships haven't been found (or couldn't work) yet.</summary>
    private static readonly List<MinerSave> ToResume = new();
    private static double _resumeUntil, _nextResumeTry;

    /// <summary>The miners that are at work, for the scouts and each other to keep clear of.</summary>
    public static IEnumerable<IDrone> Flying => Miners.Values.Where(m => m.Flying);

    /// <summary>The ship of the miner with this number, at work or stopped (server thread).</summary>
    public static Entity? ShipOf(int number) => Miners.TryGetValue(number, out var m) ? m.Entity : null;

    /// <summary>Miners at work, or about to be picked up from a save: there is something to keep with a save.</summary>
    public static bool Busy => ToResume.Count > 0 || Miners.Values.Any(m => m.Flying);

    /// <summary>The board and every miner at work, for the missions file; null if none is. Server thread only.</summary>
    public static MinersSave? Save()
    {
        var working = Miners.Values.Where(m => m.Flying).ToList();
        if (working.Count == 0 && ToResume.Count == 0)
            return null;
        // Ones still waiting to be picked up go in as they were, so saving straight after a load loses nobody.
        var saved = new List<MinerSave>();
        foreach (var m in working)
        {
            // One that can't be written (its dock or connector half gone) mustn't cost the others theirs.
            try { saved.Add(m.Save()); }
            catch (Exception ex) { Log.Write($"Miner {m.Number - Drones.FirstMiner + 1}: couldn't keep its work with the save: {ex.Message}"); }
        }
        return new MinersSave { Board = _board.Save(), Miners = saved.Concat(ToResume).ToList() };
    }

    /// <summary>The world is gone or the game is quitting: frees what the drones hold outside the world, only that.</summary>
    public static void DropProbes()
    {
        foreach (var s in Miners.Values.ToList())
            s.DropProbe();
    }

    /// <summary>Never throws: whatever goes wrong, no ship may be left flying on its last input.</summary>
    public static void Tick(Session server)
    {
        double now = ServerScout.Now;
        if (!ReferenceEquals(server, _session))
            Enter(server, now);
        try
        {
            TickAll(server, now);
        }
        catch (Exception ex)
        {
            Log.Write($"Miners failed, releasing all ships: {ex}");
            foreach (var m in Miners.Values.Where(m => m.Flying).ToList())
                End(m, $"error: {ex.Message}");
            Miners.Clear();
            _board = new MinerBoard();
            ScoutBus.Miners = MinerFleet.None;
            ScoutBus.Tell($"All mining drones stopped after an error: {ex.Message}");
        }
    }

    /// <summary>Another world: the miners of the last one are gone with it.</summary>
    private static void Enter(Session server, double now)
    {
        _session = server;
        foreach (var m in Miners.Values.Where(m => m.Flying).ToList())
            End(m, "world unloaded", worldGone: true);
        Miners.Clear();
        ToResume.Clear();
        _board = new MinerBoard();
        ScoutBus.Miners = MinerFleet.None;
        ScoutBus.OreNames = Array.Empty<string>();
        _lookedOver = false;
        _lookOverAt = now + SettleSeconds;
        _nextNames = 0;
    }

    /// <summary>After a load: the miners that were at work when it was saved, back at it - in the middle of a hole too.
    /// Once the world has settled, each one's ship is looked for (by name and place) until it is found or
    /// <see cref="ResumeSeconds"/> are up.</summary>
    private static void PickUp(Session server, double now)
    {
        if (MissionSaves.TakeMiners(_lookOverAt - SettleSeconds) is { Miners.Count: > 0 } saved)
        {
            if (Miners.Values.Any(m => m.Flying))
            {
                // Started by hand before the save's missions came in: those stay, the save's are dropped.
                Log.Write($"Not picking up the {saved.Miners.Count} miner(s) from the save: miners were started in the meantime.");
                return;
            }
            _board = new MinerBoard();
            _board.Restore(saved.Board);
            Miners.Clear();
            ToResume.Clear();
            ToResume.AddRange(saved.Miners.OrderBy(m => m.Number));
            _resumeUntil = Math.Max(now, _lookOverAt) + ResumeSeconds;
            Log.Write($"Picking up {saved.Miners.Count} miner(s) from the save: " +
                      string.Join(", ", saved.Miners.Select(m => $"{m.Number - Drones.FirstMiner + 1} \"{m.Ship.Name}\" {m.Phase}")) + ".");
        }
        if (ToResume.Count == 0 || now < _lookOverAt || now < _nextResumeTry)
            return;
        _nextResumeTry = now + 0.5;
        bool last = now >= _resumeUntil;
        var taken = Miners.Values.Where(m => m.Flying).Select(m => m.Entity).Concat(ServerScout.Flying.Select(s => s.Entity)).ToHashSet();
        var failed = new List<string>();
        int resumed = 0;
        foreach (var save in ToResume.ToList())
        {
            string? why;
            bool giveUp = last;
            try
            {
                if (SavedShips.Find(server, save.Ship, taken) is not (var entity, var grid))
                    why = $"there is no ship called \"{save.Ship.Name}\" where it was";
                else
                {
                    var others = ServerScout.Flying.Concat(Flying).ToList();
                    if (MinerShip.Launch(server, entity, grid, grid.DisplayName.ToString(), save.Number, _board, others, now, out why, save) is { } miner)
                    {
                        Miners[save.Number] = miner;
                        ToResume.Remove(save);
                        taken.Add(entity);
                        resumed++;
                        continue;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Write($"Picking up miner {save.Number - Drones.FirstMiner + 1} \"{save.Ship.Name}\" failed: {ex}");
                why = $"error: {ex.Message}";
                giveUp = true;
            }
            if (!giveUp)
                continue;
            ToResume.Remove(save);
            _board.Release(save.Number);   // its asteroid is free for the others
            Log.Write($"Miner {save.Number - Drones.FirstMiner + 1} \"{save.Ship.Name}\" not picked up: {why}.");
            failed.Add($"{save.Ship.Name}: {why}");
        }
        if (resumed > 0 || failed.Count > 0)
            Publish();
        if (failed.Count > 0)
            ScoutBus.Tell(string.Join("\n", failed.Prepend($"{failed.Count} mining drone(s) couldn't pick up their work from the save:")));
    }

    private static void End(MinerShip m, string reason, bool worldGone = false)
    {
        try { m.End(reason, worldGone); }
        catch (Exception ex) { Log.Write($"Miner {m.Number}: {ex.Message}"); }
    }

    private static void TickAll(Session server, double now)
    {
        PickUp(server, now);   // before the leftovers are let go of: the ones it picks up aren't leftovers
        if (!_lookedOver && now >= _lookOverAt)
        {
            _lookedOver = true;
            ReleaseLeftovers(server);
        }
        if (ScoutBus.OreNames.Count == 0 && now >= _nextNames && now >= _lookOverAt)
        {
            _nextNames = now + 5;
            try
            {
                ScoutBus.OreNames = OreScan.OreNames();
                Log.Write($"Ores to mine: {string.Join(", ", ScoutBus.OreNames)}.");
            }
            catch (Exception ex)
            {
                Log.Write($"Couldn't list the ores (trying again): {ex.Message}");
            }
        }

        while (OreScan.MinerResults.TryDequeue(out var r))
        {
            if (!ReferenceEquals(r.World, server))
                continue;
            // What it found is tagged only where nobody had tagged anything, and only if this miner is after it.
            if (Miners.Values.FirstOrDefault(m => m.Flight == r.Flight) is { } miner && miner.ScanFinished(r) && r.Finds?.Count > 0)
            {
                Log.Write($"Miner {miner.Number - Drones.FirstMiner + 1}: asteroid {r.Key} wasn't tagged: tagging its {r.Finds.Count} find(s).");
                ScoutBus.MarkerRequests.Enqueue(new MarkerBatch(r.Flight, r.Finds));
            }
        }
        while (OreScan.OreReadings.TryDequeue(out var reading))
            if (ReferenceEquals(reading.World, server))
                Miners.Values.FirstOrDefault(m => m.Flight == reading.Flight)?.OreRead(reading);
        if (Miners.Count == 0)
            return;

        var settings = ScoutSettingsStore.Current;
        var working = Miners.Values.Where(m => m.Flying).ToList();
        bool changed = false;
        if (working.Count > 0)
        {
            _board.Refresh(ScoutBus.Asteroids, ScoutBus.Markers, ScoutBus.OreNames);
            var drones = ServerScout.Flying.Concat(working).ToList();
            foreach (var m in working)
            {
                try
                {
                    m.Tick(now, settings, drones);
                }
                catch (Exception ex)
                {
                    // Never leave a ship flying on its last input: release the stick and stop it. The others go on.
                    Log.Write($"Miner {m.Number} failed, releasing the ship: {ex}");
                    End(m, $"error: {ex.Message}");
                }
                changed |= !m.Flying;
            }
        }
        if (changed || now >= _nextPublish)
        {
            _nextPublish = now + PublishSeconds;
            Publish();
        }
    }

    private static void Publish() => ScoutBus.Miners = new MinerFleet(Miners.Values.Select(m => m.Status()).ToList());

    /// <summary>Ships that were out mining when this world was saved: the game saved their stick input and their
    /// running drills with them.</summary>
    private static void ReleaseLeftovers(Session server)
    {
        foreach (var (entity, grid) in ServerScout.Ships(server).ToList())
        {
            try
            {
                if (Miners.Values.Any(m => m.Entity == entity) || !MinerParts.HasCore(grid))
                    continue;
                bool stick = ShipControl.ReleaseLeftover(entity), drills = MinerGear.StopDrills(grid);
                if (stick || drills)
                    Log.Write($"\"{grid.DisplayName}\" was saved in the middle of mining: let go of its controls{(drills ? " and stopped its drills" : "")}.");
            }
            catch (Exception ex)
            {
                Log.Write($"Looking over \"{grid.DisplayName}\" failed: {ex.Message}");
            }
        }
    }

    // ------------------------------------------------------------------ commands (called from the scouts' tick)

    public static void Start(Session server, ScoutCommand c, double now)
    {
        if (!Hooks.Mining.On)
        {
            ScoutBus.Tell("Can't start: the mining part of Mining Scout is switched off (see its log)");
            return;
        }
        if (ServerScout.FindShip(server, c.Position) is not (var entity, var grid))
        {
            ScoutBus.Tell("Can't start: couldn't find this ship in the simulation");
            Log.Write($"Start mining: no server grid near {Asteroids.Fmt(c.Position)}.");
            return;
        }
        if (Miners.Values.Any(m => m.Flying && m.Entity == entity))
        {
            ScoutBus.Tell("");   // pressed twice
            return;
        }
        if (ServerScout.Flying.Any(s => s.Entity == entity))
        {
            ScoutBus.Tell("Can't start: it is out scouting - stop that first");
            return;
        }
        string name = grid.DisplayName.ToString();
        // A ship that goes out again keeps its number; otherwise the lowest one that is free.
        int number = Miners.Values.FirstOrDefault(m => m.Entity == entity)?.Number
                     ?? Enumerable.Range(Drones.FirstMiner, Miners.Count + ToResume.Count + 1).First(n => !Miners.ContainsKey(n) && ToResume.All(r => r.Number != n));
        _board.Refresh(ScoutBus.Asteroids, ScoutBus.Markers, ScoutBus.OreNames);
        var others = ServerScout.Flying.Concat(Flying).ToList();
        if (MinerShip.Launch(server, entity, grid, name, number, _board, others, now, out string? why) is not { } miner)
        {
            Log.Write($"\"{name}\" can't start mining: {why}.");
            ScoutBus.Tell($"Can't start: {why}");
            return;
        }
        Miners[number] = miner;
        Publish();
        ScoutBus.Tell(miner.Note ?? "");
    }

    /// <summary>Return home or stop, for one miner, all miners or everyone.</summary>
    public static void Command(ScoutCommand c, double now)
    {
        foreach (var m in Miners.Values.Where(m => m.Flying && (c.Scout is Drones.Everyone or Drones.AllMiners || m.Number == c.Scout)).ToList())
        {
            if (c.Kind == ScoutCommandKind.ReturnHome)
                m.ReturnHome("you asked it to", now);
            else
                End(m, "stopped by you - holding position");
        }
        Publish();
    }
}
