using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Keen.Game2.Client.UI.TerminalScreen;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Localization;
using SE2Core;

namespace SE2MiningScout.Game;

/// <summary>Adds the "Mining Scout" sub-tab to a ship terminal's Grid category, if the ship has a Scout Core.</summary>
internal static class ScoutTab
{
    private const string TabId = "Grid/MiningScout";
    private static bool _logged;

    public static void AddTo(TerminalScreenViewModel vm)
    {
        var subs = vm.SubScreens;
        if (subs == null || subs.Any(s => s.Id.Value == TabId))
            return;
        var gridSub = subs.FirstOrDefault(s => s.Id.Value.StartsWith("Grid/", StringComparison.Ordinal));
        var grid = vm.Interacted?.TryGet<CubeBlockComponent>()?.Grid;
        if (gridSub == null || grid == null)
            return; // not a ship terminal
        if (!ScoutParts.HasCore(grid))
            return; // no Scout Core, no Mining Scout
        Entity gridEntity = grid.Entity;

        var tab = new TerminalSubScreen(gridSub.Category, new TerminalScreenId(TabId), LocKey.FromString("Mining Scout"),
            true, typeof(ScoutTabView), self => CreateContent(self, gridEntity));
        Hooks.SubScreenHeaderField?.SetValue(tab, "Mining Scout");
        Hooks.SubScreensProperty!.SetValue(vm, subs.Append(tab).ToArray());
        if (!_logged)
        {
            _logged = true;
            Log.Write($"Terminal tab added (next to {gridSub.Id.Value}).");
        }
    }

    private static object? CreateContent(TerminalSubScreen self, Entity grid)
    {
        if (Dispatcher.UIThread.CheckAccess())
            return new ScoutTabView(grid);
        // Avalonia controls must be built on the UI thread.
        Dispatcher.UIThread.Post(() => Hooks.Tab.Run(() => self.SetContent(new ScoutTabView(grid))));
        return null;
    }
}

/// <summary>The tab's content: the scouts' parameters, buttons for this ship and for all scouts, and live status.</summary>
internal sealed class ScoutTabView : UserControl
{
    private readonly Entity _grid;
    private readonly SharedSettings _settings = new();
    private readonly TextBlock _notice = Ui.Text("", 14, FontWeight.SemiBold, wrap: true);
    private readonly TextBlock _fleet = Ui.Text("", 14);
    private readonly TextBlock _headline = Ui.Text("", 20, FontWeight.SemiBold);
    private readonly TextBlock _detail = Ui.Text("", 14);
    private readonly TextBlock _ship = Ui.Text("", 14);
    private readonly Button _start, _home, _stop, _startAll, _homeAll, _stopAll;
    private readonly DispatcherTimer _timer;

    public ScoutTabView(Entity grid)
    {
        _grid = grid;
        _start = Ui.Button("Start survey", Hooks.Tab, () => Send(ScoutCommandKind.Start, _grid));
        _home = Ui.Button("Return home", Hooks.Tab, () => Send(ScoutCommandKind.ReturnHome, _grid));
        _stop = Ui.Button("Stop (hold here)", Hooks.Tab, () => Send(ScoutCommandKind.Stop, _grid));
        _startAll = Ui.Button("Start all nearby", Hooks.Tab, () => Send(ScoutCommandKind.StartAll, _grid));
        _homeAll = Ui.Button("All return home", Hooks.Tab, () => Send(ScoutCommandKind.ReturnHome, null));
        _stopAll = Ui.Button("Stop all", Hooks.Tab, () => Send(ScoutCommandKind.Stop, null));

        var panel = new StackPanel { Margin = new Thickness(28, 20), Spacing = 10, MaxWidth = 720, HorizontalAlignment = HorizontalAlignment.Left };
        panel.Children.Add(Ui.Text("MINING SCOUT", 24, FontWeight.Bold));
        panel.Children.Add(Ui.Text("The Scout Core flies the ship, and the Ore Detector finds the ore; the ship needs both. Press Start and it flies to every asteroid " +
                                   "within range of where it is now, geotags the ore, then comes back here - early if fuel runs " +
                                   "low or it takes damage. Several scouts share the work: each takes its own direction, and no two " +
                                   "visit the same asteroid. The settings below are for all of them, and for the mining drones too.", 14, wrap: true));
        panel.Children.Add(_ship);
        _settings.AddTo(panel);
        panel.Children.Add(Ui.Section("This ship"));
        panel.Children.Add(Ui.Buttons(_start, _home, _stop));
        panel.Children.Add(_notice);
        panel.Children.Add(_headline);
        panel.Children.Add(_detail);
        panel.Children.Add(Ui.Section("All scouts"));
        panel.Children.Add(Ui.Buttons(_startAll, _homeAll, _stopAll));
        panel.Children.Add(_fleet);
        panel.Children.Add(Ui.Text($"While scouts or mining drones are out: {ScoutHud.HomeKeyLabel} = all return home, {ScoutHud.StopKeyLabel} = all stop and hold position.", 13, wrap: true));

        Content = new ScrollViewer { Content = panel, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Background, (_, _) => Hooks.Tab.Run(Refresh));
        AttachedToVisualTree += (_, _) =>
        {
            ScoutBus.View(this, _grid);
            _settings.Reload();
            _timer.Start();
            Refresh();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            ScoutBus.Unview(this);
            _timer.Stop();
            _settings.SaveIfDirty(force: true);
        };
    }

    /// <param name="grid">This ship, as a scout; null = all scouts.</param>
    private void Send(ScoutCommandKind kind, Entity? grid)
    {
        _settings.SaveIfDirty(force: true);
        ScoutBus.UiCommands.Enqueue(new UiCommand(kind, grid, Drones.AllScouts));
    }

    private void Refresh()
    {
        _settings.SaveIfDirty(force: false);
        var fleet = ScoutBus.Fleet;
        var viewed = ScoutBus.Viewed;
        if (!ReferenceEquals(viewed.Grid, _grid))
            viewed = ViewedShip.None;
        _ship.Text = viewed.Info;

        var me = viewed.Scout > 0 ? fleet.Scouts.FirstOrDefault(s => s.Number == viewed.Scout) : null;
        _headline.Text = me == null ? "Ready" : fleet.Scouts.Count > 1 ? $"Scout {me.Number}: {me.Headline}" : me.Headline;
        _detail.Text = me == null ? "" : $"{me.Detail}\nSurveyed {me.Surveyed} of {me.Share} asteroid(s), ore markers: {me.MarkerCount}" +
                                         (double.IsNaN(me.FuelPercent) ? "" : $", fuel {me.FuelPercent:0}%");
        bool flying = me is { Flying: true };
        _start.IsEnabled = !flying;
        _home.IsEnabled = flying && me!.Phase != ScoutPhase.Returning;
        _stop.IsEnabled = flying;

        var notice = ScoutBus.Notice;
        _notice.Text = notice.Text;
        _notice.IsVisible = notice.Text.Length > 0 && (DateTime.UtcNow - notice.At).TotalSeconds < 30;

        ((TextBlock)_startAll.Content!).Text = $"Start all nearby ({viewed.ReadyNearby})";
        _startAll.IsEnabled = viewed.ReadyNearby > 0;
        _homeAll.IsEnabled = fleet.Scouts.Any(s => s.Flying && s.Phase != ScoutPhase.Returning);
        _stopAll.IsEnabled = fleet.Flying > 0;
        _fleet.Text = fleet.Scouts.Count == 0 ? $"No scouts out. {viewed.ReadyNearby} ready within {ScoutBus.FleetRange:0} m."
            : $"{fleet.Flying} of {fleet.Scouts.Count} out - surveyed {fleet.Surveyed} of {fleet.InRange} asteroid(s), ore markers: {fleet.MarkerCount}\n" +
              string.Join("\n", fleet.Scouts.Select(ScoutHud.Line));
    }
}
