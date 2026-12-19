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
/// A small status panel (top left) while the scout is busy and for a while after, plus the two hotkeys.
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
    private static ScoutPhase _lastPhase = ScoutPhase.Idle;
    private static DateTime _phaseChanged = DateTime.MinValue;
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
            Log.Write($"HUD installed. Keys: {HomeKeyLabel} = return home, {StopKeyLabel} = stop.");
        }
        catch (Exception ex)
        {
            Log.Write($"HUD partly installed: {ex.Message}");
        }
        return true;
    }

    private static void Update()
    {
        var st = ScoutBus.Status;
        if (st.Phase != _lastPhase)
        {
            _lastPhase = st.Phase;
            _phaseChanged = DateTime.UtcNow;
        }
        bool show = st.Flying || (st.Phase != ScoutPhase.Idle && (DateTime.UtcNow - _phaseChanged).TotalSeconds < 20);
        _panel!.IsVisible = show;
        if (!show)
            return;
        string fuel = double.IsNaN(st.FuelPercent) ? "" : $"   Fuel {st.FuelPercent:0}%";
        _text!.Text = $"MINING SCOUT - {st.Headline}\n{st.Detail}\nSurveyed {st.Surveyed}/{st.Known}   Ore markers {st.MarkerCount}{fuel}" +
                      (st.Flying ? $"\n{HomeKeyLabel}: return home   {StopKeyLabel}: stop" : "");
    }

    private static void OnInput(InputDeviceManager dm)
    {
        Hooks.Hud.Run(() =>
        {
            var kb = dm.Keyboard;
            if (kb == null)
                return;
            bool home = kb.GetDigitalState(HomeKey), stop = kb.GetDigitalState(StopKey);
            if (ScoutBus.Status.Flying)
            {
                if (home && !_homeWasDown)
                    ScoutBus.UiCommands.Enqueue((ScoutCommandKind.ReturnHome, null));
                if (stop && !_stopWasDown)
                    ScoutBus.UiCommands.Enqueue((ScoutCommandKind.Stop, null));
            }
            _homeWasDown = home;
            _stopWasDown = stop;
        });
    }
}
