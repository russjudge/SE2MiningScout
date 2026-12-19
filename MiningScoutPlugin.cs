using Keen.VRage.Core;
using Keen.VRage.Core.Plugins;
using Keen.VRage.Library.Utils;
using SE2Core;

namespace SE2MiningScout;

/// <summary>
/// SE2 prototype: MiningScout.
///
/// The Scout Core (a small block this plugin adds, see Game\ScoutBlock.cs) together with an Ore Detector
/// turns a ship into a mining scout: from the terminal's "Mining Scout" tab, which only ships with a
/// Scout Core have, the player sets a range, marker prefix/colour and fuel threshold and presses Start. The server tick then flies
/// the ship (the same control input a pilot gives, so thrusters/gyros/fuel are real) to every asteroid
/// in range, scans each with the game's ore-deposit query, and the client places GPS markers. It flies
/// home when everything is surveyed, fuel is low or the ship is damaged. Several ships can be out at once: they
/// share the asteroids (SurveyBoard) and give way to each other (Traffic). Logic lives in ScoutMission /
/// Navigator / FlightController (plain data); Game\ holds the hooks and every game read/write.
///
/// Layout (keeps game updates cheap - see the skill's "Surviving game updates"):
///   Game\      the ONLY code that touches the game: feature declarations + hooks (Game\Hooks.cs)
///              and reads/writes of game state. A game update means fixing this folder.
///   *.cs       the prototype's own logic, on plain data. No Keen.* namespaces except math.
///   Content\   the Scout Core's definitions, models and icon, deployed beside the DLL.
///   Art\       the Blender script and the converter those are made with. Not part of the plugin.
///   SE2Core\   shared core, vendored from the skill (log, sessions, features, compat). Don't edit.
///
/// Load: SpaceEngineers2.exe "-plugins:C:\path\to\SE2MiningScout.dll"
/// Log:  %APPDATA%\SpaceEngineers2\MiningScout\MiningScout*.log
/// </summary>
public class MiningScoutPlugin : IPlugin, IDisposable
{
    private readonly Timer _timer;
    private bool _installed;
    private int _tickQueued;
    private volatile bool _disposed;

    public MiningScoutPlugin(PluginHost host)
    {
        // Keep the constructor tiny. The game relaunches itself once at startup, so this runs in
        // a bootstrapper process too, long before the engine or Avalonia exist. Never patch,
        // bind ports or touch game/Avalonia types here.
        Log.Init("MiningScout");
        Log.Write("Plugin loaded.");
        _timer = new Timer(_ => Pump(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1));
    }

    private void Pump()
    {
        try
        {
            // Only the process that brings up the engine gets past this check.
            if (!_disposed && VRageCore.HasValue)
            {
                if (!_installed)
                {
                    _installed = true;
                    // Declares every feature, checks all its game hooks/members exist, then patches
                    // only the features that are complete. Logs one ON/OFF line per feature.
                    try { Feature.InstallAll(new HarmonyLib.Harmony("se2.MiningScout".ToLowerInvariant())); }
                    catch (Exception ex) { Log.Write($"Install failed: {ex}"); }
                }

                // Game state is only safe to touch on the engine thread: queue a 1 Hz tick there.
                if (Interlocked.CompareExchange(ref _tickQueued, 1, 0) == 0)
                {
                    Singleton<VRageCore>.Instance.UpdateQueue.Enqueue(() =>
                    {
                        Interlocked.Exchange(ref _tickQueued, 0);
                        if (_disposed)
                            return;
                        try { Sessions.Refresh(); }
                        catch (Exception ex) { Log.Write($"Session refresh failed: {ex.Message}"); }
                        global::SE2MiningScout.Game.Hooks.Tick();
                    });
                }
            }
        }
        catch (Exception ex)
        {
            Log.Write($"Pump error: {ex.Message}");
        }
        Log.Flush();
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Dispose();
        Log.Close();
    }
}
