using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using SE2Core;

namespace SE2MiningScout.Game;

/// <summary>Small helpers both terminal pages build their controls with. UI thread.</summary>
internal static class Ui
{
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
/// controls for a terminal page. Both pages show them; what one changes, the other loads when it is shown. UI thread.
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
        _damage = new CheckBox { IsChecked = s.ReturnOnDamage, Content = Ui.Text("Return home if the ship takes damage", 14) };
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
