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

/// <summary>Adds the "Mining Drone" sub-tab to a ship terminal's Grid category, if the ship has a Mining Core.</summary>
internal static class MinerTab
{
    private const string TabId = "Grid/MiningDrone";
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
        if (!MinerParts.HasCore(grid))
            return; // no Mining Core, no Mining Drone
        Entity gridEntity = grid.Entity;
        string name = grid.DisplayName.ToString();

        var tab = new TerminalSubScreen(gridSub.Category, new TerminalScreenId(TabId), LocKey.FromString("Mining Drone"),
            true, typeof(MinerTabView), self => CreateContent(self, gridEntity, name));
        Hooks.SubScreenHeaderField?.SetValue(tab, "Mining Drone");
        Hooks.SubScreensProperty!.SetValue(vm, subs.Append(tab).ToArray());
        if (!_logged)
        {
            _logged = true;
            Log.Write($"Mining Drone tab added (next to {gridSub.Id.Value}).");
        }
    }

    private static object? CreateContent(TerminalSubScreen self, Entity grid, string name)
    {
        if (Dispatcher.UIThread.CheckAccess())
            return new MinerTabView(grid, name);
        // Avalonia controls must be built on the UI thread.
        Dispatcher.UIThread.Post(() => Hooks.DroneTab.Run(() => self.SetContent(new MinerTabView(grid, name))));
        return null;
    }
}

/// <summary>The tab's content: which ores this ship mines and how full it comes home, the settings it shares with
/// the scouts, buttons for this ship and for all mining drones, and live status.</summary>
internal sealed class MinerTabView : UserControl
{
    private readonly Entity _grid;
    private readonly SharedSettings _settings = new();
    private readonly TextBlock _notice = Ui.Text("", 14, FontWeight.SemiBold, wrap: true);
    private readonly TextBlock _fleet = Ui.Text("", 14);
    private readonly TextBlock _headline = Ui.Text("", 20, FontWeight.SemiBold);
    private readonly TextBlock _detail = Ui.Text("", 14, wrap: true);
    private readonly TextBlock _ship = Ui.Text("", 14);
    private readonly TextBlock _fullLabel = Ui.Text("", 14), _oreHint = Ui.Text("", 14, wrap: true);
    private readonly WrapPanel _ores = new() { Orientation = Orientation.Horizontal, MaxWidth = 700 };
    private readonly Dictionary<string, CheckBox> _oreBoxes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Slider _full;
    private readonly Button _start, _home, _stop, _homeAll, _stopAll;
    private readonly DispatcherTimer _timer;
    private IReadOnlyList<string>? _listed;
    private string _name;
    private DateTime _dirtySince = DateTime.MaxValue;
    private bool _loading = true;

    public MinerTabView(Entity grid, string name)
    {
        _grid = grid;
        _name = name;
        var mine = MinerSettingsStore.For(name);
        _full = Ui.Slider(MinerSettings.MinFull, 95, Math.Min(95, mine.FullPercent));
        _full.PropertyChanged += (_, e) =>
        {
            if (e.Property == RangeBase.ValueProperty)
                Changed();
        };

        _start = Ui.Button("Start mining", Hooks.DroneTab, () => Send(ScoutCommandKind.StartMiner, _grid));
        _home = Ui.Button("Return home", Hooks.DroneTab, () => Send(ScoutCommandKind.ReturnHome, _grid));
        _stop = Ui.Button("Stop (hold here)", Hooks.DroneTab, () => Send(ScoutCommandKind.Stop, _grid));
        _homeAll = Ui.Button("All return home", Hooks.DroneTab, () => Send(ScoutCommandKind.ReturnHome, null));
        _stopAll = Ui.Button("Stop all", Hooks.DroneTab, () => Send(ScoutCommandKind.Stop, null));

        var panel = new StackPanel { Margin = new Thickness(28, 20), Spacing = 10, MaxWidth = 720, HorizontalAlignment = HorizontalAlignment.Left };
        panel.Children.Add(Ui.Text("MINING DRONE", 24, FontWeight.Bold));
        panel.Children.Add(Ui.Text("The Mining Core flies the ship and works its drills. Tick the ores it should mine, dock the ship on a connector " +
                                   "and press Start: it undocks, flies to the nearest asteroid where that ore is tagged, mines it, and comes back " +
                                   "to dock and unload when its cargo is nearly full - again and again, until you stop it. With an Ore Detector " +
                                   "it also looks at asteroids nobody has tagged, and tags what it finds if it is ore it is after. " +
                                   "The ship needs a Mining Core, a ship drill, and thrusters in all six directions.", 14, wrap: true));
        panel.Children.Add(_ship);
        panel.Children.Add(Ui.Section("Ore to mine (this ship)"));
        panel.Children.Add(_ores);
        panel.Children.Add(_oreHint);
        panel.Children.Add(Ui.Section("Cargo (this ship)"));
        panel.Children.Add(Ui.Row(_full, _fullLabel));
        _settings.AddTo(panel);
        panel.Children.Add(Ui.Section("This ship"));
        panel.Children.Add(Ui.Buttons(_start, _home, _stop));
        panel.Children.Add(_notice);
        panel.Children.Add(_headline);
        panel.Children.Add(_detail);
        panel.Children.Add(Ui.Section("All mining drones"));
        panel.Children.Add(Ui.Buttons(_homeAll, _stopAll));
        panel.Children.Add(_fleet);
        panel.Children.Add(Ui.Text($"While scouts or mining drones are out: {ScoutHud.HomeKeyLabel} = all return home, {ScoutHud.StopKeyLabel} = all stop and hold position.", 13, wrap: true));

        Content = new ScrollViewer { Content = panel, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Background, (_, _) => Hooks.DroneTab.Run(Refresh));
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
            SaveIfDirty(force: true);
        };
        ListOres(ScoutBus.OreNames, mine);
        _loading = false;
        UpdateLabels();
    }

    /// <summary>One tick box per ore there is, and one for every ore this ship was set to that isn't among them.</summary>
    private void ListOres(IReadOnlyList<string> names, MinerSettings mine)
    {
        _listed = names;
        bool was = _loading;
        _loading = true;
        try
        {
            var chosen = _oreBoxes.Count > 0 ? Chosen() : mine.Ores;
            _ores.Children.Clear();
            _oreBoxes.Clear();
            foreach (var ore in names.Concat(chosen).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var box = new CheckBox
                {
                    Content = Ui.Text(ore, 14),
                    IsChecked = chosen.Contains(ore, StringComparer.OrdinalIgnoreCase),
                    MinWidth = 130,
                    Margin = new Thickness(0, 0, 10, 0),
                };
                box.PropertyChanged += (_, e) =>
                {
                    if (e.Property == ToggleButton.IsCheckedProperty)
                        Changed();
                };
                _oreBoxes[ore] = box;
                _ores.Children.Add(box);
            }
        }
        finally
        {
            _loading = was;
        }
    }

    private List<string> Chosen() => _oreBoxes.Where(b => b.Value.IsChecked == true).Select(b => b.Key).ToList();

    /// <param name="grid">This ship, as a miner; null = all mining drones.</param>
    private void Send(ScoutCommandKind kind, Entity? grid)
    {
        SaveIfDirty(force: true);
        ScoutBus.UiCommands.Enqueue(new UiCommand(kind, grid, Drones.AllMiners));
    }

    private void Changed()
    {
        if (_loading)
            return;
        _dirtySince = DateTime.UtcNow;
        UpdateLabels();
    }

    private void UpdateLabels()
    {
        _fullLabel.Text = $"come home when {Ui.Snap(_full.Value, 5):0}% full";
        int chosen = _oreBoxes.Count(b => b.Value.IsChecked == true);
        _oreHint.Text = _oreBoxes.Count == 0 ? "The list of ores isn't in yet..."
            : chosen == 0 ? "Nothing ticked: it waits at home."
            : "Ore counts as tagged where a GPS marker named after it lies on an asteroid (\"Iron\", or any prefix and \"Iron\"), whoever placed it.";
    }

    private void SaveIfDirty(bool force)
    {
        _settings.SaveIfDirty(force);
        if (_dirtySince == DateTime.MaxValue || (!force && (DateTime.UtcNow - _dirtySince).TotalSeconds < 0.6))
            return;
        _dirtySince = DateTime.MaxValue;
        MinerSettingsStore.Save(_name, new MinerSettings { Ores = Chosen(), FullPercent = Ui.Snap(_full.Value, 5) });
    }

    private void Refresh()
    {
        var viewed = ScoutBus.Viewed;
        if (!ReferenceEquals(viewed.Grid, _grid))
            viewed = ViewedShip.None;
        if (viewed.Name.Length > 0 && viewed.Name != _name)
        {
            // Renamed while the terminal is open: its settings go with it.
            _name = viewed.Name;
            _dirtySince = DateTime.MinValue;
        }
        SaveIfDirty(force: false);
        if (!ReferenceEquals(ScoutBus.OreNames, _listed))
            ListOres(ScoutBus.OreNames, MinerSettingsStore.For(_name));
        UpdateLabels();
        _ship.Text = viewed.MinerInfo;

        var fleet = ScoutBus.Miners;
        var me = viewed.Miner > 0 ? fleet.Miners.FirstOrDefault(m => m.Number == viewed.Miner) : null;
        _headline.Text = me == null ? "Ready" : fleet.Miners.Count > 1 ? $"Miner {me.Label}: {me.Headline}" : me.Headline;
        _detail.Text = me == null ? "" : $"{me.Detail}\nCargo {me.CargoPercent:0}% full, {me.Trips} load(s) brought home" +
                                         (double.IsNaN(me.FuelPercent) ? "" : $", fuel {me.FuelPercent:0}%");
        bool active = me is { Active: true };
        _start.IsEnabled = !active;
        _home.IsEnabled = active;
        _stop.IsEnabled = active;

        var notice = ScoutBus.Notice;
        _notice.Text = notice.Text;
        _notice.IsVisible = notice.Text.Length > 0 && (DateTime.UtcNow - notice.At).TotalSeconds < 30;

        _homeAll.IsEnabled = fleet.Active > 0;
        _stopAll.IsEnabled = fleet.Active > 0;
        _fleet.Text = fleet.Miners.Count == 0 ? "No mining drones at work."
            : $"{fleet.Active} of {fleet.Miners.Count} at work\n" + string.Join("\n", fleet.Miners.Select(ScoutHud.Line));
    }
}
