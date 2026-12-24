using Avalonia.Threading;
using Keen.VRage.Core.Input;
using Keen.VRage.Input;
using Keen.VRage.Library.Utils;
using SE2Core;

namespace SE2MiningScout.Game;

/// <summary>
/// The two hotkeys: all drones return home, all drones stop. The drones' status is shown only by a Mining Scout Status
/// Core on a screen of the player's choice; nothing is drawn over the player's view. The input callback only queues
/// commands.
/// </summary>
internal static class Hotkeys
{
    private const string HomeKeyDefault = "Keyboard::NumpadDivide", StopKeyDefault = "Keyboard::NumpadMultiply";
    public static readonly string HomeKeyLabel = PluginKeys.Label("returnHome", HomeKeyDefault);
    public static readonly string StopKeyLabel = PluginKeys.Label("stop", StopKeyDefault);
    private static readonly DigitalInput HomeKey = PluginKeys.Get("returnHome", HomeKeyDefault);
    private static readonly DigitalInput StopKey = PluginKeys.Get("stop", StopKeyDefault);

    private static int _installState; // 0 = not yet, 1 = installing, 2 = done
    private static bool _homeWasDown, _stopWasDown;

    /// <summary>Engine thread, 1 Hz: install once the main window exists (the game's input is up by then).</summary>
    public static void EnsureInstalled()
    {
        if (!UiReady.Check())
            return; // too early: touching Dispatcher.UIThread now would black-screen the game (see UiReady)
        if (Interlocked.CompareExchange(ref _installState, 1, 0) != 0)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            bool ok = false;
            Hooks.Keys.Run(() =>
            {
                Singleton<InputDeviceManager>.Instance.OnBeforeProcessInput += OnInput;
                Log.Write($"Hotkeys installed: {HomeKeyLabel} = all return home, {StopKeyLabel} = all stop.");
                ok = true;
            });
            Interlocked.Exchange(ref _installState, ok ? 2 : 0);
        });
    }

    private static void OnInput(InputDeviceManager dm)
    {
        Hooks.Keys.Run(() =>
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
