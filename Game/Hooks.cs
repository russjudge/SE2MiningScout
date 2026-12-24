using System.Reflection;
using HarmonyLib;
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel.Views;
using Keen.Game2.Game.SessionComponents;
using Keen.Game2.Simulation.RuntimeSystems.Saves;
using Keen.Game2.Simulation.WorldObjects.Tools.Voxels;
using Keen.VRage.Core;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Library.Filesystem.StorageManagers;
using Keen.VRage.Library.Utils;
using SE2Core;

namespace SE2MiningScout.Game;

/// <summary>
/// The plugin's features and every game hook/member each one needs. SE2Core checks everything exists
/// before patching, then patches only complete features (one ON/OFF log line each).
///
///   Block      - the Scout Core block, added to the game's world definitions as they load.
///   Autopilot  - Scene.Tick postfix: server tick flies the ships + scans ore.
///   Mining     - the mining drones, on the same server tick after the scouts. A feature of its own: a change to
///                the game's drills switches off mining only.
///   Client     - the same hook on the client's scene: lists asteroids, passes on commands. A feature of its own, so
///                errors in it can't switch off the autopilot while ships are flying.
///   Tab        - the blocks' settings on the terminal's Control page, under the game's own ones for the selected block
///                (ControlPage); the Scout Core's (settings + Start/Return/Stop) are this feature's.
///   DroneTab   - the Mining Core's settings there.
///   Markers    - GPS markers for ore finds (public API, no patch), with the game's icon for a marker the player places.
///   MarkerColour - that icon drawn in the markers' colour: a prefix on the HUD's GPSMarkerHelpers.DrawIcon and a postfix
///                on the GPS list's GPSMarkerViewModel.Icon swap it for a recoloured copy (MarkerIcons). Off, the
///                markers show the game's icon as it is.
///   Keys       - the two hotkeys: all drones return home, all stop (Hotkeys). Nothing is drawn over the player's view.
///   Saves      - what the scouts and miners are doing is kept with every save and picked up again when it is loaded
///                (see MissionSaves). Off, they stop at a load as before; nothing else changes.
///   Status     - Mining Scout Status Cores write the drones' status on a screen of their grid, by radio (StatusCores):
///                the only place it is shown. Off, the drones' status is only on the Scout and Mining Cores' Control pages.
///   StatusPage - the Mining Scout Status Core's settings there: its screen, colours, size, scrolling.
/// </summary>
[FeatureDeclarations]
internal static class Hooks
{
    public static Feature Block = null!, Autopilot = null!, Mining = null!, Client = null!, Tab = null!, DroneTab = null!, Markers = null!, MarkerColour = null!, Keys = null!, Saves = null!,
        Status = null!, StatusPage = null!;

    /// <summary>DrillComponent.GetShapeArgs(bool primary): the ball a drill clears and where it is, as the drill itself works it out.</summary>
    internal static MethodBase? DrillShape;

    public static void Declare()
    {
        Block = Feature.Define("Scout Core and Mining Core blocks", CoreBlocks.Declare);

        Autopilot = Feature.Define("Scout autopilot", f =>
        {
            f.Postfix(typeof(Scene), "Tick", typeof(Hooks), nameof(SceneTickPostfix));
        });

        Mining = Feature.Define("Mining drones", f =>
        {
            DrillShape = f.NeedMethod(typeof(DrillComponent), "GetShapeArgs", new[] { typeof(bool) });
        }, Autopilot);

        Client = Feature.Define("Asteroid list and commands", _ => { }, Autopilot);

        Tab = Feature.Define("Scout Core settings on the Control page",
            f => f.Postfix(typeof(BlockControlsScreen), ".ctor", typeof(Hooks), nameof(BlockControlsPostfix)), Client, Block);

        DroneTab = Feature.Define("Mining Core settings on the Control page", _ => { }, Tab, Mining);

        Markers = Feature.Define("Ore GPS markers", _ => { }, Client);

        // Their icon in the colour picked for them: swapped as the HUD and the GPS list draw it (MarkerIcons).
        MarkerColour = Feature.Define("Ore GPS marker icons in their colour", MarkerIcons.Declare, Markers);

        Keys = Feature.Define("Hotkeys: all return home, all stop", _ => { }, Client);

        Saves = Feature.Define("Missions kept with saves", f =>
        {
            // Every save (by hand, autosave, on the way out) captures the world in SaveSessionStateToContainerAsync, on
            // the server's thread: Serialize() takes the entities, then this takes the session components, before the
            // first await. Not that method itself: the game's DLLs are precompiled (ReadyToRun) and its small async stub
            // is inlined into its callers, so a patch on it never runs (seen in game). This one is large and private,
            // called only there.
            f.Prefix(typeof(WorldSessionComponent), "CaptureSessionComponentsSnapshot", typeof(Hooks), nameof(SavingPrefix));
            // ... and is done here, with its name and autosave slot.
            f.Prefix(typeof(SaveSessionComponent), "NotifyClientSaveCompletedAsync", typeof(Hooks), nameof(SavedPrefix));
            // A save has been loaded: which one.
            f.Prefix(typeof(SaveSessionComponent), "NotifySessionStartedAsync", typeof(Hooks), nameof(LoadedPrefix));
        }, Autopilot);

        // The drones' status on a display of the player's choice (server tick; public API only).
        Status = Feature.Define("Mining Scout Status Core", _ => { }, Autopilot, Block);
        StatusPage = Feature.Define("Mining Scout Status Core settings on the Control page", _ => { }, Tab, Status);
    }

    /// <summary>Engine thread, 1 Hz (called by the plugin's pump).</summary>
    public static void Tick()
    {
        if (!_watchingExit)
        {
            _watchingExit = true;
            Singleton<VRageCore>.Instance.OnApplicationExiting += () => _quitting = true;
        }
        if (Sessions.Server == null)
        {
            DropProbes();
            ScoutBus.Fleet = FleetStatus.None;   // back in the menu: the scouts and miners are gone with their world
            ScoutBus.Miners = MinerFleet.None;
            ScoutBus.StatusCores = Array.Empty<StatusCoreView>();
        }
        Keys.Run(Hotkeys.EnsureInstalled);
    }

    private static bool _watchingExit;
    /// <summary>The game is quitting. The world goes on for a moment, but the drones make nothing new in it.</summary>
    private static volatile bool _quitting;

    private static void DropProbes()
    {
        Autopilot.Run(ServerScout.DropProbes);
        Mining.Run(ServerMiner.DropProbes);
    }

    /// <summary>Every scene tick (client, server and others). Must stay cheap for scenes that aren't ours.</summary>
    private static void SceneTickPostfix(Scene __instance)
    {
        var server = Sessions.Server;
        if (server != null && ReferenceEquals(__instance, server.Scene))
        {
            if (_quitting)
            {
                DropProbes();   // on this thread, which is the one that uses them
                return;
            }
            Autopilot.Run(() => ServerScout.Tick(server));
            Mining.Run(() => ServerMiner.Tick(server));
            Status.Run(() => StatusCores.Tick(server));
            Saves.Run(() => MissionSaves.Tick(ServerScout.Now));
            Tab.Run(() => ControlPage.ServerTick(server));
            return;
        }
        var client = Sessions.Client;
        if (client != null && ReferenceEquals(__instance, client.Scene))
        {
            Client.Run(() => ClientScout.Tick(client));
            Markers.Run(() => MarkerIcons.Tick(client));
            Tab.Run(() => ControlPage.ClientTick(client));
            StatusPage.Run(StatusPanel.DescribeTick);
        }
    }

    // Each catches what goes wrong itself: a save must never fail because of the plugin.
    private static void SavingPrefix() => MissionSaves.Capturing();

    private static void SavedPrefix(ContainerId containerId, BackupId? backupId) => MissionSaves.Saved(containerId, backupId);

    private static void LoadedPrefix(ContainerId containerId, BackupId? backupId) => MissionSaves.Loaded(containerId, backupId);

    /// <summary>UI thread: the game builds its Control page (where the selected block's settings are).</summary>
    private static void BlockControlsPostfix(BlockControlsScreen __instance) => Tab.Run(() => ControlPage.AddTo(__instance));
}
