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

/// <summary>The tab's content: the Scout Core's parameters, the buttons, and live status.</summary>
internal sealed class ScoutTabView : UserControl
{
    private static readonly string[] Swatches = { "#FFB000", "#FF4040", "#40FF60", "#40C0FF", "#C060FF", "#FFFFFF", "#FF80C0", "#FFFF40" };

    private readonly Entity _grid;
    private readonly TextBlock _headline = Text("", 20, FontWeight.SemiBold);
    private readonly TextBlock _detail = Text("", 14);
    private readonly TextBlock _ship = Text("", 14);
    private readonly TextBlock _rangeLabel = Text("", 14), _speedLabel = Text("", 14), _fuelLabel = Text("", 14);
    private readonly Slider _range, _speed, _fuel;
    private readonly TextBox _prefix, _color;
    private readonly CheckBox _damage;
    private readonly Border _colorPreview;
    private readonly Button _start, _home, _stop;
    private readonly DispatcherTimer _timer;
    private DateTime _dirtySince = DateTime.MaxValue;
    private bool _loading = true;

    public ScoutTabView(Entity grid)
    {
        _grid = grid;
        var s = ScoutSettingsStore.Current;

        _range = MakeSlider(ScoutSettings.MinRange, ScoutSettings.MaxRange, s.RangeMeters);
        _speed = MakeSlider(ScoutSettings.MinCruise, ScoutSettings.MaxCruise, s.CruiseSpeed);
        _fuel = MakeSlider(0, 95, s.ReturnFuelPercent);
        _prefix = new TextBox { Text = s.Prefix, Width = 220, HorizontalAlignment = HorizontalAlignment.Left };
        _color = new TextBox { Text = s.ColorHex, Width = 110 };
        _damage = new CheckBox { IsChecked = s.ReturnOnDamage, Content = Text("Return home if the ship takes damage", 14) };
        _colorPreview = new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(4), BorderBrush = Brushes.White, BorderThickness = new Thickness(1) };

        foreach (var c in new Control[] { _range, _speed, _fuel, _prefix, _color, _damage })
            c.PropertyChanged += (_, e) =>
            {
                if (e.Property == RangeBase.ValueProperty || e.Property == TextBox.TextProperty || e.Property == ToggleButton.IsCheckedProperty)
                    Changed();
            };

        var swatchRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var hex in Swatches)
        {
            ScoutSettings.TryParseColor(hex, out byte r, out byte g, out byte b);
            string pick = hex;
            var sw = new Button { Width = 28, Height = 28, Padding = new Thickness(0), Background = new SolidColorBrush(Color.FromRgb(r, g, b)) };
            sw.Click += (_, _) => _color.Text = pick;
            swatchRow.Children.Add(sw);
        }
        swatchRow.Children.Add(_color);
        swatchRow.Children.Add(_colorPreview);

        _start = MakeButton("Start survey", () => Send(ScoutCommandKind.Start));
        _home = MakeButton("Return home", () => Send(ScoutCommandKind.ReturnHome));
        _stop = MakeButton("Stop (hold here)", () => Send(ScoutCommandKind.Stop));

        var panel = new StackPanel { Margin = new Thickness(28, 20), Spacing = 10, MaxWidth = 720, HorizontalAlignment = HorizontalAlignment.Left };
        panel.Children.Add(Text("MINING SCOUT", 24, FontWeight.Bold));
        panel.Children.Add(Text("The Scout Core flies the ship, and the Ore Detector finds the ore; the ship needs both. Press Start and it flies to every asteroid " +
                                "within range of where it is now, geotags the ore, then comes back here - early if fuel runs " +
                                "low or it takes damage.", 14, wrap: true));
        panel.Children.Add(_ship);
        panel.Children.Add(Section("Search range"));
        panel.Children.Add(Row(_range, _rangeLabel));
        panel.Children.Add(Section("GPS markers"));
        panel.Children.Add(Row(Text("Name prefix", 14), _prefix));
        panel.Children.Add(swatchRow);
        panel.Children.Add(Section("Coming home"));
        panel.Children.Add(Row(_fuel, _fuelLabel));
        panel.Children.Add(_damage);
        panel.Children.Add(Section("Flight"));
        panel.Children.Add(Row(_speed, _speedLabel));
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Margin = new Thickness(0, 12, 0, 0) };
        buttons.Children.Add(_start);
        buttons.Children.Add(_home);
        buttons.Children.Add(_stop);
        panel.Children.Add(buttons);
        panel.Children.Add(new Border { Height = 8 });
        panel.Children.Add(_headline);
        panel.Children.Add(_detail);
        panel.Children.Add(Text($"While it flies: {ScoutHud.HomeKeyLabel} = return home, {ScoutHud.StopKeyLabel} = stop and hold position.", 13, wrap: true));

        Content = new ScrollViewer { Content = panel, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Background, (_, _) => Hooks.Tab.Run(Refresh));
        AttachedToVisualTree += (_, _) =>
        {
            ScoutBus.ViewedGrid = _grid;
            _timer.Start();
            Refresh();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            if (ReferenceEquals(ScoutBus.ViewedGrid, _grid))
                ScoutBus.ViewedGrid = null;
            _timer.Stop();
            SaveIfDirty(force: true);
        };
        _loading = false;
        UpdateLabels();
    }

    private void Send(ScoutCommandKind kind)
    {
        SaveIfDirty(force: true);
        ScoutBus.UiCommands.Enqueue((kind, kind == ScoutCommandKind.Start ? _grid : null));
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
        _rangeLabel.Text = $"{Snap(_range.Value, 100):0} m";
        _speedLabel.Text = $"cruise at {Snap(_speed.Value, 5):0} m/s";
        _fuelLabel.Text = $"when fuel drops below {Snap(_fuel.Value, 5):0}%";
        _colorPreview.Background = ScoutSettings.TryParseColor(_color.Text, out byte r, out byte g, out byte b)
            ? new SolidColorBrush(Color.FromRgb(r, g, b)) : Brushes.Transparent;
    }

    private void SaveIfDirty(bool force)
    {
        if (_dirtySince == DateTime.MaxValue || (!force && (DateTime.UtcNow - _dirtySince).TotalSeconds < 0.6))
            return;
        _dirtySince = DateTime.MaxValue;
        ScoutSettingsStore.Save(new ScoutSettings
        {
            RangeMeters = Snap(_range.Value, 100),
            CruiseSpeed = Snap(_speed.Value, 5),
            ReturnFuelPercent = Snap(_fuel.Value, 5),
            ReturnOnDamage = _damage.IsChecked == true,
            Prefix = _prefix.Text ?? "",
            ColorHex = _color.Text ?? "",
        });
    }

    private void Refresh()
    {
        SaveIfDirty(force: false);
        var st = ScoutBus.Status;
        _headline.Text = st.Phase == ScoutPhase.Idle && st.Headline == "Idle" ? "Ready" : st.Headline;
        var parts = new List<string>();
        if (st.Detail.Length > 0)
            parts.Add(st.Detail);
        if (st.Phase != ScoutPhase.Idle)
            parts.Add($"Surveyed {st.Surveyed} of {st.Known} asteroid(s) in range, ore markers: {st.MarkerCount}" +
                      (double.IsNaN(st.FuelPercent) ? "" : $", fuel {st.FuelPercent:0}%"));
        _detail.Text = string.Join("\n", parts);
        _ship.Text = ScoutBus.ViewedGridInfo;
        _start.IsEnabled = !st.Flying;
        _home.IsEnabled = st.Flying && st.Phase != ScoutPhase.Returning;
        _stop.IsEnabled = st.Flying;
    }

    private static double Snap(double v, double step) => Math.Round(v / step) * step;

    private static Slider MakeSlider(double min, double max, double value) =>
        new() { Minimum = min, Maximum = max, Value = value, Width = 320, VerticalAlignment = VerticalAlignment.Center };

    private static Button MakeButton(string label, Action onClick)
    {
        var b = new Button { Content = Text(label, 15, FontWeight.SemiBold), Padding = new Thickness(18, 8), MinWidth = 150 };
        b.Click += (_, _) => Hooks.Tab.Run(onClick);
        return b;
    }

    private static TextBlock Section(string title) => Text(title.ToUpperInvariant(), 13, FontWeight.Bold, margin: new Thickness(0, 10, 0, 0));

    private static StackPanel Row(Control a, Control b)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        row.Children.Add(a);
        row.Children.Add(b);
        return row;
    }

    private static TextBlock Text(string text, double size, FontWeight weight = FontWeight.Normal, bool wrap = false, Thickness? margin = null) => new()
    {
        Text = text,
        FontSize = size,
        FontWeight = weight,
        Foreground = Brushes.White,
        TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = margin ?? default,
    };
}
