using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using SE2Core;

namespace SE2MiningScout.Game;

/// <summary>Small helpers the blocks' settings panels build their controls with. UI thread.</summary>
internal static class Ui
{
    /// <summary>A block's settings panel: a title, then the rest stacked below it. Sits under the game's own settings
    /// on the Control page, which scrolls it.</summary>
    public static StackPanel Page(string title)
    {
        var page = new StackPanel { Spacing = 10, MaxWidth = 720, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
        page.Children.Add(new Border { Height = 1, Background = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)), Margin = new Thickness(0, 0, 0, 4) });
        page.Children.Add(Text(title.ToUpperInvariant(), 18, FontWeight.Bold));
        return page;
    }

    /// <summary>One scout on one line: "2  Scout B   Flying to asteroid 2 of 5 - 812 m, 40 m/s   fuel 78%".</summary>
    public static string Line(ScoutStatus s) => $"{s.Number}  {Short(s.GridName, 24)}   {Short($"{s.Headline} - {s.Detail}", 90)}{Fuel(s.FuelPercent, "   fuel ")}";

    /// <summary>One miner on one line: "1  Miner A   Mining Iron - hole 2 of 7, 12 m deep   cargo 40%   fuel 78%".</summary>
    public static string Line(MinerStatus m) =>
        $"{m.Label}  {Short(m.GridName, 24)}   {Short($"{m.Headline} - {m.Detail}", 80)}   cargo {m.CargoPercent:0}%{Fuel(m.FuelPercent, "   fuel ")}";

    private static string Fuel(double percent, string label) => double.IsNaN(percent) ? "" : $"{label}{percent:0}%";

    private static string Short(string text, int length) => text.Length <= length ? text : text[..(length - 3)] + "...";

    public static TextBlock Text(string text, double size, FontWeight weight = FontWeight.Normal, bool wrap = false, Thickness? margin = null) => new()
    {
        Text = text,
        FontSize = size,
        FontWeight = weight,
        Foreground = Brushes.White,
        TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = margin ?? default,
    };

    /// <summary>An option button. Its label is plain text: the game's style for these shows the content as text, so a
    /// TextBlock there reads "Avalonia.Controls.TextBlock" (seen in game).</summary>
    public static RadioButton Radio(string group, string label, bool isChecked) =>
        new() { GroupName = group, Content = label, IsChecked = isChecked, FontSize = 14, Foreground = Brushes.White };

    /// <summary>An option button in a frame that lights up while it is the one picked: the game's style doesn't make that
    /// plain enough by itself (seen in game).</summary>
    public static Border Highlighted(RadioButton rb)
    {
        var box = new Border { CornerRadius = new CornerRadius(4), Padding = new Thickness(8, 3), BorderThickness = new Thickness(1), Child = rb };
        void Show()
        {
            bool on = rb.IsChecked == true;
            box.Background = on ? new SolidColorBrush(Color.FromArgb(70, 64, 192, 255)) : Brushes.Transparent;
            box.BorderBrush = on ? new SolidColorBrush(Color.FromRgb(64, 192, 255)) : Brushes.Transparent;
            rb.FontWeight = on ? FontWeight.Bold : FontWeight.Normal;
        }
        rb.PropertyChanged += (_, e) =>
        {
            if (e.Property == ToggleButton.IsCheckedProperty)
                Show();
        };
        Show();
        return box;
    }

    /// <summary>A tick box, labelled with plain text like <see cref="Radio"/>.</summary>
    public static CheckBox Check(string label, bool isChecked) =>
        new() { Content = label, IsChecked = isChecked, FontSize = 14, Foreground = Brushes.White };

    public static TextBlock Section(string title) => Text(title.ToUpperInvariant(), 13, FontWeight.Bold, margin: new Thickness(0, 10, 0, 0));

    public static StackPanel Row(Control a, Control b)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        row.Children.Add(a);
        row.Children.Add(b);
        return row;
    }

    public static StackPanel Buttons(params Button[] buttons)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        row.Children.AddRange(buttons);
        return row;
    }

    public static Slider Slider(double min, double max, double value) =>
        new() { Minimum = min, Maximum = max, Value = value, Width = 320, VerticalAlignment = VerticalAlignment.Center };

    /// <param name="feature">The feature the click runs under, so an error in it can't reach the game.</param>
    public static Button Button(string label, Feature feature, Action onClick)
    {
        var b = new Button { Content = Text(label, 15, FontWeight.SemiBold), Padding = new Thickness(18, 8), MinWidth = 150 };
        b.Click += (_, _) => feature.Run(onClick);
        return b;
    }

    public static double Snap(double v, double step) => Math.Round(v / step) * step;
}

/// <summary>
/// The settings scouts and miners share - range, marker name and colour, when to come home, cruise speed - as
/// controls for a settings panel. The Scout Core's and the Mining Core's panels both show them; what one changes, the
/// other loads when it is shown. UI thread.
/// </summary>
internal sealed class SharedSettings
{
    private static readonly string[] Swatches = { "#FFB000", "#FF4040", "#40FF60", "#40C0FF", "#C060FF", "#FFFFFF", "#FF80C0", "#FFFF40" };

    private readonly TextBlock _rangeLabel = Ui.Text("", 14), _speedLabel = Ui.Text("", 14), _fuelLabel = Ui.Text("", 14);
    private readonly Slider _range, _speed, _fuel;
    private readonly TextBox _prefix, _color;
    private readonly CheckBox _damage;
    private readonly Border _colorPreview;
    private readonly StackPanel _swatchRow;
    private DateTime _dirtySince = DateTime.MaxValue;
    private bool _loading = true;

    public SharedSettings()
    {
        var s = ScoutSettingsStore.Current;
        _range = Ui.Slider(ScoutSettings.MinRange, ScoutSettings.MaxRange, s.RangeMeters);
        _speed = Ui.Slider(ScoutSettings.MinCruise, ScoutSettings.MaxCruise, s.CruiseSpeed);
        _fuel = Ui.Slider(0, 95, s.ReturnFuelPercent);
        _prefix = new TextBox { Text = s.Prefix, Width = 220, HorizontalAlignment = HorizontalAlignment.Left };
        _color = new TextBox { Text = s.ColorHex, Width = 110 };
        _damage = Ui.Check("Return home if the ship takes damage", s.ReturnOnDamage);
        _colorPreview = new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(4), BorderBrush = Brushes.White, BorderThickness = new Thickness(1) };

        foreach (var c in new Control[] { _range, _speed, _fuel, _prefix, _color, _damage })
            c.PropertyChanged += (_, e) =>
            {
                if (e.Property == RangeBase.ValueProperty || e.Property == TextBox.TextProperty || e.Property == ToggleButton.IsCheckedProperty)
                    Changed();
            };

        _swatchRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var hex in Swatches)
        {
            ScoutSettings.TryParseColor(hex, out byte r, out byte g, out byte b);
            string pick = hex;
            var sw = new Button { Width = 28, Height = 28, Padding = new Thickness(0), Background = new SolidColorBrush(Color.FromRgb(r, g, b)) };
            sw.Click += (_, _) => _color.Text = pick;
            _swatchRow.Children.Add(sw);
        }
        _swatchRow.Children.Add(_color);
        _swatchRow.Children.Add(_colorPreview);
        _loading = false;
        UpdateLabels();
    }

    /// <summary>Adds the four sections to a page.</summary>
    public void AddTo(StackPanel panel)
    {
        panel.Children.Add(Ui.Section("Search range"));
        panel.Children.Add(Ui.Row(_range, _rangeLabel));
        panel.Children.Add(Ui.Section("GPS markers"));
        panel.Children.Add(Ui.Row(Ui.Text("Name prefix", 14), _prefix));
        panel.Children.Add(_swatchRow);
        panel.Children.Add(Ui.Section("Coming home"));
        panel.Children.Add(Ui.Row(_fuel, _fuelLabel));
        panel.Children.Add(_damage);
        panel.Children.Add(Ui.Section("Flight"));
        panel.Children.Add(Ui.Row(_speed, _speedLabel));
    }

    /// <summary>The page is shown (again): the other page may have changed them since.</summary>
    public void Reload()
    {
        if (_dirtySince != DateTime.MaxValue)
            return;   // changed here and not saved yet: these are the newer ones
        var s = ScoutSettingsStore.Current;
        _loading = true;
        try
        {
            _range.Value = s.RangeMeters;
            _speed.Value = s.CruiseSpeed;
            _fuel.Value = s.ReturnFuelPercent;
            _prefix.Text = s.Prefix;
            _color.Text = s.ColorHex;
            _damage.IsChecked = s.ReturnOnDamage;
        }
        finally
        {
            _loading = false;
        }
        UpdateLabels();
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
        _rangeLabel.Text = $"{Ui.Snap(_range.Value, 100):0} m";
        _speedLabel.Text = $"cruise at {Ui.Snap(_speed.Value, 5):0} m/s";
        _fuelLabel.Text = $"when fuel drops below {Ui.Snap(_fuel.Value, 5):0}%";
        _colorPreview.Background = ScoutSettings.TryParseColor(_color.Text, out byte r, out byte g, out byte b)
            ? new SolidColorBrush(Color.FromRgb(r, g, b)) : Brushes.Transparent;
    }

    /// <param name="force">Now; otherwise only once the player has stopped changing things for a moment.</param>
    public void SaveIfDirty(bool force)
    {
        if (_dirtySince == DateTime.MaxValue || (!force && (DateTime.UtcNow - _dirtySince).TotalSeconds < 0.6))
            return;
        _dirtySince = DateTime.MaxValue;
        ScoutSettingsStore.Save(new ScoutSettings
        {
            RangeMeters = Ui.Snap(_range.Value, 100),
            CruiseSpeed = Ui.Snap(_speed.Value, 5),
            ReturnFuelPercent = Ui.Snap(_fuel.Value, 5),
            ReturnOnDamage = _damage.IsChecked == true,
            Prefix = _prefix.Text ?? "",
            ColorHex = _color.Text ?? "",
        });
    }
}
