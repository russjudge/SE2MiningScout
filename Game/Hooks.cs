using System.Reflection;
using HarmonyLib;
using Keen.Game2.Client.UI.TerminalScreen;
using Keen.VRage.DCS.Scenes;
using SE2Core;

namespace SE2MiningScout.Game;

/// <summary>
/// The plugin's features and every game hook/member each one needs. SE2Core checks everything exists
/// before patching, then patches only complete features (one ON/OFF log line each).
///
///   Block      - the Scout Core block, added to the game's world definitions as they load.
///   Autopilot  - Scene.Tick postfix: server tick flies the ship + scans ore, client tick lists asteroids.
///   Tab        - "Mining Scout" sub-tab in the terminal of a ship with a Scout Core (settings + Start/Return/Stop).
///   Markers    - GPS markers for ore finds (public API, no patch).
///   Hud        - one status line on screen while the scout is busy, plus the hotkeys.
/// </summary>
[FeatureDeclarations]
internal static class Hooks
{
    public static Feature Block = null!, Autopilot = null!, Tab = null!, Markers = null!, Hud = null!;

    internal static PropertyInfo? SubScreensProperty;
    internal static FieldInfo? SubScreenHeaderField;

    public static void Declare()
    {
        Block = Feature.Define("Scout Core block", ScoutBlock.Declare);

        Autopilot = Feature.Define("Scout autopilot", f =>
        {
            f.Postfix(typeof(Scene), "Tick", typeof(Hooks), nameof(SceneTickPostfix));
        });

        Tab = Feature.Define("Mining Scout terminal tab", f =>
        {
            f.Postfix(typeof(TerminalScreenViewModel), ".ctor", typeof(Hooks), nameof(TerminalCtorPostfix), allOverloads: true);
            SubScreensProperty = f.NeedProperty(typeof(TerminalScreenViewModel), "SubScreens");
            SubScreenHeaderField = f.NeedField(typeof(TerminalSubScreen), "<LocalizedHeader>k__BackingField");
        }, Autopilot, Block);

        Markers = Feature.Define("Ore GPS markers", _ => { }, Autopilot);

        Hud = Feature.Define("HUD status and hotkeys", _ => { }, Autopilot);
    }

    /// <summary>Engine thread, 1 Hz (called by the plugin's pump).</summary>
    public static void Tick()
    {
        Hud.Run(ScoutHud.EnsureInstalled);
    }

    /// <summary>Every scene tick (client, server and others). Must stay cheap for scenes that aren't ours.</summary>
    private static void SceneTickPostfix(Scene __instance)
    {
        var server = Sessions.Server;
        if (server != null && ReferenceEquals(__instance, server.Scene))
        {
            Autopilot.Run(() => ServerScout.Tick(server));
            return;
        }
        var client = Sessions.Client;
        if (client != null && ReferenceEquals(__instance, client.Scene))
            Autopilot.Run(() => ClientScout.Tick(client));
    }

    private static void TerminalCtorPostfix(TerminalScreenViewModel __instance)
    {
        Tab.Run(() => ScoutTab.AddTo(__instance));
    }
}
