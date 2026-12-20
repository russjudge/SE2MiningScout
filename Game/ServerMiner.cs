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

    /// <summary>Miners by number, the ones that have stopped included until they start again.</summary>
    private static readonly SortedDictionary<int, MinerShip> Miners = new();
    private static MinerBoard _board = new();
    private static Session? _session;
    private static double _nextPublish, _lookOverAt, _nextNames;
    private static bool _lookedOver;

    /// <summary>The miners that are at work, for the scouts and each other to keep clear of.</summary>
    public static IEnumerable<IDrone> Flying => Miners.Values.Where(m => m.Flying);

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
        _board = new MinerBoard();
        ScoutBus.Miners = MinerFleet.None;
        ScoutBus.OreNames = Array.Empty<string>();
        _lookedOver = false;
        _lookOverAt = now + SettleSeconds;
        _nextNames = 0;
    }

    private static void End(MinerShip m, string reason, bool worldGone = false)
    {
        try { m.End(reason, worldGone); }
        catch (Exception ex) { Log.Write($"Miner {m.Number}: {ex.Message}"); }
    }

    private static void TickAll(Session server, double now)
    {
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
                     ?? Enumerable.Range(Drones.FirstMiner, Miners.Count + 1).First(n => !Miners.ContainsKey(n));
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
