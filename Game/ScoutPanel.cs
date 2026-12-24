using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Keen.VRage.DCS.Components;
using SE2Core;

namespace SE2MiningScout.Game;

/// <summary>A Scout Core's settings on the terminal's Control page: the scouts' parameters, buttons for this ship and
/// for all scouts, and live status. UI thread.</summary>
internal sealed class ScoutPanel : UserControl
{
    private readonly Entity _grid;
    private readonly SharedSettings _settings = new();
    private readonly TextBlock _notice = Ui.Text("", 14, FontWeight.SemiBold, wrap: true);
    private readonly TextBlock _fleet = Ui.Text("", 14, wrap: true);
    private readonly TextBlock _headline = Ui.Text("", 18, FontWeight.SemiBold, wrap: true);
    private readonly TextBlock _detail = Ui.Text("", 14, wrap: true);
    private readonly TextBlock _ship = Ui.Text("", 14, wrap: true);
    private readonly Button _start, _home, _stop, _startAll, _homeAll, _stopAll;
    private readonly DispatcherTimer _timer;

    public ScoutPanel(Entity grid)
    {
        _grid = grid;
        _start = Ui.Button("Start survey", Hooks.Tab, () => Send(ScoutCommandKind.Start, _grid));
        _home = Ui.Button("Return home", Hooks.Tab, () => Send(ScoutCommandKind.ReturnHome, _grid));
        _stop = Ui.Button("Stop (hold here)", Hooks.Tab, () => Send(ScoutCommandKind.Stop, _grid));
        _startAll = Ui.Button("Start all nearby", Hooks.Tab, () => Send(ScoutCommandKind.StartAll, _grid));
        _homeAll = Ui.Button("All return home", Hooks.Tab, () => Send(ScoutCommandKind.ReturnHome, null));
        _stopAll = Ui.Button("Stop all", Hooks.Tab, () => Send(ScoutCommandKind.Stop, null));

        var panel = Ui.Page("Mining Scout");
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
        Content = panel;

        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Background, (_, _) => Hooks.Tab.Run(Refresh));
        _timer.Stop();   // that constructor starts it
        AttachedToVisualTree += (_, _) =>
        {
            ScoutBus.View(this, _grid);
            _settings.Reload();
            _timer.Start();
            Hooks.Tab.Run(Refresh);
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
