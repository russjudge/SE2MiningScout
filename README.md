# SE2MiningScout

Space Engineers 2 prototype plugin: it adds a small new block, the **Scout Core**. Fit one to a ship that
also has an Ore Detector and the ship becomes a mining scout that flies itself to every asteroid within a range you set, geotags the ore it finds on your GPS/map in your
colour and with your name prefix, and comes home when it's done, low on fuel, or damaged. Send out several at once
and they split up in different directions and share the asteroids between them.

It also adds the **Mining Core**. A ship with one, and drills, becomes a mining drone: it undocks, flies to the ore you
ticked, mines until its cargo is nearly full, comes home, docks, unloads, and goes out again - until you stop it.

## Before you run it

This is a prototype plugin, not part of the game. A plugin is code that runs inside Space
Engineers 2 with the same access to your PC as any program you start, and it is not signed or
checked by anyone. Only run it if you trust the person who gave you this zip, and back up any
save you care about first.

## Try it

1. Unzip anywhere.
2. Double-click `launch.cmd`. It finds Space Engineers 2 through Steam and starts it with the plugin.
   If it can't find Steam, run `.\find-game.ps1 -SteamDir "<folder containing steam.exe>"` once in PowerShell.
3. Load a world in space with asteroids nearby, and a ship that has an **Ore Detector**, thrusters on
   all six sides, a gyroscope, and power/fuel.
4. Place a **Scout Core** on the ship: build menu (G) -> Automation -> Controllers.
5. Open that ship's terminal (K) -> **Grid** -> **Mining Scout** tab. Set the range, marker prefix and
   colour, then press **Start survey** and watch it go (from the cockpit or outside).
6. For several scouts: fit out more ships the same way, park them near each other (10 m or more apart is best) and press
   **Start all nearby** on any one of them.

To try a mining drone (see *Mining drones* below for what the ship needs):

1. Build a ship with a **ship drill** pointing forward, thrusters on all six sides, a gyroscope, power/fuel, cargo space and a
   **connector**, and place a **Mining Core** on it (build menu (G) -> Automation -> Controllers).
2. Dock it on a connector of your base or carrier, with conveyors from that connector to a cargo container.
3. Have ore tagged: run a scout first, or put an **Ore Detector** on the drone so it finds ore itself.
4. Open the drone's terminal (K) -> **Grid** -> **Mining Drone** tab, tick the ore(s), press **Start mining**.

Prefer starting from Steam? Add this to the game's Launch Options instead:
`-plugins:"C:\full\path\to\SE2MiningScout.dll"`

## What it does

- **Scout Core**: a one-cell (25 cm) block, the brain of the scout. Two construction components, no research
  needed. It can be fixed to a surface by any side except the one with the lens.
  - Without a Scout Core a ship can't scout and its terminal has no *Mining Scout* tab.
  - The ship also needs an **Ore Detector**. Both have to be fully welded, and the detector switched on and powered
    (the Scout Core uses no power itself). If something is missing, the tab says what and the survey won't start.
  - If the Scout Core stops working in flight, the ship stops and holds position. If the Ore Detector does,
    the ship comes home.
- **Settings** live in the terminal's *Mining Scout* tab:
  search range (200 m - 10 km, measured from where the ship starts), GPS marker name prefix and colour,
  fuel level to turn back at, whether damage sends it home, and cruise speed.
  All scouts use the same settings.
- **Survey**: remembers its start point, then visits the asteroids in range in a short round trip, parks
  beside each, scans the whole asteroid for ore, and moves on.
  Flies with the ship's own thrusters and gyroscopes, so it burns real fuel.
- **Several scouts**: start them one by one, or with **Start all nearby** every ready ship with a Scout Core within
  2500 m of the one whose terminal you have open (that one too).
  - The asteroids are grouped by the direction they lie in, and each scout gets its own direction. The groups are then evened out
    so they all finish at about the same time. Each asteroid belongs to one scout at a time.
  - A scout that joins later gets a share. What is left of a scout that has to go home, is stopped or is lost goes to the others.
    A scout on its way home because it had nothing left to do turns round for it.
  - Scouts give way to each other: the one with the lower number goes first, the other waits beside its path. Each one's
    landing spot is kept free.
  - Each scout watches its own fuel and damage and goes back to its own start point.
  - **All return home** and **Stop all** are in the tab; *Return home* and *Stop* there are for that ship alone.
  - When a scout starts while none are flying, that is a new survey, and everything in range is looked at again.
- **Speed**: the game holds a ship with a cockpit to 20 m/s unless the pilot holds the boost key. The scout holds it
  during the flight, so your cruise speed setting is what counts, and lets go of it at the end.
- **Collision avoidance**: plans a route round every asteroid, ship and station it knows about, and looks
  ahead ten times a second so it never flies faster than it can stop in the clear space in front of it.
  If it is blocked anyway it backs off and tries another way, then skips that asteroid. If the way home is
  blocked it stops, holds position and says so.
- **Geotags**: one GPS marker per ore cluster, named `<prefix> <ore>` (e.g. `Scout Iron`), in your colour.
  They show on the HUD and in the map's GPS list, and are saved with the world.
- **No duplicates**: ore isn't marked again if you already have a marker with exactly the same name within 80 m
  of it, from any session, even one you've hidden or made by hand. Delete a marker and the next survey can place it
  again. A different prefix is a different name, so it gets its own set. The status shows how many were new.
- **Coming home**: flies back to the start point when every asteroid in range is surveyed, when fuel
  (hydrogen, or battery if the ship has no tanks) drops below your threshold, or when any block is
  damaged or destroyed.
- A status panel at the top left shows what each scout is doing, its fuel level and the marker count.

## Mining drones

- **Mining Core**: a one-cell (25 cm) block like the Scout Core, in the same place in the build menu. Without one a ship has no
  *Mining Drone* tab. It has to be fully welded; it uses no power.
- **The ship needs**: a Mining Core, power, at least one working **ship drill**, and thrusters in all six directions. Without
  one of these Start is refused, and the tab says which.
  - A **connector** makes it undock, dock and unload by itself. It has to be *docked when you press Start*: that is how it learns
    where its dock is and which way round it sits there. Started anywhere else, it comes back to that spot and waits for you to
    empty it.
  - An **Ore Detector** lets it look at asteroids nobody has tagged. Without one it only goes to ore that is tagged.
  - The ship bores the way most of its drills point (any of its six directions will do). Drills pointing other ways run as
    well: a drill clears a ball round its head whichever way it points, so drills on the sides widen the hole for the hull
    behind them.
- **Fit the hole.** The ship follows its drills into the rock, so the whole hull has to pass through the hole they cut. The smaller
  ship drill mines a hole about 3.4 m across and the larger one about 5 m (digging: 5 m and 6 m); side by side they cut one wider
  hole. When you press Start the plugin works out, from the real shapes of the blocks, whether the hull gets through:
  - It fits the hole it *mines*: nothing more to it.
  - It fits only the wider hole the drills *dig*: it backs up and digs itself room as it goes. Digging destroys ore, so it brings
    home about a third to a half of what is there; the tab tells you when you start.
  - Some part doesn't get through at all, by that calculation: the tab **warns** you - which block, how far it sticks out, the
    size of the ship and of the hole - and the ship mines all the same. Where its hull is held up it backs up and digs; if that
    doesn't free it, it leaves the hole, and after three such holes running it leaves that ore alone. The warning is a
    calculation, the rock has the last word: a wide tail far behind the drills, for one, is no trouble for ore near the surface.
- **Which ore**: tick one or several ores in the tab, per ship. So one drone can mine Iron and Nickel while another mines Uranium.
  The setting is kept under the ship's name, so give each drone its own name.
- **Where the ore is**: any GPS marker of yours that lies on an asteroid and is named after an ore, or ends with a space and the
  ore's name (`Iron`, `Scout Iron`, `Vein 3 Uranium`...). That covers every marker a scout places, whatever the prefix, and ones
  you type in yourself. It goes to the nearest asteroid with ore it wants, within the range set in the tab (measured from its
  start point). One drone works an asteroid at a time; a second one takes another asteroid or waits.
- **Untagged asteroids**: a drone with an Ore Detector that has no tagged ore to go to scans the nearest asteroid nobody has
  tagged or looked at. If it has ore the drone is after, it tags everything it found there, with the prefix and colour set in the
  tab (and without making duplicates), and mines. If it doesn't, it leaves the asteroid untagged and moves on.
- **Mining**: beside the asteroid it measures exactly where the ore is and drills parallel holes through it, mining where there
  is ore and only digging (faster, and nothing goes into the cargo) on the way to it. After the last hole it measures again and
  goes on until less than about 12 m3 is left, then moves to the next asteroid.
- **Going home**: when the cargo is as full as you set (default 90%; a full drill counts as a full ship), or fuel is below the
  level set in the tab. It backs out of the hole, flies home, stops in front of its dock, turns the way it was docked, goes in
  slowly and connects.
- **Unloading**: all ore aboard (stone and ice count) is moved through the conveyors to cargo on the other side of the connector.
  When it is empty it goes out again. If the dock's cargo is full, or there is no conveyor path, it says so in the tab and waits
  on the dock until the ore is gone, however that happens. Ore is never put into another drone.
- **Stopping**: *Return home* brings it home to unload and stay. *Stop* holds it where it is. Damage (if that is switched on in
  the tab) sends it home to stay. Low fuel sends it home to wait: it goes out again when it has been refuelled.
- The status panel at the top left lists drones that are out, and for a while after each change of what they are doing.

## Saving and loading

- **What the drones are doing is kept with every save** - saved by hand, autosaved, or saved on the way out. Load that save
  and each scout and mining drone that was out picks up where it was: a scout flies on to the asteroid it was heading for (or
  goes on scanning it, or home), with the survey's shares and what was already surveyed as they were; a mining drone goes on
  with the very hole it was drilling, or flying, docking, unloading or waiting, and still knows its dock.
- After the load the drones hold still for a few seconds, until the asteroids around them are listed again ("Resuming" in
  the panel), then carry on. Timeouts (a scan, a hole that doesn't get deeper) start afresh.
- Each save, and each autosave slot, has its own record, so loading an older autosave picks up the missions as they were
  in *that* one. Kept in `%APPDATA%\SpaceEngineers2\MiningScout\Missions\`, beside the plugin's log - the game's save itself
  is not changed. A save made while no drone was out has no record.
- A drone is found again by its **ship's name and where it was when the world was saved**, so don't rename it in between.
  One whose ship can't be found within about 15 seconds of the load (or that can't fly any more - no Scout Core, no thrust...)
  is dropped, the tab says so, and its share of the work goes to the others.
- Loading a world that was saved before this version, or without the plugin, works as before: drones out in it let go of
  their controls and stop.

## Keys

- `NumpadDivide` - while scouts or mining drones are out: all return home now - id `returnHome`
- `NumpadMultiply` - while scouts or mining drones are out: all stop and hold position - id `stop`

To rebind, create `keys.json` next to `SE2MiningScout.dll`, e.g. `{"returnHome": "Keyboard::F6"}`.
Settings are kept in `scout-settings.json` next to the DLL, and each drone's ores and cargo level in `miner-settings.json`.

## Known limits

- Prototype: single player only.
- Range tops out around 10 km: the game only streams asteroids that far around *you*. If you fly off, scouts finish what they
  knew about but don't learn of new asteroids back there.
- Missions are kept with saves (see *Saving and loading*), but what the game keeps going on its own is not paused for it:
  for the two seconds after a load until the drones take over again, each ship goes on with the last stick input and drill
  setting the save had - which was what it was doing anyway.
- Scouts are told apart by ship name and place, so give them different names if you want to recognise them in the list.
- **The Scout Core and the Mining Core only exist while this plugin is loaded.** If you load a world without the plugin, the
  game drops them from it and keeps the rest of each ship; save that world and they are gone for good.
- Needs working thrusters in all six directions: without them it can't brake every way, so it won't start. A scout also won't start while
  docked to a station: undock first (a mining drone starts from its dock).
- It avoids things it could fly into; it doesn't dodge something that flies into it, except other scouts.
- Two ships that are attached to each other can't both scout: the second one won't start.
- It comes back to its start point facing roughly the way it left, but doesn't dock.
- Loose items, characters and small debris that isn't a grid are ignored.
- Mining part of a large ore deposit moves the centre of what is left. If it moves more than 80 m, the next
  survey marks it again.
- Mining drones, further:
  - A drone remembers its dock as a place on the grid it was connected to, so a dock that moves (a carrier) is found again as long
    as it is still there; it does not chase a dock that is under way.
  - Markers of ore that has been mined out are not removed. The drones remember that there is nothing left there for the session,
    and in saves made while one of them is out.
  - It mines everything inside the hole it cuts, so stone comes home with the ore.
  - It has to be able to fly straight out from its connector, about one and a half times its own size, and to turn round
    there.
  - Scouts have right of way over mining drones, and a drone with a lower number over one with a higher.
  - Whether the hull fits the hole is worked out for the ship's own grid only: parts on rotors, pistons or hinges are not
    counted. The clearance asked for is small (10 cm), and how closely the game cuts rock to a drill's reach has not been
    measured in play yet - a ship the tab calls fitting may still be held up; then it backs up and digs.
- Built against Space Engineers 2 4.1.1.97 (Steam). A game update can break it.

## Logs

- Plugin: `%APPDATA%\SpaceEngineers2\MiningScout\`
- Game: `%APPDATA%\SpaceEngineers2\Temp\Logs\` (search for "Plugin NOT loaded" if nothing happens)

## Third-party

Uses [Harmony](https://github.com/pardeike/Harmony) (`0Harmony.dll`), MIT licence - see
`0Harmony-LICENSE.txt`.

## Build from source

`run-game.ps1` builds, deploys a copy to `bin\Deploy` and launches the game.
`package.ps1` makes the shareable zip in `dist\`.
