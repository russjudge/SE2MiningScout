using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Keen.VRage.DCS.Components;
using SE2Core;
using Vector3D = Keen.VRage.Library.Mathematics.Vector3D;

namespace SE2MiningScout.Game;

/// <summary>
/// A Mining Scout Status Core's settings on the terminal's Control page: which screen of its grid it shows on, the text
/// and background colours, the text size, and how it scrolls when the text doesn't fit - and what it is doing now. Every
/// change is sent to the server a moment after the player stops changing things. UI thread, but for the client tick.
/// </summary>
internal sealed class StatusPanel : UserControl
{
    private static readonly string[] TextSwatches = { "#FFFFFF", "#FFB000", "#40FF60", "#40C0FF", "#FF6060", "#FFFF60", "#C0C0C0" };
    private static readonly string[] BackSwatches = { "#0A0E14", "#000000", "#0A1A33", "#0A2A14", "#2A0A0A", "#303030", "#FFFFFF" };

    private readonly Entity _grid;
    private readonly Cell _core;
    private readonly string _group = Guid.NewGuid().ToString("N");
    private readonly StackPanel _screens = new() { Spacing = 4 };
    private readonly TextBlock _waiting = Ui.Text("Looking over this grid...", 14);
    private readonly TextBlock _sizeLabel = Ui.Text("", 14), _scrollLabel = Ui.Text("", 14);
    private readonly TextBlock _info = Ui.Text("", 14, FontWeight.SemiBold, wrap: true), _hearing = Ui.Text("", 14, wrap: true), _antenna = Ui.Text("", 14, wrap: true);
    private readonly Slider _size, _scroll;
    private readonly RadioButton _byPage, _byLine;
    private readonly ColorRow _text, _background;
    private readonly DispatcherTimer _timer;
    private (Cell Block, int Surface)? _screen;
    private string _screensKey = "";
    private bool _loading, _loaded;
    private DateTime _dirtySince = DateTime.MaxValue;

    /// <param name="grid">The client's grid the core is on.</param>
    /// <param name="core">The core's cell on it: the block selected on the Control page.</param>
    public StatusPanel(Entity grid, Cell core)
    {
        _grid = grid;
        _core = core;
        var look = new StatusLook();
        _text = new ColorRow(TextSwatches, look.TextColor);
        _background = new ColorRow(BackSwatches, look.BackgroundColor);
        _size = Ui.Slider(StatusLook.MinFontSize, StatusLook.MaxFontSize, look.FontSize);
        _scroll = Ui.Slider(StatusLook.MinScrollSeconds, StatusLook.MaxScrollSeconds, look.ScrollSeconds);
        _byPage = Ui.Radio(_group + "scroll", "A page at a time", look.ScrollByPage);
        _byLine = Ui.Radio(_group + "scroll", "A line at a time", !look.ScrollByPage);
        _text.Changed += Changed;
        _background.Changed += Changed;
        foreach (var c in new Control[] { _size, _scroll, _byPage })
            c.PropertyChanged += (_, e) =>
            {
                if (e.Property == RangeBase.ValueProperty || e.Property == ToggleButton.IsCheckedProperty)
                    Changed();
            };

        var panel = Ui.Page("Mining Scout Status Core");
        panel.Children.Add(Ui.Text("Shows what your scouts and mining drones are doing on a screen of this grid - an LCD panel, or one of a cockpit's " +
                                   "screens - instead of in the panel at the top left of your HUD. While this core is built and working, that panel stays hidden.", 14, wrap: true));
        panel.Children.Add(Ui.Text("It hears the drones by radio: this grid and each drone's ship need a working antenna, and the drone's antenna has to " +
                                   "reach this grid. A drone that is this same ship needs none. A drone it can't hear is listed with the last word it sent.", 14, wrap: true));
        panel.Children.Add(_waiting);
        panel.Children.Add(Ui.Section("Show the status on"));
        panel.Children.Add(_screens);
        panel.Children.Add(Ui.Section("Text"));
        panel.Children.Add(_text.Panel);
        panel.Children.Add(Ui.Row(_size, _sizeLabel));
        panel.Children.Add(Ui.Section("Background"));
        panel.Children.Add(_background.Panel);
        panel.Children.Add(Ui.Section("When it doesn't all fit"));
        panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Children = { Ui.Highlighted(_byPage), Ui.Highlighted(_byLine) } });
        panel.Children.Add(Ui.Row(_scroll, _scrollLabel));
        panel.Children.Add(Ui.Section("Now"));
        panel.Children.Add(_info);
        panel.Children.Add(_hearing);
        panel.Children.Add(_antenna);
        Content = panel;

        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Background, (_, _) => Hooks.StatusPage.Run(Refresh));
        _timer.Stop();   // that constructor starts it
        AttachedToVisualTree += (_, _) =>
        {
            ScoutBus.ViewStatus(this, _grid);
            DescribeSoon();
            _loaded = false;   // the setup may have changed meanwhile
            _timer.Start();
            Hooks.StatusPage.Run(Refresh);
        };
        DetachedFromVisualTree += (_, _) =>
        {
            SendIfDirty(force: true);
            ScoutBus.UnviewStatus(this);
            _timer.Stop();
        };
        UpdateLabels(null);
    }

    // ------------------------------------------------------------------ the client tick's part

    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static double _nextDescribe;
    private static volatile bool _describeNow;

    /// <summary>A panel came up: describe its grid at the next client tick.</summary>
    private static void DescribeSoon() => _describeNow = true;

    /// <summary>Client tick: the grid of the panel that is up - its status cores and screens - once a second.</summary>
    public static void DescribeTick()
    {
        if (ScoutBus.StatusGridOpen is not Entity grid)
            return;
        double now = Clock.Elapsed.TotalSeconds;
        if (now < _nextDescribe && !_describeNow)
            return;
        _describeNow = false;
        _nextDescribe = now + 1;
        try
        {
            ScoutBus.StatusViewed = StatusCores.Describe(grid);
        }
        catch
        {
            ScoutBus.StatusViewed = null; // the terminal is open on a grid that's gone
        }
    }

    // ------------------------------------------------------------------ the panel

    private void Changed()
    {
        if (_loading || !_loaded)
            return;   // what the server has for this core comes first
        _dirtySince = DateTime.UtcNow;
        UpdateLabels(Described());
    }

    private StatusGrid? Described() => ScoutBus.StatusViewed is { } d && ReferenceEquals(d.Grid, _grid) ? d : null;

    private void Refresh()
    {
        var grid = Described();
        if (grid == null)
        {
            _waiting.IsVisible = true;
            return;
        }
        ShowScreens(grid);
        // Just after a load the server may not have set this core up again yet: wait for it rather than show (and then
        // send) a blank setup.
        if (!_loaded && (View(grid) != null || !ScoutBus.StatusResuming))
        {
            _loaded = true;
            Load(grid);
        }
        _waiting.IsVisible = !_loaded;
        SendIfDirty(force: false);

        var view = View(grid);
        var block = grid.Cores.FirstOrDefault(c => c.Cell == _core);
        _info.Text = view != null ? view.Info
            : block == null ? "This Mining Scout Status Core isn't on this grid any more."
            : _screen == null ? $"No screen picked: pick one above to see the status (the HUD panel stays hidden while this core works). This core is {block.State}."
            : "Setting up...";
        _hearing.Text = view?.Hearing ?? "";
        _antenna.Text = view?.Antenna ?? "";
        _hearing.IsVisible = _hearing.Text.Length > 0;
        _antenna.IsVisible = _antenna.Text.Length > 0;
        UpdateLabels(grid);
    }

    private void ShowScreens(StatusGrid grid)
    {
        string key = string.Join("|", grid.Screens.Select(s => $"{s.Block}/{s.Surface}/{s.Label}"));
        if (key == _screensKey)
            return;
        _screensKey = key;
        _screens.Children.Clear();
        _screens.Children.Add(Ui.Highlighted(ScreenButton(null, "No screen")));
        foreach (var s in grid.Screens)
            _screens.Children.Add(Ui.Highlighted(ScreenButton((s.Block, s.Surface), $"{s.Label}   ({s.Width} x {s.Height})")));
        if (grid.Screens.Count == 0)
            _screens.Children.Add(Ui.Text("This grid has no screens. Build an LCD panel, or a cockpit with screens, on it.", 14, wrap: true));
    }

    private RadioButton ScreenButton((Cell Block, int Surface)? screen, string label)
    {
        var rb = Ui.Radio(_group + "screens", label, screen == _screen);
        rb.PropertyChanged += (_, e) =>
        {
            if (e.Property != ToggleButton.IsCheckedProperty || rb.IsChecked != true || screen == _screen)
                return;
            _screen = screen;
            Changed();
        };
        return rb;
    }

    /// <summary>The core's setup as the server has it, into the controls.</summary>
    private void Load(StatusGrid grid)
    {
        var view = View(grid);
        var look = view?.Setup.Look ?? new StatusLook();
        _loading = true;
        try
        {
            _screen = view == null ? null : (view.Setup.Display, view.Setup.Surface);
            _text.Hex = look.TextColor;
            _background.Hex = look.BackgroundColor;
            _size.Value = look.FontSize;
            _scroll.Value = look.ScrollSeconds;
            _byPage.IsChecked = look.ScrollByPage;
            _byLine.IsChecked = !look.ScrollByPage;
            _screensKey = "";   // rebuilt with this one ticked
            ShowScreens(grid);
        }
        finally
        {
            _loading = false;
        }
        _dirtySince = DateTime.MaxValue;
    }

    /// <summary>This core as the server sees it, if it is set up.</summary>
    private StatusCoreView? View(StatusGrid grid) => ScoutBus.StatusCores.FirstOrDefault(v =>
        v.Core == _core && v.GridName == grid.Name && Vector3D.Distance(v.Position, grid.Position) < 10 + grid.Speed * 2);

    private StatusLook Look() => new StatusLook
    {
        TextColor = _text.Hex.Trim(),
        BackgroundColor = _background.Hex.Trim(),
        FontSize = (float)Ui.Snap(_size.Value, 2),
        ScrollSeconds = Ui.Snap(_scroll.Value, 0.5),
        ScrollByPage = _byPage.IsChecked == true,
    }.Clamped();

    private void SendIfDirty(bool force)
    {
        if (_dirtySince == DateTime.MaxValue || (!force && (DateTime.UtcNow - _dirtySince).TotalSeconds < 0.6))
            return;
        if (Described() is not { } grid)
            return;
        if (!_text.Valid || !_background.Valid)
            return;   // a colour half typed: wait for the rest of it
        _dirtySince = DateTime.MaxValue;
        var setup = _screen is (Cell block, int surface) ? new StatusSetup(block, surface, Look()) : null;
        ScoutBus.StatusCommands.Enqueue(new StatusCommand(grid.Name, grid.Position, grid.Speed, _core, setup));
    }

    private void UpdateLabels(StatusGrid? grid)
    {
        float size = (float)Ui.Snap(_size.Value, 2);
        var screen = grid?.Screens.FirstOrDefault(s => _screen is (Cell b, int i) && s.Block == b && s.Surface == i);
        if (screen != null)
        {
            var (rows, columns) = StatusPager.Capacity(screen.Width, screen.Height, size, 8);
            _sizeLabel.Text = $"size {size:0} - about {rows} lines of {columns} characters on this screen";
        }
        else
            _sizeLabel.Text = $"size {size:0}";
        _scrollLabel.Text = $"every {Ui.Snap(_scroll.Value, 0.5):0.#} s";
    }
}

/// <summary>A row of colour swatches, a box for the colour as #RRGGBB, and a sample of it. UI thread.</summary>
internal sealed class ColorRow
{
    private readonly TextBox _hex;
    private readonly Border _sample;
    private readonly TextBlock _bad = Ui.Text("type it as #RRGGBB", 13);

    public ColorRow(IEnumerable<string> swatches, string initial)
    {
        _hex = new TextBox { Text = initial, Width = 110 };
        _sample = new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(4), BorderBrush = Brushes.White, BorderThickness = new Thickness(1) };
        Panel = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var hex in swatches)
        {
            ScoutSettings.TryParseColor(hex, out byte r, out byte g, out byte b);
            string pick = hex;
            var sw = new Button { Width = 28, Height = 28, Padding = new Thickness(0), Margin = new Thickness(0, 0, 6, 6), Background = new SolidColorBrush(Color.FromRgb(r, g, b)) };
            sw.Click += (_, _) => _hex.Text = pick;
            Panel.Children.Add(sw);
        }
        _hex.Margin = _sample.Margin = _bad.Margin = new Thickness(0, 0, 6, 6);
        Panel.Children.Add(_hex);
        Panel.Children.Add(_sample);
        Panel.Children.Add(_bad);
        _hex.PropertyChanged += (_, e) =>
        {
            if (e.Property != TextBox.TextProperty)
                return;
            Show();
            Changed?.Invoke();
        };
        Show();
    }

    public WrapPanel Panel { get; }
    public event Action? Changed;

    public string Hex
    {
        get => _hex.Text ?? "";
        set => _hex.Text = value;
    }

    /// <summary>The box holds a colour (not something half typed).</summary>
    public bool Valid => ScoutSettings.TryParseColor(_hex.Text, out _, out _, out _);

    private void Show()
    {
        bool valid = ScoutSettings.TryParseColor(_hex.Text, out byte r, out byte g, out byte b);
        _sample.Background = valid ? new SolidColorBrush(Color.FromRgb(r, g, b)) : Brushes.Transparent;
        _bad.IsVisible = !valid;
    }
}
