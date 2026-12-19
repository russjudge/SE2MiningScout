# SE2MiningScout

Space Engineers 2 prototype plugin: fit an Ore Detector to a ship and it becomes a mining scout that
flies itself to every asteroid within a range you set, geotags the ore it finds on your GPS/map in your
colour and with your name prefix, and comes home when it's done, low on fuel, or damaged.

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
4. Open that ship's terminal (G) -> **Grid** -> **Mining Scout** tab. Set the range, marker prefix and
   colour, then press **Start survey** and watch it go (from the cockpit or outside).

Prefer starting from Steam? Add this to the game's Launch Options instead:
`-plugins:"C:\full\path\to\SE2MiningScout.dll"`

## What it does

- **Scout block**: the ship's Ore Detector. Its settings live in the terminal's *Mining Scout* tab:
  search range (200 m - 10 km, measured from where the ship starts), GPS marker name prefix and colour,
  fuel level to turn back at, whether damage sends it home, and cruise speed.
- **Survey**: remembers its start point, then visits the nearest unsurveyed asteroid in range, parks
  beside it, scans the whole asteroid for ore, and moves on.
  Flies with the ship's own thrusters and gyroscopes, so it burns real fuel.
- **Collision avoidance**: plans a route round every asteroid, ship and station it knows about, and looks
  ahead ten times a second so it never flies faster than it can stop in the clear space in front of it.
  If it is blocked anyway it backs off and tries another way, then skips that asteroid. If the way home is
  blocked it stops, holds position and says so.
- **Geotags**: one GPS marker per ore cluster, named `<prefix> <ore>` (e.g. `Scout Iron`), in your colour.
  They show on the HUD and in the map's GPS list, and are saved with the world.
- **Coming home**: flies back to the start point when every asteroid in range is surveyed, when fuel
  (hydrogen, or battery if the ship has no tanks) drops below your threshold, or when any block is
  damaged or destroyed.
- A status panel at the top left shows what it's doing, the fuel level and the marker count.

## Keys

- `NumpadDivide` - while the scout is flying: return home now - id `returnHome`
- `NumpadMultiply` - while the scout is flying: stop and hold position - id `stop`

To rebind, create `keys.json` next to `SE2MiningScout.dll`, e.g. `{"returnHome": "Keyboard::F6"}`.
Settings are kept in `scout-settings.json` next to the DLL.

## Known limits

- Prototype: single player only, one scout at a time.
- Range tops out around 10 km: the game only streams asteroids that far to the client.
- Uses an existing block (the Ore Detector) as the scout block; there is no new block model.
- Needs working thrusters in all six directions: without them it can't brake every way, so it won't start. It also won't start while
  docked to a station: undock first.
- It avoids things it could fly into; it doesn't dodge something that flies into it.
- It comes back to its start point facing roughly the way it left, but doesn't dock.
- Loose items, characters and small debris that isn't a grid are ignored.
- Markers placed in an earlier session aren't checked for duplicates, so surveying the same asteroid
  again in a later session adds a second set.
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
