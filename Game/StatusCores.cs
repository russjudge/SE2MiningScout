using Keen.Game2.Simulation.GameSystems.Antennas;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Lcd;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Mathematics;
using SE2Core;

namespace SE2MiningScout.Game;

/// <summary>
/// The Mining Scout Status Cores (server tick): each one that is set up writes what the scouts and miners are doing on a
/// screen of its own grid, as far as it can hear them. A drone is heard when the game's own antenna network connects
/// its ship to the core's grid (AntennaConnectionsSessionComponent: an antenna on each, the drone's in range, or the
/// same ship); one that isn't is shown with the last word it sent. While a core shows, the HUD panel stays away.
///
/// The screen it takes over is given back as it was when the core lets it go (stopped, switched off, removed). The
/// setup is kept with each save (see <see cref="MissionSaves"/>), by grid name and place and the blocks' cells.
/// </summary>
internal static class StatusCores
{
    // Once a second is enough for the screen (scrolling steps are 1 s at least) and keeps the block scans cheap.
    private const double UpdateSeconds = 1, SettleSeconds = 5, ResumeSeconds = 15, FindSlack = 10;
    /// <summary>A core that fails this many updates in a row is let go of; fewer, and it tries again.</summary>
    private const int MaxFailures = 5;
    /// <summary>Our text starts with this: a screen that shows it when taken over was ours already (an older load).</summary>
    private const string Title = "MINING SCOUT STATUS";

    private sealed class Core
    {
        public Core(Entity grid, Cell cell, StatusSetup setup)
        {
            Grid = grid;
            Cell = cell;
            Setup = setup;
        }

        public readonly Entity Grid;
        public readonly Cell Cell;
        public StatusSetup Setup;
        /// <summary>The last word from each drone, by its number.</summary>
        public readonly Dictionary<int, (ScoutStatus? Scout, MinerStatus? Miner, DateTime At)> Heard = new();
        /// <summary>The screen it has taken over, where, and how that screen was before.</summary>
        public LcdMultiPanelComponent? Lcd;
        public Cell LcdCell;
        public int Surface;
        public LcdPanelSurfaceState Before;
        public bool Showing;
        public int Failures;
        public string Info = "", Hearing = "", Antenna = "", GridName = "";
        public Vector3D Position;
        public double Speed;
    }

    private static readonly List<Core> Cores = new();
    /// <summary>Set up in the save just loaded, waiting for their grids to be found.</summary>
    private static readonly List<StatusCoreSave> ToResume = new();
    private static readonly HashSet<Entity> NoShips = new();
    private static Session? _session;
    private static double _enteredAt, _nextUpdate, _resumeUntil, _nextResumeTry;

    /// <summary>Anything to keep with a save (server thread).</summary>
    public static bool Busy => Cores.Count > 0 || ToResume.Count > 0;

    public static void Tick(Session server)
    {
        double now = ServerScout.Now;
        if (!ReferenceEquals(server, _session))
            Enter(server, now);
        while (ScoutBus.StatusCommands.TryDequeue(out var c))
            Command(server, c);
        PickUp(server, now);
        LookForCores(server, now);
        if (now < _nextUpdate)
            return;
        _nextUpdate = now + UpdateSeconds;
        if (Cores.Count == 0)
        {
            Publish();
            return;
        }
        var grids = ServerScout.Ships(server).Select(s => s.Entity).ToHashSet();
        var antennas = Antennas(server);
        foreach (var core in Cores.ToList())
        {
            try
            {
                Update(core, grids, antennas, now);
                core.Failures = 0;
            }
            catch (Exception ex)
            {
                // One core going wrong mustn't take the others with it; a one-off doesn't cost the player its setup.
                core.Failures++;
                if (core.Failures == 1)
                    Log.Write($"Status core on \"{core.GridName}\" failed (trying again): {ex}");
                try
                {
                    Release(core);
                }
                catch
                {
                    core.Lcd = null;   // the screen is gone or broken: nothing to give back
                }
                core.Showing = false;
                core.Info = $"Something went wrong ({ex.Message}); trying again.";
                if (core.Failures >= MaxFailures)
                {
                    Log.Write($"Status core on \"{core.GridName}\" failed {core.Failures} times in a row: stopped. {ex.Message}");
                    ScoutBus.Tell($"The Mining Scout Status Core on \"{core.GridName}\" stopped after an error: pick its screen again.");
                    Cores.Remove(core);
                }
            }
        }
        Publish();
    }

    private static double _nextLook;
    private static bool _hereLogged;

    /// <summary>Is there a working Mining Scout Status Core anywhere in the world? While there is, the status goes to it
    /// and not to the HUD - set up on a screen or not yet. Every two seconds; only functional blocks are visited.</summary>
    private static void LookForCores(Session server, double now)
    {
        if (now < _nextLook)
            return;
        _nextLook = now + 2;
        bool here = false;
        foreach (var (_, grid) in ServerScout.Ships(server))
        {
            grid.VisitAllBlocksWithComponent<FunctionalBlockComponent>(b =>
            {
                if (!here && !b.IsDestroyed && b.Definition?.Guid == CoreBlocks.StatusCoreId && ScoutParts.State(b) == PartState.Ready)
                    here = true;
            }, false);
            if (here)
                break;
        }
        if (here != ScoutBus.StatusCoreHere || !_hereLogged)
        {
            _hereLogged = true;
            Log.Write(here ? "A working Mining Scout Status Core is in the world: the HUD status panel stays hidden."
                           : "No working Mining Scout Status Core in the world: the status shows in the HUD panel.");
        }
        ScoutBus.StatusCoreHere = here;
    }

    /// <summary>A new world: the old one's blocks went with it, there is nothing to give back.</summary>
    private static void Enter(Session server, double now)
    {
        _session = server;
        Cores.Clear();
        ToResume.Clear();
        _enteredAt = now;
        _nextUpdate = _nextLook = 0;
        _hereLogged = false;
        ScoutBus.StatusCores = Array.Empty<StatusCoreView>();
        ScoutBus.StatusCoreHere = false;
    }

    // ------------------------------------------------------------------ setting up

    private static void Command(Session server, StatusCommand c)
    {
        if (FindGrid(server, c.GridName, c.Position, c.Speed) is not (var gridEntity, var grid))
        {
            Log.Write($"Status core setup for \"{c.GridName}\": no such grid near {c.Position}.");
            ScoutBus.Tell("Couldn't find this ship to set up its status core. Try again.");
            return;
        }
        var existing = Cores.FirstOrDefault(k => ReferenceEquals(k.Grid, gridEntity) && k.Cell == c.Core);
        if (c.Setup == null)
        {
            if (existing != null)
            {
                Release(existing);
                Cores.Remove(existing);
                Log.Write($"Status core on \"{c.GridName}\" at {c.Core}: stopped, its display given back.");
            }
            Publish();
            return;
        }
        if (FindCore(grid, c.Core) == null)
        {
            ScoutBus.Tell("That Mining Scout Status Core isn't there any more.");
            return;
        }
        var setup = c.Setup with { Look = c.Setup.Look.Clamped() };
        if (existing == null)
        {
            Cores.Add(new Core(gridEntity, c.Core, setup));
            Log.Write($"Status core on \"{c.GridName}\" at {c.Core}: showing on the display at {setup.Display}, screen {setup.Surface + 1}.");
        }
        else
        {
            if (existing.Setup.Display != setup.Display || existing.Setup.Surface != setup.Surface)
            {
                Release(existing);
                Log.Write($"Status core on \"{c.GridName}\" at {c.Core}: now showing on the display at {setup.Display}, screen {setup.Surface + 1}.");
            }
            existing.Setup = setup;
        }
        _nextUpdate = 0;   // show it at once
    }

    /// <summary>After a load: the cores that were set up when it was saved, set up again once their grids are there.</summary>
    private static void PickUp(Session server, double now)
    {
        if (MissionSaves.TakeStatusCores(_enteredAt) is { Count: > 0 } saved)
        {
            ToResume.Clear();
            ToResume.AddRange(saved);
            _resumeUntil = Math.Max(now, _enteredAt + SettleSeconds) + ResumeSeconds;
            Log.Write($"Picking up {saved.Count} status core(s) from the save: " + string.Join(", ", saved.Select(s => $"\"{s.Grid.Name}\" at {s.Core}")) + ".");
        }
        if (ToResume.Count == 0 || now < _enteredAt + SettleSeconds || now < _nextResumeTry)
            return;
        _nextResumeTry = now + 1;
        bool last = now >= _resumeUntil;
        foreach (var s in ToResume.ToList())
        {
            bool done = false;
            try
            {
                if (SavedShips.Find(server, s.Grid, NoShips) is (var entity, var grid) && FindCore(grid, s.Core) != null)
                {
                    if (!Cores.Any(k => ReferenceEquals(k.Grid, entity) && k.Cell == s.Core))
                        Cores.Add(new Core(entity, s.Core, new StatusSetup(s.Display, s.Surface, (s.Look ?? new StatusLook()).Clamped())));
                    Log.Write($"Status core on \"{s.Grid.Name}\" at {s.Core} picked up: showing on the display at {s.Display}, screen {s.Surface + 1}.");
                    done = true;
                    _nextUpdate = 0;
                }
                else if (last)
                {
                    Log.Write($"Status core on \"{s.Grid.Name}\" at {s.Core} not picked up: no grid of that name with a status core there.");
                    done = true;
                }
            }
            catch (Exception ex)
            {
                Log.Write($"Picking up the status core on \"{s.Grid.Name}\" failed: {ex}");
                done = true;
            }
            if (done)
                ToResume.Remove(s);
        }
    }

    /// <summary>For the save: every core that is set up, and those not picked up yet (server thread).</summary>
    public static List<StatusCoreSave> Save()
    {
        var list = new List<StatusCoreSave>();
        foreach (var c in Cores)
        {
            try
            {
                if (c.Grid.TryGet<CubeGridComponent>() is not { } grid)
                    continue;
                ShipControl.Origin(c.Grid, out var position, out var speed);
                list.Add(new StatusCoreSave
                {
                    Grid = new ShipRef { Name = grid.DisplayName.ToString(), Origin = V3.Of(position), Speed = speed },
                    Core = c.Cell,
                    Display = c.Setup.Display,
                    Surface = c.Setup.Surface,
                    Look = c.Setup.Look,
                });
            }
            catch (Exception ex)
            {
                Log.Write($"Couldn't keep the status core on \"{c.GridName}\" with the save: {ex.Message}");
            }
        }
        list.AddRange(ToResume);
        return list;
    }

    // ------------------------------------------------------------------ showing

    private static void Update(Core core, HashSet<Entity> grids, AntennaConnectionsSessionComponent? antennas, double now)
    {
        if (!grids.Contains(core.Grid) || core.Grid.TryGet<CubeGridComponent>() is not { } grid)
        {
            Log.Write($"Status core on \"{core.GridName}\": its grid is gone.");
            Cores.Remove(core);
            return;
        }
        core.GridName = grid.DisplayName.ToString();
        ShipControl.Origin(core.Grid, out core.Position, out core.Speed);

        if (FindCore(grid, core.Cell) is not { } block)
        {
            Release(core, grid);
            Cores.Remove(core);
            Log.Write($"Status core on \"{core.GridName}\" at {core.Cell} is gone: its display given back.");
            return;
        }
        var state = ScoutParts.State(block);
        if (state != PartState.Ready)
        {
            Stop(core, grid, state == PartState.Off ? "The status core is switched off or has no power." : "The status core isn't finished or is too damaged.");
            return;
        }
        var lcd = FindDisplay(grid, core.Setup.Display);
        if (lcd == null || core.Setup.Surface >= lcd.SurfaceCount)
        {
            Stop(core, grid, "Its display isn't on this grid any more: pick another.");
            return;
        }
        var screenBlock = lcd.Entity.TryGet<CubeBlockComponent>();
        if (screenBlock != null && ScoutParts.State(screenBlock) is var screen && screen != PartState.Ready)
        {
            Stop(core, grid, screen == PartState.Off ? "Its display is switched off or has no power." : "Its display isn't finished or is too damaged.");
            return;
        }
        if (!ReferenceEquals(core.Lcd, lcd) || core.Surface != core.Setup.Surface)
        {
            Release(core, grid);
            core.Lcd = lcd;
            core.LcdCell = core.Setup.Display;
            core.Surface = core.Setup.Surface;
            core.Before = lcd.GetSurfaceState(core.Surface);
            if (core.Before.Text?.StartsWith(Title, StringComparison.Ordinal) == true)
            {
                // Ours already (saved with the world while it showed): what the player had there is gone, so it goes
                // back to a plain screen rather than to our text and colours.
                core.Before.Text = "";
                core.Before.TextColor = new ColorSRGB((byte)255, (byte)255, (byte)255, (byte)255);
                core.Before.BackgroundColor = new ColorSRGB((byte)0, (byte)0, (byte)0, (byte)255);
                core.Before.FontSize = StatusLook.DefaultFontSize;
            }
        }

        // Who it hears.
        var antenna = AntennaOf(grid);
        core.Antenna = antenna switch
        {
            PartState.Ready => "Antenna on this grid: ready.",
            PartState.Off => "Antenna on this grid: switched off or no power - it only hears drones that are this ship.",
            PartState.Unfinished => "Antenna on this grid: needs welding - it only hears drones that are this ship.",
            _ => "No antenna on this grid - it only hears drones that are this ship. Fit an antenna.",
        };
        var nowUtc = DateTime.UtcNow;
        var scouts = new List<DroneWord>();
        foreach (var s in ScoutBus.Fleet.Scouts)
        {
            bool live = Linked(ServerScout.ShipOf(s.Number), core.Grid, antennas);
            if (live)
                core.Heard[s.Number] = (s, null, nowUtc);
            core.Heard.TryGetValue(s.Number, out var h);
            scouts.Add(new DroneWord(s.GridName, s.Number, h.Scout, null, live, h.At));
        }
        var miners = new List<DroneWord>();
        foreach (var m in ScoutBus.Miners.Miners)
        {
            bool live = Linked(ServerMiner.ShipOf(m.Number), core.Grid, antennas);
            if (live)
                core.Heard[m.Number] = (null, m, nowUtc);
            core.Heard.TryGetValue(m.Number, out var h);
            miners.Add(new DroneWord(m.GridName, m.Label, null, h.Miner, live, h.At));
        }
        int all = scouts.Count + miners.Count, heard = scouts.Count(d => d.Live) + miners.Count(d => d.Live);
        core.Hearing = all == 0 ? "No scouts or mining drones at work." : $"In contact with {heard} of {all} drone(s).";
        string? problem = antenna == PartState.Ready || heard == all ? null
            : antenna == PartState.Missing ? "No antenna here: can't hear other ships" : "This grid's antenna is off: can't hear other ships";

        // What goes on the screen.
        string keys = $"{ScoutHud.HomeKeyLabel}: all return home   {ScoutHud.StopKeyLabel}: all stop";
        var page = StatusText.Compose(DateTime.Now, problem, scouts, ScoutBus.Fleet, miners, keys);
        LcdPanelSurfaceState st = lcd.GetSurfaceState(core.Surface);
        var resolution = lcd.Definition.Surfaces[core.Surface].Resolution;
        int width = resolution.X, height = resolution.Y;
        if (st.Orientation is LcdScreenOrientation.Deg90 or LcdScreenOrientation.Deg270)
            (width, height) = (height, width);
        var look = core.Setup.Look;
        var fit = StatusPager.Fit(page, width, height, look.FontSize, st.Padding, look, now);
        Write(lcd, core.Surface, st, look, fit.Text);
        if (!core.Showing)
            Log.Write($"Status core on \"{core.GridName}\" at {core.Cell}: showing on a {width}x{height} screen, {fit.Fit} line(s) of about {fit.Columns} characters at size {look.FontSize:0}.");
        core.Showing = true;
        string name = (screenBlock as FunctionalBlockComponent)?.DisplayName.ToString() ?? "its display";
        core.Info = $"Showing {fit.Total} line(s) on \"{name}\"{(lcd.SurfaceCount > 1 ? $", screen {core.Surface + 1}" : "")}; {fit.Fit} fit" +
                    (fit.Where.Length > 0 ? $", so it scrolls {(look.ScrollByPage ? "a page" : "a line")} every {look.ScrollSeconds:0.#} s ({fit.Where})." : ".");
    }

    /// <summary>Set up, but not showing for now: the screen goes back to what it was.</summary>
    private static void Stop(Core core, CubeGridComponent grid, string why)
    {
        Release(core, grid);
        if (core.Info != why)
            Log.Write($"Status core on \"{core.GridName}\" at {core.Cell}: not showing - {why}");
        core.Info = why;
    }

    /// <summary>Gives the screen back as it was before the core took it, if it is still there to give back.</summary>
    private static void Release(Core core, CubeGridComponent? grid = null)
    {
        var lcd = core.Lcd;
        core.Lcd = null;
        core.Showing = false;
        if (lcd == null)
            return;
        try
        {
            grid ??= core.Grid.TryGet<CubeGridComponent>();
            // Only a screen still on the grid: writing to a removed block's component isn't safe.
            if (grid != null && ReferenceEquals(FindDisplay(grid, core.LcdCell), lcd) && core.Surface < lcd.SurfaceCount)
                lcd.SetSurfaceState(core.Surface, in core.Before);
        }
        catch (Exception ex)
        {
            Log.Write($"Couldn't give the display back on \"{core.GridName}\": {ex.Message}");
        }
    }

    /// <summary>Sets what differs, and only that: each change goes over the network and redraws the screen.</summary>
    private static void Write(LcdMultiPanelComponent lcd, int i, in LcdPanelSurfaceState st, StatusLook look, string text)
    {
        var fg = Color(look.TextColor);
        var bg = Color(look.BackgroundColor);
        if (st.Content != LcdPanelContent.TextAndImage)
            lcd.SetSurfaceContent(i, LcdPanelContent.TextAndImage);
        if (!st.TextColor.Equals(fg))
            lcd.SetSurfaceTextColor(i, fg);
        if (!st.BackgroundColor.Equals(bg))
            lcd.SetSurfaceBackgroundColor(i, bg);
        if (st.FontSize != look.FontSize)
            lcd.SetSurfaceFontSize(i, look.FontSize);
        if (st.HorizontalAlignment != HorizontalAlignment.Left)
            lcd.SetSurfaceHorizontalAlignment(i, HorizontalAlignment.Left);
        if (st.VerticalAlignment != VerticalAlignment.Top)
            lcd.SetSurfaceVerticalAlignment(i, VerticalAlignment.Top);
        if (st.Text != text)
            lcd.SetSurfaceText(i, text);
    }

    private static ColorSRGB Color(string hex)
    {
        ScoutSettings.TryParseColor(hex, out byte r, out byte g, out byte b);
        return new ColorSRGB(r, g, b, (byte)255);
    }

    private static void Publish()
    {
        ScoutBus.StatusCores = Cores.Select(c => new StatusCoreView(c.GridName, c.Position, c.Cell, c.Setup, c.Showing, c.Info, c.Hearing, c.Antenna)).ToList();
        ScoutBus.StatusResuming = ToResume.Count > 0;
    }

    // ------------------------------------------------------------------ finding things

    /// <summary>The drone's ship can send to this grid: the game's antenna network says so (an antenna on each, in
    /// range), or it is the same ship.</summary>
    private static bool Linked(Entity? drone, Entity grid, AntennaConnectionsSessionComponent? antennas)
    {
        if (drone == null)
            return false;
        if (antennas == null)
            return ReferenceEquals(drone, grid);
        return antennas.IsConnected(drone, grid, true);
    }

    private static bool _noAntennasLogged;

    /// <summary>The game's antenna network (server only). Without it, a core hears only drones that are its own ship.</summary>
    private static AntennaConnectionsSessionComponent? Antennas(Session server)
    {
        try
        {
            return server.Get<AntennaConnectionsSessionComponent>();
        }
        catch (Exception ex)
        {
            if (!_noAntennasLogged)
            {
                _noAntennasLogged = true;
                Log.Write($"The game's antenna network isn't there ({ex.Message}): status cores only hear drones on their own ship.");
            }
            return null;
        }
    }

    /// <summary>The best antenna on the grid.</summary>
    private static PartState AntennaOf(CubeGridComponent grid)
    {
        PartState best = PartState.Missing;
        grid.VisitAllBlocksWithComponent<AntennaComponent>(a =>
        {
            if (a.Entity.TryGet<CubeBlockComponent>() is { IsDestroyed: false } b)
                best = ScoutParts.Best(best, b);
        }, false);
        return best;
    }

    private static (Entity Entity, CubeGridComponent Grid)? FindGrid(Session server, string name, Vector3D position, double speed)
    {
        double reach = FindSlack + speed * 2;
        (Entity, CubeGridComponent)? best = null;
        foreach (var (entity, grid) in ServerScout.Ships(server))
        {
            if (grid.DisplayName.ToString() != name)
                continue;
            ShipControl.Origin(entity, out var at, out _);
            double d = Vector3D.Distance(at, position);
            if (d < reach)
                (reach, best) = (d, (entity, grid));
        }
        return best;
    }

    public static Cell CellOf(CubeBlockComponent b)
    {
        var v = b.GetFirstOccupiedCell();
        return new Cell(v.X, v.Y, v.Z);
    }

    /// <summary>The Mining Scout Status Core at this cell (on the grid itself, not on rotor parts).</summary>
    public static CubeBlockComponent? FindCore(CubeGridComponent grid, Cell cell)
    {
        CubeBlockComponent? found = null;
        grid.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
        {
            if (found == null && b.Definition != null && !b.IsDestroyed && b.Definition.Guid == CoreBlocks.StatusCoreId && CellOf(b) == cell)
                found = b;
        }, false);
        return found;
    }

    public static bool HasCore(CubeGridComponent grid)
    {
        bool any = false;
        grid.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
        {
            if (b.Definition != null && !b.IsDestroyed && b.Definition.Guid == CoreBlocks.StatusCoreId)
                any = true;
        }, false);
        return any;
    }

    private static LcdMultiPanelComponent? FindDisplay(CubeGridComponent grid, Cell cell)
    {
        LcdMultiPanelComponent? found = null;
        grid.VisitAllBlocksWithComponent<LcdMultiPanelComponent>(lcd =>
        {
            if (found == null && lcd.Entity.TryGet<CubeBlockComponent>() is { IsDestroyed: false } b && CellOf(b) == cell)
                found = lcd;
        }, false);
        return found;
    }

    // ------------------------------------------------------------------ the settings panel (client tick)

    private static bool _screensLogged;

    /// <summary>The grid whose status core's settings are open: its status cores and every screen on it. Client tick.</summary>
    public static StatusGrid? Describe(Entity gridEntity)
    {
        if (gridEntity.TryGet<CubeGridComponent>() is not { } grid)
            return null;
        ShipControl.Origin(gridEntity, out var position, out var speed);
        var cores = new List<StatusCoreBlock>();
        grid.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
        {
            if (b.Definition != null && !b.IsDestroyed && b.Definition.Guid == CoreBlocks.StatusCoreId)
                cores.Add(new StatusCoreBlock(CellOf(b), NameOf(b, "Mining Scout Status Core"), ScoutParts.Word(ScoutParts.State(b))));
        }, false);
        var screens = new List<StatusScreen>();
        grid.VisitAllBlocksWithComponent<LcdMultiPanelComponent>(lcd =>
        {
            if (lcd.Entity.TryGet<CubeBlockComponent>() is not { IsDestroyed: false } b)
                return;
            int count = lcd.SurfaceCount;
            for (int i = 0; i < count; i++)
            {
                var r = lcd.Definition.Surfaces[i].Resolution;
                string surface = lcd.GetSurfaceEffectiveDisplayName(i);
                screens.Add(new StatusScreen(CellOf(b), i, count, NameOf(b, "Display"), string.IsNullOrWhiteSpace(surface) ? $"Screen {i + 1}" : surface, r.X, r.Y));
            }
        }, false);
        screens.Sort((a, b) => string.Compare(a.Label, b.Label, StringComparison.OrdinalIgnoreCase) is var n and not 0 ? n : a.Surface.CompareTo(b.Surface));
        if (!_screensLogged)
        {
            _screensLogged = true;
            Log.Write($"Status core settings opened on \"{grid.DisplayName}\": {cores.Count} status core(s), screens: " +
                      (screens.Count == 0 ? "none" : string.Join(", ", screens.Select(s => $"\"{s.Label}\" {s.Width}x{s.Height}"))) + ".");
        }
        return new StatusGrid(gridEntity, grid.DisplayName.ToString(), position, speed, cores, screens);
    }

    private static string NameOf(CubeBlockComponent b, string fallback)
    {
        try
        {
            string? name = (b as FunctionalBlockComponent)?.DisplayName.ToString();
            return string.IsNullOrWhiteSpace(name) ? fallback : name;
        }
        catch
        {
            return fallback;
        }
    }
}
