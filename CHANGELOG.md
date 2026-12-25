# Changelog

What changed in Mining Scout, commit by commit, newest first. Each entry gives the commit's hash, its date and its
message, then what it changed: first what a player notices, then the code behind it.

Changes that aren't committed yet are under **Unreleased**. When they are committed, that section is given the commit's
hash, date and message, and a new, empty Unreleased section goes on top.

The version is the one in `SE2MiningScout.csproj` (`AssemblyVersion`). Commits before 1.1.0 had none set.

## Unreleased

### Added
- `CHANGELOG.md`: this file, covering every commit so far.

### Fixed
- `SE2MiningScout.csproj`:
  - The NuGet package's release notes described 1.1.0. They now describe 1.2.0 and point to this file.
  - Since e5a0462 the package had packed SE2Projector's README (`..\SE2Projector\README.md`) as its readme. It packs this
    project's `README.md` now.
  - The package version was 1.0.0, because only `AssemblyVersion` and `FileVersion` were set. `<Version>1.2.0</Version>`
    makes it 1.2.0, the same as the DLL.
  - None of these changes affects the plugin or the zip `package.ps1` makes.

---

## 1.2.0

### 34a53b8 - 2026-12-24 - Fix crash on exit; GPS markers no longer look like mission markers; orange overlay removed

**Fixed**
- **Crash report when quitting the game.** Two things the plugin held outlived the world, and the game reported them as a
  crash when it quit:
  - Each scout's and mining drone's look-ahead keeps collision shapes in the game's physics. They are now freed as soon as
    the game starts quitting (`VRageCore.OnApplicationExiting`) or the world goes, on the thread that uses them. The missions
    themselves are left alone, so a save on the way out still holds them (`Game/Hooks.cs`; `DropProbes` in `ServerScout` and
    `ServerMiner`, `DropProbe` in `ScoutShip` and `MinerShip`).
  - Measuring an asteroid and reading its ore happen off the game's thread. The asteroid's voxels are now held loaded
    while they are read, and the reading stops as soon as the game wants to unload them; reading unloaded voxels was an
    assertion in the game. The look-ahead skips an asteroid that is being unloaded (`Asteroids.TryHold` / `LetGo` /
    `IsGone`, `Game/OreScan.cs`, `Game/ShipProbe.cs`).
  - The game still flags every Harmony-based plugin when it quits ("Blacklisted module detected: 0Harmony.dll"). That is
    the game's own check of loaded modules, not something this plugin does wrong.

**Changed**
- **Ore GPS markers** now use the game's icon for a marker the player places (the pin in a hexagon). Until now they had the
  game's default icon, which is the one mission markers use.
- **Marker icons in the marker's colour.** The game draws a marker's icon as it is, untinted, so the plugin makes a copy of
  the player icon in the colour picked for the markers: the rim in that colour, the inside a darker shade, the pin white.
  The copy is made once per colour, on the player's PC, and kept in `%APPDATA%\SpaceEngineers2\MiningScout\MarkerIcons\`.
  It is shown in place of the game's icon on the HUD and in the map's GPS list. The save holds only the game's own icon,
  so without the plugin the markers look like any marker the player placed, and they copy and paste like one.
  - New feature "Ore GPS marker icons in their colour": a prefix on `GPSMarkerHelpers.DrawIcon` (HUD) and a postfix on
    `GPSMarkerViewModel.Icon` (GPS list) swap the icon (`Game/MarkerIcons.cs`). The recolouring itself is plain code
    working on the icon file's pixels (`MarkerTint.cs`). If the icon can't be made, the markers keep the game's icon.
  - Markers made by earlier versions, with the mission icon, are given the player icon when the world is loaded.
- **No duplicates** now also counts markers the player has put in a group (`ClientScout.MarkerData` / `AllMarkers`).
- Version 1.2.0.0.

**Removed**
- **The orange status panel at the top left of the HUD** (`Game/ScoutHud.cs` deleted). The drones' status now shows only
  on a Mining Scout Status Core's screen and on each core's Control page; nothing is drawn over the player's view.
  - The hotkeys were part of that panel's feature. They are a feature of their own now, "Hotkeys: all return home, all
    stop" (`Game/Hotkeys.cs`), and work as before: Numpad / and Numpad *.
  - The one-line status of a scout or a miner, used on the Control pages, moved to `Game/PanelUi.cs`.
  - The Status Core's terminal text, its build-menu description (`Art/make_definitions.py`, regenerated) and the README
    no longer mention the HUD panel.

---

## 1.1.0

### 71dd933 - 2026-12-23 - Added launch.cmd

- `launch.cmd` in the project folder: double-click it to start the game from Steam with the plugin as last built. It runs
  `run-game.ps1 -NoBuild` and loads this plugin only. The zip that `package.ps1` makes keeps its own launcher, from `tools\`.

### e5a0462 - 2026-12-23 - Status moved to a new status block; settings moved to the Control tab

**Added**
- **Mining Scout Status Core**, a new block (`StatusCore25`, GUID `5c0d7a10-3e52-4b6f-9a41-6d1f0c27`): one cell (25 cm), a small
  screen and a green and a yellow light on its front, two construction components, no research. Build menu -> Automation
  -> Controllers. Its model, LODs and icon come from `Art/build_status_core.py`.
  - It writes what the scouts and mining drones are doing on a screen of its own grid: an LCD panel, or one of the screens
    of a cockpit, seat or console. The screens are listed by the names the player sees, and the one picked is framed in
    blue.
  - Text colour and size, and background colour. When the text doesn't all fit, it scrolls a page or a line at a time, for
    a set number of seconds each; the title and the contact line stay at the top.
  - It hears the drones by radio, through the game's own antenna network: its grid and each drone's ship need a working
    antenna in range, unless the drone is the same ship. A drone it can't hear is listed as NO SIGNAL with the last thing
    it said.
  - It uses the screen's own text, colour and size settings, and gives them back as they were when it lets the screen go.
  - Its setup is kept with each save and set up again on load, like the missions.
  - While the world had a working status core, the HUD panel stayed hidden. 1.2.0 removed that panel altogether.
  - Code: `Game/StatusCores.cs` (server tick, radio, writing the screen), `Game/StatusPanel.cs` (its settings),
    `StatusDisplay.cs` (laying out and scrolling the text).

**Changed**
- **All settings moved to the terminal's Control page.** Select a Scout Core, Mining Core or Mining Scout Status Core
  there and its settings show below the game's own ones for it (name, on/off). They used to be on separate *Mining Scout*
  and *Mining Drone* tabs under Grid (`Game/ControlPage.cs`; `ScoutTab.cs` -> `ScoutPanel.cs`, `MinerTab.cs` ->
  `MinerPanel.cs`, `TabUi.cs` -> `PanelUi.cs`).
- Radio buttons and check boxes (the screens, the ores, the damage option) get their labels as plain text, which the
  game's theme needs. Given as text blocks, they showed "Avalonia.Controls.TextBlock" (`Ui.Radio`, `Ui.Check`).
- Version 1.1.0.0 set in the project, with release notes.

---

## Before 1.1.0 (no version number set)

### c163234 - 2026-12-23 - Merge branch 'master' of https://github.com/russjudge/SE2MiningScout

- Merges the README note made on GitHub (1d74ec6) with the persistence work (733609b). No changes of its own.

### 733609b - 2026-12-23 - Added persistence: it now resumes from a loaded save

**Added**
- **What the drones are doing is kept with every save**: saved by hand, autosaved, or saved on the way out. Load that
  save and each scout and mining drone that was out picks up where it left off:
  - A scout carries on to the asteroid it was heading for, or goes on scanning it, or flies home. The survey's shares and
    what was already surveyed are kept.
  - A mining drone goes on with the hole it was drilling, or with flying, docking, unloading or waiting, and still knows
    its dock.
  - Which ore is mined out is kept too.
- After a load the drones hold still for a few seconds ("Resuming") until the asteroids around them are listed again.
- Each save and each autosave slot has its own record, in `%APPDATA%\SpaceEngineers2\MiningScout\Missions\`. The game's
  save isn't changed.
- A drone is found again by its ship's name and position. One that can't be found within about 15 seconds, or can't fly
  any more, is dropped, and its share of the work goes to the others.
- Code:
  - `Game/MissionSaves.cs`: the missions are captured at the moment the game snapshots the world for a save (hooked in
    `WorldSessionComponent.SaveSessionStateToContainerAsync`), then written once the save has its name.
  - `MissionSave.cs`: the file format.
  - Saving and restoring added to `ScoutMission`, `MinerMission`, `SurveyBoard`, `MinerBoard`, the ships and the server
    ticks.

### 1d74ec6 - 2026-12-21 - Add note about code generation by Claude

- README: notes that the code is generated by Claude. Made on GitHub.

### 108916d - 2026-12-20 - Automatic drone mining added
### b6a3437 - 2026-12-20 - Automatic drone mining added (file rename)

**Added**
- **Mining Core**, a new block (`MiningCore25`, GUID `5c0d7a10-3e52-4b6f-9a41-6d1f0c26`), in the same place in the build menu as
  the Scout Core. A ship with one and with drills becomes a **mining drone**. It undocks, flies to the ore you ticked, mines
  until its cargo is nearly full, comes home, docks, unloads, and goes out again until you stop it. Its settings were on a
  *Mining Drone* tab.
- **The ship needs** a Mining Core, power, at least one working ship drill and thrusters in all six directions.
  - With a connector it undocks, docks and unloads by itself. It has to be docked when you press Start, so it learns where
    its dock is.
  - With an Ore Detector it also looks at asteroids nobody has tagged.
- **Where the ore is**: any GPS marker of yours on an asteroid that is named after an ore, or ends with one ("Iron",
  "Scout Iron"). It goes to the nearest asteroid with ore it wants, within its range. One drone works an asteroid at a time.
- **Prospecting**: a drone with an Ore Detector and no tagged ore to go to scans the nearest untagged asteroid. If it finds
  ore it wants, it tags that asteroid (without making duplicates) and mines it.
- **Fitting the hole**: when you press Start it works out, from the real shapes of the blocks, whether the hull fits the
  hole the drills mine, or only the wider hole they dig, and warns about any block that sticks out.
- **Mining**: it measures exactly where the ore is and drills parallel holes through it. It mines where there is ore and only
  digs on the way to it. It measures again after the last hole, and goes on until less than about 12 m3 is left
  (`BorePlanner.cs`, `MinerMission.cs`).
- **Going home and unloading**: when the cargo reaches the set level (default 90%) or fuel runs low. All ore is moved
  through the conveyors to cargo beyond the dock's connector; if that is full or has no path, it waits on the dock.
- **Stopping**: Return home, Stop, damage (if switched on) and low fuel. After low fuel it waits to be refuelled, then goes
  out again.
- Ore choices and cargo level are kept per ship, by name, in `miner-settings.json` (`MinerSettings.cs`).
- Scouts have right of way over mining drones, and a lower-numbered drone over a higher one (`MinerBoard.cs`).
- The hotkeys and the HUD panel cover mining drones too.

**Changed**
- Flying is shared by scouts and miners (`Game/ShipControl.cs`, `IDrone`), so `Game/ScoutShip.cs` shrank. The flight
  controller learned the docking and boring moves, and the page helpers are shared (`Game/TabUi.cs`).
- Drill, connector and cargo handling: `Game/MinerGear.cs`. The drone itself: `Game/MinerShip.cs`. The server tick:
  `Game/ServerMiner.cs`. The page: `Game/MinerTab.cs`.
- Model, LODs and icon for the new block: `Art/build_mining_core.py`.
- b6a3437 only renames `Game/ScoutBlock.cs` to `Game/CoreBlocks.cs`, which now defines both cores.

### 1806ee9 - 2026-12-19 - Added support for multiple simultaneous scouts

**Added**
- **Start all nearby** starts every ready ship with a Scout Core within 2500 m of the one whose terminal is open.
- **Sharing the survey**: asteroids are grouped by direction, one group per scout, then evened out so all the scouts finish
  at about the same time. Each asteroid belongs to one scout at a time. A scout that joins gets a share, and the share of a
  scout that goes home, stops or is lost goes to the others (`SurveyBoard.cs`).
- **Traffic**: scouts give way to each other (the lower number goes first), and each one's landing spot is kept clear
  (`Traffic.cs`).
- **All return home** and **Stop all** buttons. The hotkeys now act on every scout.
- The scout holds the boost key while it flies, so the cruise speed setting counts beyond the game's 20 m/s limit for a
  ship with a cockpit.

**Changed**
- A survey visits its asteroids in a short round trip instead of nearest-first.
- Each scout watches its own fuel and damage and goes back to its own start point.
- The HUD panel lists every scout.
- Code: each ship's flight moved to `Game/ScoutShip.cs`, and scanning to `Game/OreScan.cs`. `Game/ServerScout.cs` now
  only runs the list of scouts.

### eb676a7 - 2026-12-19 - Added code to prevent creating duplicate markers

- Ore isn't marked again if there is already a marker with exactly the same name within 80 m. That counts markers from
  any session, including hidden or hand-made ones. A different prefix makes a different name, so it gets its own set
  (`MarkerRules.cs`).
- The status shows how many of the markers were new.

### fabf0d4 - 2026-12-19 - Added the Scout Core block to contain the brains of this feature

**Added**
- **Scout Core**, a new block (`ScoutCore25`, GUID `5c0d7a10-3e52-4b6f-9a41-6d1f0c25`): one cell (25 cm), two construction
  components, no research. Build menu -> Automation -> Controllers.
  - The block is added while the game runs: its definitions are merged into the world's the same way the game merges a
    mod's. No game file is touched. If a stock definition it builds on is missing from the game, the block is left out and
    the log says why (`Game/ScoutBlock.cs`).
  - A ship needs a Scout Core and a working Ore Detector to scout, and the tab says what is missing
    (`Game/ScoutParts.cs`). In flight, if the Scout Core stops working the ship holds position; if the detector stops, it
    comes home.
  - The block only exists while the plugin is loaded.
- Art pipeline: `Art/build_scout_core.py` (Blender model and LODs), `Art/make_icon.py`, `Art/make_definitions.py` (the block
  definitions) and `Art/ModelBuilder` (model conversion). `run-game.ps1` and `package.ps1` deploy the `Content\` folder
  with the DLL.

### cde59cc - 2026-12-19 - Collision avoidance added

- A scout won't start while it is docked to a station, because the station would count as part of the ship.
- The look-ahead also sweeps a smaller box for the ship's core, so a scout resting against something can still move away.
  A failed physics sweep is tried again after a moment, instead of turning off the check for other ships for good.
- The route planner gets at most 15 ms per tick. A route that is still clear isn't swapped for an equal one, which had made
  the scout dither.
- If the scout can't get away from its start point, it stops and says so.
- Asteroid measuring is tried again if the asteroid was being unloaded. Scan results from an earlier start are ignored, and
  nothing in a world that has been unloaded is touched.

### e1720a1 - 2026-12-19 - Add project files

The first version: an Ore Detector turned a ship into a mining scout.
- **Settings** on a *Mining Scout* tab under Grid in the terminal, kept in `scout-settings.json`:
  - search range (200 m - 10 km, default 3 km)
  - marker prefix (default "Scout") and colour (default #FFB000)
  - fuel level to turn back at (default 25%)
  - whether damage sends it home
  - cruise speed (5-100 m/s, default 40).
- **Survey**: it visits the nearest unsurveyed asteroid in range, parks beside it, scans the whole asteroid for ore, and
  moves on. It flies with the ship's own thrusters and gyroscopes.
- **Collision avoidance**: it routes round known asteroids, ships and stations, and looks ahead ten times a second.
- **Geotags**: one GPS marker per ore cluster, named "<prefix> <ore>", in the player's colour.
- **Coming home**: when everything is surveyed, fuel is low, or a block is damaged.
- A status panel at the top left of the HUD.
- Hotkeys: Numpad / returns home, Numpad * stops and holds position. They can be rebound in `keys.json`.
- Project: SE2Core, `run-game.ps1`, `deploy.cmd`, `package.ps1`, and `tools\` (the zip's launcher and the Steam game finder).

### 0428e61 - 2026-12-19 - Add .gitattributes

- `.gitattributes` for the repository.
