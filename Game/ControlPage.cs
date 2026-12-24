using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel;
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel.Views;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.Multiplayer.SecureIds;
using SE2Core;
using Vector3D = Keen.VRage.Library.Mathematics.Vector3D;

namespace SE2MiningScout.Game;

/// <summary>
/// The settings of the plugin's blocks on the terminal's Control page, under the game's own settings of the selected
/// block (its name, on/off and so on): select a Scout Core, a Mining Core or a Mining Scout Status Core there and its
/// settings show. The terminal knows the block by an id only the server can resolve, so it goes UI -> server tick (the
/// block, its grid's name and place) -> client tick (the client's grid of that name there) -> UI (the panel for it).
/// </summary>
internal static class ControlPage
{
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    /// <summary>The server gives up on a selected block it can't find after this many tries (half a second apart).</summary>
    private const int MaxTries = 10;
    private static double _nextServerTry;
    private static object? _triedKey;
    private static int _tries;
    private static bool _logged, _notFoundLogged, _unresolvedLogged;

    /// <summary>UI thread, as the game builds its Control page: puts the panel below the list of the block's own settings.</summary>
    public static void AddTo(BlockControlsScreen screen)
    {
        var scroll = (screen.Content as Panel)?.Children.OfType<ScrollViewer>().FirstOrDefault();
        if (scroll?.Content is not Control list)
        {
            Log.Write("The terminal's Control page is laid out differently than expected: the Mining Scout blocks' settings can't be shown.");
            return;
        }
        var host = new CorePanelHost(screen);
        if (list is Panel shared)
            shared.Children.Add(host);   // another plugin got here first
        else
        {
            scroll.Content = null;
            var both = new StackPanel();
            both.Children.Add(list);
            both.Children.Add(host);
            scroll.Content = both;
        }
        if (!_logged)
        {
            _logged = true;
            Log.Write("Settings panel added to the terminal's Control page.");
        }
    }

    /// <summary>Server tick: where the selected block is.</summary>
    public static void ServerTick(Session server)
    {
        if (ScoutBus.SelectedCore is not { } selected)
        {
            _triedKey = null;   // selecting it again tries afresh
            return;
        }
        if (ScoutBus.CoreWhere is { } where && Equals(where.Key, selected.Key))
            return;   // answered
        double now = Clock.Elapsed.TotalSeconds;
        if (now < _nextServerTry)
            return;
        _nextServerTry = now + 0.5;
        if (!Equals(selected.Key, _triedKey))
            (_triedKey, _tries) = (selected.Key, 0);
        if (_tries >= MaxTries || selected.Key is not EntityId id)
            return;   // given up on this one: select it again to try again
        _tries++;
        var entity = server.SessionComponents.Components.OfType<ISecureEntityIds>().FirstOrDefault()?.TryGetEntity(id, null);
        if (entity?.TryGet<CubeBlockComponent>() is not { } block || block.Grid is not { } grid)
        {
            // Not there (yet): tried again shortly. A removed block makes the game log a line for each try, hence the limit.
            if (_tries == MaxTries && !_unresolvedLogged)
            {
                _unresolvedLogged = true;
                Log.Write($"Control page: the selected block ({selected.Kind}) couldn't be found in the simulation after {MaxTries} tries; its settings can't be shown.");
            }
            return;
        }
        ShipControl.Origin(grid.Entity, out var position, out var speed);
        ScoutBus.CoreWhere = new CoreWhere(selected.Key, grid.DisplayName.ToString(), position, speed, StatusCores.CellOf(block));
    }

    /// <summary>Client tick: the client's grid the selected block is on.</summary>
    public static void ClientTick(Session client)
    {
        if (ScoutBus.SelectedCore is not { } selected || ScoutBus.CoreWhere is not { } where || !Equals(where.Key, selected.Key))
            return;
        if (ScoutBus.CoreFound is { } found && Equals(found.Key, selected.Key))
            return;
        // The nearest grid of that name, and of those the nearest that has this very core at that cell (two ships of the
        // same name can sit close together, docked side by side).
        double reach = 10 + where.Speed * 2, reachWithCore = reach;
        Entity? best = null, bestWithCore = null;
        var definition = DefinitionOf(selected.Kind);
        foreach (var e in client.GetEntitiesOfType<CubeGridComponent>())
        {
            try
            {
                if (e.TryGet<CubeGridComponent>() is not { } grid || grid.DisplayName.ToString() != where.GridName)
                    continue;
                ShipControl.Origin(e, out var at, out _);
                double d = Vector3D.Distance(at, where.Position);
                if (d < reach)
                    (reach, best) = (d, e);
                if (d < reachWithCore && HasBlockAt(grid, definition, where.Cell))
                    (reachWithCore, bestWithCore) = (d, e);
            }
            catch
            {
                // Just being unloaded.
            }
        }
        best = bestWithCore ?? best;
        if (best != null)
        {
            ScoutBus.CoreFound = new CoreFound(selected.Key, best, where.GridName, where.Cell);
            return;
        }
        if (!_notFoundLogged)
        {
            _notFoundLogged = true;
            Log.Write($"Control page: the selected block's grid \"{where.GridName}\" isn't where the server has it; asking again.");
        }
        if (ReferenceEquals(ScoutBus.CoreWhere, where))
            ScoutBus.CoreWhere = null;   // it moved on: the server looks again (unless it has already answered for another block)
    }

    private static Guid DefinitionOf(CoreKind kind) => kind switch
    {
        CoreKind.Scout => CoreBlocks.ScoutCoreId,
        CoreKind.Miner => CoreBlocks.MiningCoreId,
        _ => CoreBlocks.StatusCoreId,
    };

    private static bool HasBlockAt(CubeGridComponent grid, Guid definition, Cell cell)
    {
        bool found = false;
        grid.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
        {
            if (!found && b.Definition?.Guid == definition && StatusCores.CellOf(b) == cell)
                found = true;
        }, false);
        return found;
    }

    /// <summary>Which of ours a block definition is.</summary>
    public static CoreKind? KindOf(Guid definition) =>
        definition == CoreBlocks.ScoutCoreId ? CoreKind.Scout
        : definition == CoreBlocks.MiningCoreId ? CoreKind.Miner
        : definition == CoreBlocks.StatusCoreId ? CoreKind.Status
        : null;
}

/// <summary>
/// Sits below the game's settings on the Control page. While one of the plugin's blocks is the whole selection, it
/// holds that block's settings panel; otherwise it is empty and hidden. UI thread.
/// </summary>
internal sealed class CorePanelHost : UserControl
{
    private readonly BlockControlsScreen _screen;
    private readonly DispatcherTimer _timer;
    private readonly TextBlock _waiting = Ui.Text("Reading this block...", 14);
    private SelectedCore? _selected;
    private object? _shownFor;

    public CorePanelHost(BlockControlsScreen screen)
    {
        _screen = screen;
        IsVisible = false;
        Margin = new Thickness(0, 6, 0, 12);
        HorizontalAlignment = HorizontalAlignment.Stretch;
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Background, (_, _) => Hooks.Tab.Run(Refresh));
        _timer.Stop();   // that constructor starts it
        AttachedToVisualTree += (_, _) =>
        {
            _timer.Start();
            Hooks.Tab.Run(Refresh);
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _timer.Stop();
            Show(null);
        };
    }

    /// <summary>The selected block if it is one of ours and nothing else is selected, and its panel is switched on.</summary>
    private SelectedCore? Selection()
    {
        if (_screen.DataContext is not ControlPanelViewModel vm || vm.BlockTerminalSelection is not { Count: 1 } picked ||
            picked[0] is not ControlPanelEntityViewModel block || block.VisualsDetailModel?.BlockDefinition is not { } definition)
            return null;
        var kind = ControlPage.KindOf(definition.Guid);
        bool on = kind switch
        {
            CoreKind.Scout => Hooks.Tab.On,
            CoreKind.Miner => Hooks.DroneTab.On,
            CoreKind.Status => Hooks.StatusPage.On,
            _ => false,
        };
        return on ? new SelectedCore(block.Model.EntityId, kind!.Value) : null;
    }

    private void Refresh()
    {
        var now = Selection();
        if (now == null)
        {
            Show(null);
            return;
        }
        if (_selected == null || !Equals(_selected.Key, now.Key))
        {
            Show(null);   // another block: not a moment on the last one's panel
            _selected = now;
            ScoutBus.CoreWhere = null;
            ScoutBus.SelectedCore = now;
        }
        IsVisible = true;
        if (Equals(_shownFor, now.Key))
            return;
        if (ScoutBus.CoreFound is not { } found || !Equals(found.Key, now.Key) || found.Grid is not Entity grid)
        {
            Content = _waiting;
            return;
        }
        _shownFor = now.Key;
        Content = now.Kind switch
        {
            CoreKind.Scout => new ScoutPanel(grid),
            CoreKind.Miner => new MinerPanel(grid, found.GridName),
            _ => new StatusPanel(grid, found.Cell),
        };
    }

    /// <summary>Nothing of ours selected (or the page went away): no panel, and the ticks can stop looking.</summary>
    private void Show(object? content)
    {
        Content = content;   // a panel that goes keeps what was changed in it
        IsVisible = content != null;
        _shownFor = null;
        if (_selected != null && ReferenceEquals(ScoutBus.SelectedCore, _selected))
        {
            ScoutBus.SelectedCore = null;
            ScoutBus.CoreWhere = null;
            ScoutBus.CoreFound = null;
        }
        _selected = null;
    }
}
