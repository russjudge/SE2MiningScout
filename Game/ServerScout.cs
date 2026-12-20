using System.Diagnostics;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Mathematics;
using SE2Core;

namespace SE2MiningScout.Game;

/// <summary>
/// Server scene tick (the authoritative simulation - in single player it runs on its own thread).
/// Keeps the list of scouts: sends ships out, gives each its turn every tick, and publishes what they are doing.
/// The flying itself is in <see cref="ScoutShip"/>; who surveys what is in <see cref="SurveyBoard"/>.
/// </summary>
internal static class ServerScout
{
    private const double PublishSeconds = 0.1;
    private const double SettleSeconds = 2;   // after a world loads, until its ships are looked over

    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    /// <summary>Scouts by number, the ones that are back included until a new survey starts.</summary>
    private static readonly SortedDictionary<int, ScoutShip> Scouts = new();
    private static SurveyBoard _board = new();
    private static Session? _session;
    private static double _nextPublish, _lookOverAt;
    private static bool _lookedOver, _clientGone;

    /// <summary>The server tick's clock, in seconds: the scouts' and the miners'.</summary>
    public static double Now => Clock.Elapsed.TotalSeconds;

    /// <summary>The scouts that are out, for the miners to keep clear of.</summary>
    public static IEnumerable<IDrone> Flying => Scouts.Values.Where(s => s.Flying);

    /// <summary>Never throws: whatever goes wrong, no ship may be left flying on its last input.</summary>
    public static void Tick(Session server)
    {
        double now = Clock.Elapsed.TotalSeconds;
        if (!ReferenceEquals(server, _session))
            Enter(server, now);
        try
        {
            TickAll(server, now);
        }
        catch (Exception ex)
        {
            Log.Write($"Scouts failed, releasing all ships: {ex}");
            foreach (var s in Scouts.Values.Where(s => s.Flying).ToList())
                End(s, $"error: {ex.Message}");
            Scouts.Clear();
            _board = new SurveyBoard();
            ScoutBus.Fleet = FleetStatus.None;
            ScoutBus.Tell($"All scouts stopped after an error: {ex.Message}");
        }
    }

    /// <summary>Another world: the scouts of the last one are gone with it.</summary>
    private static void Enter(Session server, double now)
    {
        _session = server;
        foreach (var s in Scouts.Values.Where(s => s.Flying).ToList())
            End(s, "world unloaded", worldGone: true);
        Scouts.Clear();
        _board = new SurveyBoard();
        ScoutBus.Fleet = FleetStatus.None;
        ScoutBus.ServerCommands.Clear();
        OreScan.Forget();
        _lookedOver = false;
        _lookOverAt = now + SettleSeconds;
    }

    private static void End(ScoutShip s, string reason, bool worldGone = false)
    {
        try { s.End(reason, worldGone); }
        catch (Exception ex) { Log.Write($"Scout {s.Number}: {ex.Message}"); }
    }

    private static void TickAll(Session server, double now)
    {
        if (!_lookedOver && now >= _lookOverAt)
        {
            _lookedOver = true;
            ReleaseLeftovers(server);
        }

        bool changed = false;
        if (!Hooks.Client.On)
            ClientGone();
        while (ScoutBus.ServerCommands.TryDequeue(out var c))
        {
            changed = true;
            try { Handle(c, server, now); }
            catch (Exception ex)
            {
                Log.Write($"{c.Kind} failed: {ex}");
                ScoutBus.Tell($"That didn't work: {ex.Message}");
            }
        }
        while (OreScan.Results.TryDequeue(out var r))
        {
            if (!ReferenceEquals(r.World, server))
                continue;
            // Also from a scout that has ended since: the ore gets its markers either way.
            if (r.Finds?.Count > 0)
                ScoutBus.MarkerRequests.Enqueue(new MarkerBatch(r.Flight, r.Finds));
            Scouts.Values.FirstOrDefault(s => s.Flight == r.Flight)?.ScanFinished(r, now);
        }
        while (ScoutBus.MarkerResults.TryDequeue(out var m))
            Scouts.Values.FirstOrDefault(s => s.Flight == m.Flight)?.MarkersHandled(m);
        if (Scouts.Count == 0)
        {
            if (changed)
                Publish();
            return;
        }

        var settings = ScoutSettingsStore.Current;
        var flying = Scouts.Values.Where(s => s.Flying).ToList();
        if (flying.Count > 0)
            _board.Refresh(ScoutBus.Asteroids, settings.RangeMeters);
        var drones = flying.Concat(ServerMiner.Flying).ToList();
        foreach (var s in flying)
        {
            try
            {
                s.Tick(now, settings, drones);
            }
            catch (Exception ex)
            {
                // Never leave a ship flying on its last input: release the stick and end its flight. The others go on.
                Log.Write($"Scout {s.Number} failed, releasing the ship: {ex}");
                End(s, $"error: {ex.Message}");
            }
            changed |= !s.Flying;
        }

        if (changed || now >= _nextPublish)
        {
            _nextPublish = now + PublishSeconds;
            Publish();
        }
        if (changed && flying.Count > 0 && !flying.Any(s => s.Flying))
            Log.Write($"All scouts are done: {_board.SurveyedCount} of {_board.InRangeCount} asteroid(s) surveyed, {ScoutBus.Fleet.MarkerCount} ore marker(s).");
    }

    private static void Publish() =>
        ScoutBus.Fleet = new FleetStatus(Scouts.Values.Select(s => s.Status()).ToList(), _board.SurveyedCount, _board.InRangeCount);

    /// <summary>Ships that were out scouting when this world was saved.</summary>
    private static void ReleaseLeftovers(Session server)
    {
        foreach (var (entity, grid) in Ships(server).ToList())
        {
            try
            {
                if (!Scouts.Values.Any(s => s.Entity == entity) && ScoutParts.HasCore(grid) && ShipControl.ReleaseLeftover(entity))
                    Log.Write($"\"{grid.DisplayName}\" was saved in the middle of a flight: let go of its controls.");
            }
            catch (Exception ex)
            {
                Log.Write($"Looking over \"{grid.DisplayName}\" failed: {ex.Message}");
            }
        }
    }

    /// <summary>The client's part has switched itself off after errors: no new asteroids and no markers any more, and
    /// nobody passes on commands. Bring everyone home; stopping them still has to work.</summary>
    private static void ClientGone()
    {
        while (ScoutBus.UiCommands.TryDequeue(out var c))
        {
            if (c.Kind is ScoutCommandKind.Stop or ScoutCommandKind.ReturnHome)
                ScoutBus.ServerCommands.Enqueue(new ScoutCommand(c.Kind, c.ClientGrid == null ? c.Who : Drones.Everyone));
            else
                ScoutBus.Tell("Can't start: part of Mining Scout switched off after an error. Restart the game.");
        }
        if (_clientGone)
            return;
        _clientGone = true;
        ScoutBus.ServerCommands.Enqueue(new ScoutCommand(ScoutCommandKind.ReturnHome));
        ScoutBus.Tell("Part of Mining Scout switched off after an error: all scouts are coming home.");
    }

    // ------------------------------------------------------------------ commands

    private static void Handle(ScoutCommand c, Session server, double now)
    {
        switch (c.Kind)
        {
            case ScoutCommandKind.Start:
            {
                var found = FindShip(server, c.Position);
                if (found == null)
                {
                    ScoutBus.Tell("Can't start: couldn't find this ship in the simulation");
                    Log.Write($"Start: no server grid near {Asteroids.Fmt(c.Position)}.");
                    return;
                }
                if (Scouts.Values.Any(s => s.Flying && s.Entity == found.Value.Entity))
                {
                    ScoutBus.Tell("");   // pressed twice
                    return;
                }
                string? why = Launch(server, found.Value.Entity, found.Value.Grid, now);
                ScoutBus.Tell(why != null ? $"Can't start: {why}" : "");
                break;
            }

            case ScoutCommandKind.StartAll:
                StartAll(server, c.Position, now);
                break;

            case ScoutCommandKind.StartMiner:
                ServerMiner.Start(server, c, now);
                break;

            case ScoutCommandKind.ReturnHome:
                foreach (var s in Addressed(c.Scout))
                    s.ReturnHome("you asked it to", now);
                ServerMiner.Command(c, now);
                break;

            case ScoutCommandKind.Stop:
                foreach (var s in Addressed(c.Scout))
                    s.End("stopped by you - holding position");
                ServerMiner.Command(c, now);
                break;
        }
    }

    private static List<ScoutShip> Addressed(int number) =>
        Scouts.Values.Where(s => s.Flying && (number is Drones.Everyone or Drones.AllScouts || s.Number == number)).ToList();

    /// <summary>Every ship with a Scout Core near <paramref name="near"/>, the closest one first.</summary>
    private static void StartAll(Session server, Vector3D near, double now)
    {
        var ships = new List<(Entity Entity, CubeGridComponent Grid, double Distance)>();
        foreach (var (entity, grid) in Ships(server))
        {
            double d = Vector3D.Distance(entity.Data.GetWorldTransform().Position, near);
            if (d <= ScoutBus.FleetRange && ScoutParts.HasCore(grid))
                ships.Add((entity, grid, d));
        }
        int started = 0, already = 0;
        var failed = new List<string>();
        foreach (var (entity, grid, _) in ships.OrderBy(s => s.Distance))
        {
            if (Scouts.Values.Any(s => s.Flying && s.Entity == entity))
                already++;
            else if (Launch(server, entity, grid, now) is string why)
                failed.Add($"{grid.DisplayName}: {why}");
            else
                started++;
        }
        ScoutBus.Tell(string.Join("\n", failed.Prepend(
            $"{started} scout(s) started{(already > 0 ? $", {already} already flying" : "")}{(failed.Count > 0 ? $", {failed.Count} couldn't start:" : "")}")));
    }

    /// <returns>Why it couldn't be sent out, or null if it is on its way.</returns>
    private static string? Launch(Session server, Entity entity, CubeGridComponent grid, double now)
    {
        string name = grid.DisplayName.ToString();
        var flying = Scouts.Values.Where(s => s.Flying).ToList();
        if (flying.Any(s => s.Entity == entity))
            return "it is already flying";
        if (ServerMiner.Flying.Any(m => m.Entity == entity))
            return "it is out mining - stop that first";
        bool fresh = flying.Count == 0;   // nobody out: this starts a new survey
        // A ship that goes out again keeps its number; otherwise the lowest one that is free.
        int number = fresh ? 1 : Scouts.Values.FirstOrDefault(s => s.Entity == entity)?.Number
                                 ?? Enumerable.Range(1, Scouts.Count + 1).First(n => !Scouts.ContainsKey(n));
        try
        {
            _board.Refresh(ScoutBus.Asteroids, ScoutSettingsStore.Current.RangeMeters);
            if (ScoutShip.Launch(server, entity, grid, name, number, _board, flying.Concat(ServerMiner.Flying).ToList(), now, out string? why) is not { } scout)
            {
                Log.Write($"\"{name}\" can't start: {why}.");
                return why;
            }
            if (fresh)
                Scouts.Clear();
            Scouts[number] = scout;
            return null;
        }
        catch
        {
            _board.Leave(number);
            throw;
        }
    }

    public static IEnumerable<(Entity Entity, CubeGridComponent Grid)> Ships(Session server)
    {
        foreach (var e in server.GetEntitiesOfType<CubeGridComponent>())
            if (e.TryGet<CubeGridComponent>() is { } grid)
                yield return (e, grid);
    }

    /// <summary>The ship at this position: what the client calls it isn't known here.</summary>
    public static (Entity Entity, CubeGridComponent Grid)? FindShip(Session server, Vector3D pos)
    {
        (Entity, CubeGridComponent)? best = null;
        double bestDist = 10;
        foreach (var (entity, grid) in Ships(server))
        {
            double d = Vector3D.Distance(entity.Data.GetWorldTransform().Position, pos);
            if (d < bestDist)
                (bestDist, best) = (d, (entity, grid));
        }
        return best;
    }
}
