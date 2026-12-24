using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Threading;
using Keen.VRage.Core.Input;
using Keen.VRage.Input;
using Keen.VRage.Library.Utils;
using SE2Core;

namespace SE2MiningScout.Game;

/// <summary>
/// A small status panel (top left) while scouts or mining drones are busy and for a while after, plus the two hotkeys.
/// While a Mining Scout Status Core shows the status on a display, the panel stays hidden; the hotkeys still work.
/// UI thread for the panel; the input callback only queues commands.
/// </summary>
internal static class ScoutHud
{
    private const string HomeKeyDefault = "Keyboard::NumpadDivide", StopKeyDefault = "Keyboard::NumpadMultiply";
    public static readonly string HomeKeyLabel = PluginKeys.Label("returnHome", HomeKeyDefault);
    public static readonly string StopKeyLabel = PluginKeys.Label("stop", StopKeyDefault);
    private static readonly DigitalInput HomeKey = PluginKeys.Get("returnHome", HomeKeyDefault);
    private static readonly DigitalInput StopKey = PluginKeys.Get("stop", StopKeyDefault);

    private static int _installState; // 0 = not yet, 1 = installing, 2 = done
    private static Border? _panel;
    private static TextBlock? _text;
    private const int MaxLines = 10;
    private static bool _homeWasDown, _stopWasDown;

    /// <summary>Engine thread, 1 Hz: install once the main window exists.</summary>
    public static void EnsureInstalled()
    {
        if (!UiReady.Check())
            return; // too early: touching Dispatcher.UIThread now would black-screen the game (see UiReady)
        if (Interlocked.CompareExchange(ref _installState, 1, 0) != 0)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            bool ok = false;
            Hooks.Hud.Run(() => ok = Install());
            Interlocked.Exchange(ref _installState, ok ? 2 : 0);
        });
    }

    private static bool Install()
    {
        var window = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        var layer = window == null ? null : OverlayLayer.GetOverlayLayer(window);
        if (layer == null)
            return false;
        _text = new TextBlock { Foreground = Brushes.White, FontSize = 15, TextWrapping = TextWrapping.NoWrap };
        _panel = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(170, 10, 14, 20)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(200, 255, 176, 0)),
            BorderThickness = new Thickness(2, 0, 0, 0),
            Padding = new Thickness(12, 8),
            Child = _text,
            IsHitTestVisible = false,
            IsVisible = false,
        };
        Canvas.SetLeft(_panel, 30);
        Canvas.SetTop(_panel, 140);
        layer.Children.Add(_panel);
        // From here on the panel exists: report success even if a later step fails, so it's never added twice.
        try
        {
            new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => Hooks.Hud.Run(Update)).Start();
            Singleton<InputDeviceManager>.Instance.OnBeforeProcessInput += OnInput;
            Log.Write($"HUD installed. Keys: {HomeKeyLabel} = all return home, {StopKeyLabel} = all stop.");
        }
        catch (Exception ex)
        {
            Log.Write($"HUD partly installed: {ex.Message}");
        }
        return true;
    }

    private static void Update()
    {
        var fleet = ScoutBus.Fleet;
        var miners = ScoutBus.Miners;
        var now = DateTime.UtcNow;
        int busy = fleet.Flying, working = miners.Active;
        bool scouts = busy > 0 || fleet.Scouts.Any(s => (now - s.Since).TotalSeconds < 20);
        // Miners work for hours: one that sits at home waiting isn't news for long.
        var shown = miners.Miners.Where(m => m.Out || (now - m.Since).TotalSeconds < 20).ToList();
        // While the world has a working Mining Scout Status Core, all this goes to it (and the screen it is set up on)
        // instead: the panel stays out of the way.
        _panel!.IsVisible = (scouts || shown.Count > 0) && !ScoutBus.StatusShowing;
        if (!_panel.IsVisible)
            return;
        var text = new List<string>();
        if (scouts)
            text.Add(ScoutText(fleet, busy));
        if (shown.Count == 1 && miners.Miners.Count == 1)
        {
            var m = shown[0];
            text.Add($"MINING DRONE - {m.Headline}\n{Short(m.Detail, 110)}\n{m.Ores}   Cargo {m.CargoPercent:0}%   Loads {m.Trips}{Fuel(m.FuelPercent, "   Fuel ")}");
        }
        else if (shown.Count > 0)
        {
            var lines = shown.Take(MaxLines).Select(Line).ToList();
            if (shown.Count > MaxLines)
                lines.Add($"... and {shown.Count - MaxLines} more");
            text.Add($"MINING DRONES - {working} at work, {miners.Miners.Sum(m => m.Trips)} load(s) brought home\n" + string.Join("\n", lines));
        }
        int all = busy + working;
        if (all > 0)
            text.Add($"{HomeKeyLabel}: {(all > 1 ? "all " : "")}return home   {StopKeyLabel}: {(all > 1 ? "all " : "")}stop");
        _text!.Text = string.Join("\n", text);
    }

    private static string ScoutText(FleetStatus fleet, int busy)
    {
        if (fleet.Scouts.Count == 1)
        {
            var st = fleet.Scouts[0];
            return $"MINING SCOUT - {st.Headline}\n{st.Detail}\nSurveyed {st.Surveyed}/{st.Share}   Ore markers {st.MarkerCount}{Fuel(st.FuelPercent, "   Fuel ")}";
        }
        var lines = fleet.Scouts.Take(MaxLines).Select(Line).ToList();
        if (fleet.Scouts.Count > MaxLines)
            lines.Add($"... and {fleet.Scouts.Count - MaxLines} more");
        return $"MINING SCOUTS - {busy} of {fleet.Scouts.Count} out\nSurveyed {fleet.Surveyed}/{fleet.InRange}   Ore markers {fleet.MarkerCount}\n" + string.Join("\n", lines);
    }

    /// <summary>One scout on one line: "2  Scout B   Flying to asteroid 2 of 5 - 812 m, 40 m/s   fuel 78%".</summary>
    public static string Line(ScoutStatus s) => $"{s.Number}  {Short(s.GridName, 24)}   {Short($"{s.Headline} - {s.Detail}", 90)}{Fuel(s.FuelPercent, "   fuel ")}";

    /// <summary>One miner on one line: "1  Miner A   Mining Iron - hole 2 of 7, 12 m deep   cargo 40%   fuel 78%".</summary>
    public static string Line(MinerStatus m) =>
        $"{m.Label}  {Short(m.GridName, 24)}   {Short($"{m.Headline} - {m.Detail}", 80)}   cargo {m.CargoPercent:0}%{Fuel(m.FuelPercent, "   fuel ")}";

    private static string Fuel(double percent, string label) => double.IsNaN(percent) ? "" : $"{label}{percent:0}%";

    private static string Short(string text, int length) => text.Length <= length ? text : text[..(length - 3)] + "...";

    private static void OnInput(InputDeviceManager dm)
    {
        Hooks.Hud.Run(() =>
        {
            var kb = dm.Keyboard;
            if (kb == null)
                return;
            bool home = kb.GetDigitalState(HomeKey), stop = kb.GetDigitalState(StopKey);
            if (ScoutBus.Busy > 0)
            {
                if (home && !_homeWasDown)
                    ScoutBus.UiCommands.Enqueue(new UiCommand(ScoutCommandKind.ReturnHome, null, Drones.Everyone));
                if (stop && !_stopWasDown)
                    ScoutBus.UiCommands.Enqueue(new UiCommand(ScoutCommandKind.Stop, null, Drones.Everyone));
            }
            _homeWasDown = home;
            _stopWasDown = stop;
        });
    }
}
