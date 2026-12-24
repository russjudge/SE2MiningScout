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
    private const double ResumeSeconds = 15;  // after that, how long the ships of scouts kept with the save are looked for

    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    /// <summary>Scouts by number, the ones that are back included until a new survey starts.</summary>
    private static readonly SortedDictionary<int, ScoutShip> Scouts = new();
    private static SurveyBoard _board = new();
    private static Session? _session;
    private static double _nextPublish, _lookOverAt;
    private static bool _lookedOver, _clientGone;
    /// <summary>Scouts kept with the save just loaded whose ships haven't been found (or couldn't fly) yet.</summary>
    private static readonly List<ScoutSave> ToResume = new();
    private static double _resumeUntil, _nextResumeTry;

    /// <summary>The server tick's clock, in seconds: the scouts' and the miners'.</summary>
    public static double Now => Clock.Elapsed.TotalSeconds;

    /// <summary>The scouts that are out, for the miners to keep clear of.</summary>
    public static IEnumerable<IDrone> Flying => Scouts.Values.Where(s => s.Flying);

    /// <summary>The ship of the scout with this number, flying or back (server thread).</summary>
    public static Entity? ShipOf(int number) => Scouts.TryGetValue(number, out var s) ? s.Entity : null;

    /// <summary>Scouts out, or about to be picked up from a save: there is something to keep with a save.</summary>
    public static bool Busy => ToResume.Count > 0 || Scouts.Values.Any(s => s.Flying);

    /// <summary>The survey and every scout that is out, for the missions file; null if none is. Server thread only.</summary>
    public static ScoutsSave? Save()
    {
        var flying = Scouts.Values.Where(s => s.Flying).ToList();
        if (flying.Count == 0 && ToResume.Count == 0)
            return null;
        // Ones still waiting to be picked up go in as they were, so saving straight after a load loses nobody.
        var saved = new List<ScoutSave>();
        foreach (var s in flying)
        {
            // One that can't be written (its ship half gone) mustn't cost the others theirs.
            try { saved.Add(s.Save()); }
            catch (Exception ex) { Log.Write($"Scout {s.Number}: couldn't keep its flight with the save: {ex.Message}"); }
        }
        return new ScoutsSave { Board = _board.Save(), Scouts = saved.Concat(ToResume).ToList() };
    }

    /// <summary>The world is gone or the game is quitting: frees what the drones hold outside the world, only that.</summary>
    public static void DropProbes()
    {
        foreach (var s in Scouts.Values.ToList())
            s.DropProbe();
    }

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
        ToResume.Clear();
        _board = new SurveyBoard();
        ScoutBus.Fleet = FleetStatus.None;
        ScoutBus.ServerCommands.Clear();
        OreScan.Forget();
        _lookedOver = false;
        _lookOverAt = now + SettleSeconds;
    }

    /// <summary>After a load: the survey and the scouts that were out when it was saved, back at work. Once the world has
    /// settled, each one's ship is looked for (by name and place) until it is found or <see cref="ResumeSeconds"/> are up.</summary>
    private static void PickUp(Session server, double now)
    {
        if (MissionSaves.TakeScouts(_lookOverAt - SettleSeconds) is { Scouts.Count: > 0 } saved)
        {
            if (Scouts.Values.Any(s => s.Flying))
            {
                // Started by hand before the save's missions came in: those stay, the save's are dropped.
                Log.Write($"Not picking up the {saved.Scouts.Count} scout(s) from the save: scouts were started in the meantime.");
                return;
            }
            _board = new SurveyBoard();
            _board.Restore(saved.Board);
            Scouts.Clear();
            ToResume.Clear();
            ToResume.AddRange(saved.Scouts.OrderBy(s => s.Number));
            _resumeUntil = Math.Max(now, _lookOverAt) + ResumeSeconds;
            Log.Write($"Picking up {saved.Scouts.Count} scout(s) from the save: {string.Join(", ", saved.Scouts.Select(s => $"{s.Number} \"{s.Ship.Name}\" {s.Phase}"))}; " +
                      $"{saved.Board.Surveyed.Count} of {saved.Board.Known.Count} known asteroid(s) surveyed.");
        }
        if (ToResume.Count == 0 || now < _lookOverAt || now < _nextResumeTry)
            return;
        _nextResumeTry = now + 0.5;
        bool last = now >= _resumeUntil;
        var taken = Scouts.Values.Where(s => s.Flying).Select(s => s.Entity).Concat(ServerMiner.Flying.Select(m => m.Entity)).ToHashSet();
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
                    var others = Scouts.Values.Where(s => s.Flying).Concat(ServerMiner.Flying).ToList();
                    if (ScoutShip.Launch(server, entity, grid, grid.DisplayName.ToString(), save.Number, _board, others, now, out why, save) is { } scout)
                    {
                        Scouts[save.Number] = scout;
                        ToResume.Remove(save);
                        taken.Add(entity);
                        resumed++;
                        continue;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Write($"Picking up scout {save.Number} \"{save.Ship.Name}\" failed: {ex}");
                why = $"error: {ex.Message}";
                giveUp = true;
            }
            if (!giveUp)
                continue;
            ToResume.Remove(save);
            _board.Leave(save.Number);   // its work goes to the others
            Log.Write($"Scout {save.Number} \"{save.Ship.Name}\" not picked up: {why}.");
            failed.Add($"{save.Ship.Name}: {why}");
        }
        if (resumed > 0 || failed.Count > 0)
            Publish();
        if (failed.Count > 0)
            ScoutBus.Tell(string.Join("\n", failed.Prepend($"{failed.Count} scout(s) couldn't pick up their survey from the save:")));
    }

    private static void End(ScoutShip s, string reason, bool worldGone = false)
    {
        try { s.End(reason, worldGone); }
        catch (Exception ex) { Log.Write($"Scout {s.Number}: {ex.Message}"); }
    }

    private static void TickAll(Session server, double now)
    {
        PickUp(server, now);   // before the leftovers are let go of: the ones it picks up aren't leftovers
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
        bool fresh = flying.Count == 0 && ToResume.Count == 0;   // nobody out: this starts a new survey
        // A ship that goes out again keeps its number; otherwise the lowest one that is free (scouts still to be picked
        // up from a save keep theirs).
        int number = fresh ? 1 : Scouts.Values.FirstOrDefault(s => s.Entity == entity)?.Number
                                 ?? Enumerable.Range(1, Scouts.Count + ToResume.Count + 1).First(n => !Scouts.ContainsKey(n) && ToResume.All(r => r.Number != n));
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
