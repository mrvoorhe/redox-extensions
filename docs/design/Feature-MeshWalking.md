# Feature: mesh-aware walking (phase 0: offline planning)

`rectl nav ...` plans walks on RynthNav's prebaked Detour navmesh without a game or a bridge instance.  The walker
(`rectl go to --mesh`) is not built yet; this page covers the library and the commands that exist now.

## Pieces

* `RedoxExtensions.Nav` (net10 library): coordinates (`NavPoint`, `WorldPoint`, `CellPos`), `NavDataLocator`,
  `NavData.Open`, `IPathPlanner` (`MeshPlanner`: direct, graph and auto, detour guard, leg marking), `PathTools`,
  `IIndoorPlanner` / `NavRouter`, and the indoor engine in `Indoor/` (see "Indoors" below).
* `RedoxExtensions.Nav/ThirdParty/RynthNav/`: RynthNav sources vendored unchanged (MIT, `LICENSE-RynthSuite.txt`).
  `PROVENANCE.md` lists every file with its SHA-256; `VendoredRynthNavTests.MatchesProvenance` fails if one is
  edited in place.  Copied functions that can't be vendored live in `RedoxExtensions.Nav/Compat/`.
* No nav data is committed here.  The library reads a NavData folder found at run time.

## Finding the NavData

First match wins (`rectl nav where` prints the result, `nav check` adds the trail):

1. `--navdata <dir>`
2. env `REDOX_NAVDATA`, then `RYNTHNAV_NAVDATA`
3. `navdata/local.json` key `navDataDir` (mono repo)
4. Windows only: `%APPDATA%\RynthCore\rynthnav.json` key `navDataDir`, then `C:\Games\RynthCore\NavData`
   (both only if they hold `navdata.id` or `navgraph.bin`)
5. `<mono-root>/../RynthNavData/NavData`

Relative paths from 2 and 3 are ignored with a warning.  An explicit dir that doesn't exist is an error (exit 3).
Server: `--server`, env `REDOX_NAV_SERVER`, `local.json`, then `ilt`.  Overlay dir: `--overlay`, env
`REDOX_NAVOVERLAY`, `local.json`, then `<mono-root>/navdata/overlay`.  Overlays are applied in planning: avoid
circles and polygons (`filter`/`both` keep the corridor off them, then bend; `steer` only bends), manual links,
`nomesh` and `portal-avoid-off`.  Atlas ops merge portals, locations, recalls, the Town Network and teleports; `nav
info` counts each by layer, and `nav path` lists `avoidAreasCrossed`.

## Commands

```
rectl nav path <ew> <ns> [<z>] <ew> <ns> [<z>] [--mode auto|direct|graph] [--portals off|avoid|strict]
               [--wall <m>] [--into-portal] [--no-guard] [--format json|walkto]
rectl nav info <ew> <ns> | <landblock hex>
rectl nav where
rectl nav check
```

All take `--navdata`, `--overlay`, `--server`, `--no-learned`.  Coordinates are nav (east, north) as `go to` takes
them; `z` is VT units (meters / 240).  Four numbers mean no z, six mean both; five is refused.

`nav path` prints JSON: `status` (`Ok`, `Partial`, `NoMeshAtStart`, `NoMeshAtGoal`, `NoPath`, `NoLand`, `Indoor`,
`NoData`), `mode` (`direct`, `graph`, `graph(after direct partial)`), `note`, lengths, counts and `corners`
(`ew`, `ns`, `navZ`, `landcell`, `x`, `y`, `z`, `leg` = `Mesh`/`Gap`, `kind`, `note`).  Exit 0 for `Ok`, 1 for
anything else, 3 when there is no NavData.  `--format walkto` prints the corners as `ew ns ew ns ...` for
`rectl go to`.

How a path is made:

* Short legs (the straight tile box fits 49 landblocks) use the mesh directly (`FindPathEx` with portal avoidance
  and a 1 m wall push); longer ones, or a partial direct result, use the route graph and then Detour per piece.
* Portals from the Atlas are kept 5 m clear, live ones 4 m.  `--portals strict` refuses a path that has to cross one.
* A goal with no z ends on the lowest floor there.  A path that is more than 3 times (and 150 m longer than) a short
  straight hop is retried without portal avoidance, then replaced by a straight line, and flagged
  `detourGuardTripped`.
* If the landmass check says the ends are apart but a path exists, the path wins and `note` says so.

## Indoors (buildings and dungeons)

The navmesh has no dungeons: indoor landblocks are one-polygon stubs.  `RedoxExtensions.Nav/Indoor/` plans those
walks from the AC client dats instead.  It ports RynthNav.TownNet's floor grid (vendored `CellDat`, `Models`,
`Geometry` and `DatDatabase`).

* **Dats:** first match wins (`rectl nav dats` prints it): `--ac <dir>`, env `REDOX_AC_DATS`, `local.json`
  `acDatsDir`, the folder of a running `acclient.exe`, `<mono-root>/../ACDats/<server>`, then well-known install
  folders.  Nothing read from the dats is committed.  Caches go under `%LOCALAPPDATA%/RedoxNav/indoor/<stamp>`
  (`REDOX_NAVDATA_CACHE` overrides the root) and are keyed by the dats' sizes and times.
* **How a path is made:**
  1. A cell-portal A* picks the cells.  It skips doorways too narrow for the walker and steps too high to climb.
  2. A 0.25 m floor grid over those cells and their neighbours finds a walk that keeps the walker's radius + 0.5 m
     from walls and objects.  It retries with less margin, more cells, then the whole landblock.
  3. The walk is string-pulled and checked with an exact trace that changes cell only through doorways.
* **Geometry rules:**
  * Ramps and stairs that are static objects are floors.
  * A floorless cell may be passed through.
  * Steps go up 0.6 m and down 1.5 m, from the player Setup.
  * Sloped ceilings block only where they are below head height.
* **Routing:** `NavRouter` sends a walk with a dungeon end to the indoor planner.  A building-to-outdoors walk goes
  through the building's nearest exits.
* **Commands:**
  * `nav dats`, `nav cells`, `nav locate`, `nav index` and `nav townnet-check` are for checking.
  * `nav groundtruth --legs` runs proven legs (the mono repo's `meta-tools/tests/indoor_groundtruth.py` drives it).
  * `nav path --from-cell/--to-cell` plans one walk; `--format spec` prints vtnav spec lines.
* **Walking (`go to --mesh`):**
  * The goal is located in the start's landblock (`--goal-cell <hex>` names it instead).
  * The mesh look-ahead is off indoors.
  * Corners are reached at 0.5 m, or once passed.
  * The planner gets keep-outs:
    * the walk's blocked spots (1 m);
    * live portals (1 m);
    * NPCs and monsters (0.6 m, at their own height: a dungeon has floors above each other).
  * Each leg's JSON lists its `cells`.

## Agent radius

The shipped tiles are baked with a 0.5 m agent radius (also 2 m height, 1 m climb, 0.25 m cells).  `nav info`
shows the header of a tile: C6A9, A9B4 and 3032 all read `walkableRadius 0.5`.

## Tests

`dotnet test RedoxExtensions.Tests --filter "Category=Nav|Category=NavData"`.  `Nav` tests bake small worlds at test
time and always run.  `NavData` tests read the machine's NavData (found as above) and `legs.json`
(`REDOX_NAV_LEGS`, else `<mono-root>/navdata/fixtures/legs.json`, else `<mono-root>/../RynthNavData/groundtruth/`)
and are skipped when those are absent.  `Dats` tests (`Nav/Indoor/IndoorDatsTests.cs`: the Town Network
oracle, the Halls drop to the Daily Portals) need the AC client dats and are skipped without them.

## Walking: `rectl go to --mesh`

`rectl go to <ew> <ns> [...] --mesh` plans each leg from where the character stands and follows the corners with the key
steering of plain `go to`.  `MeshWalker` is the state machine (Plan, Follow, Fallback), `WorldObstacles` turns `world`
results into circles; `MeshWalkerTests` runs both against `FakeGame`, a simulated character on virtual time.

### When stuck (`--replans <n>`, default 4, `--doors on|off`)

Under 0.6 m moved in 1.2 s while running is a stuck event.  A leg has `--replans` tries; 3 m of progress toward the
goal resets them.  On each event it asks `world --class Door,Npc,Monster,Portal --near 6` what is in the way:

* a **Door** within 4 m and roughly ahead: `exec /ub usel Door`, wait 800 ms, drive on.  Not a try, not marked, at most 2
  per leg; the third time it is marked with "door didn't open";
* a **Monster** within 3 m ahead: a blocked spot that lasts 20 s.  Two monster blocks within 30 s put
  `"hint": "monsters body-blocking; turn combat on"` in the result.  rectl never turns combat on;
* an **Npc** within 3 m ahead: a blocked spot with no expiry, and the NPC becomes a soft obstacle for the rest of the walk;
* anything else is an unseen obstacle.

A blocked spot is a hard circle (r 2.5 m) 3.5 m ahead of the last drive heading, at most 12 per walk.  Then it steps
aside (`PathTools.UnstickHeading`, sides alternating, at most 1.6 s) and plans again with every circle.  After the last
try it ends `stuck`; the hint gives the position, heading and the last three spots.  A straight fallback leg (or a gap
leg) does the same steps but walks straight on instead of planning.  Blocked spots are not written to the learned
layer yet.

### Obstacles from the world (`--obstacles`, default `Npc`)

Before each plan and every 5 s while following, one `world --class Portal,<obstacle classes> --near 120` request.
Portals are hard circles (r 4 m), except the `--into-portal` target (within 15 m of the goal).  NPCs are soft circles
(r 1.2 m, the path bends round them), monsters soft circles (r 1.5 m) only when `--obstacles` lists `Monster`.  An overlay
avoid entry's `names` is a template: a live object with one of those names gets that entry's circle.  A new hard circle
within 10 m of the rest of the path plans again (not a stuck try).

### Portals (`--portals`, `--into-portal`, `--portal-use`)

* `avoid` (default): Atlas portals 5 m clear, live ones 4 m.  With no way round, the path goes through and the result
  says `"portalFellBack": true`.  `strict` refuses (`noMesh` with the note "no way round the portals"; it never walks a
  straight line instead).  `off` has no portal circles.
* `--into-portal`: the last point is a portal.  Arrival is the teleport (`teleported`, exit 0).  The portal is the nearest
  `Portal` within 5 m of the goal; its exact name goes into `/ub usel <name>`.
  * `auto` (default), landscape portal: walk to 1 m.  No teleport within 2 s, or stuck within 3 m of it: use it and wait up
    to 5 s.  Then back 2 m, forward again, use once more.  Then `portalNoTeleport`.
  * `auto` for a portal in a building or dungeon, and `first`: stop within 2 m, use it, retry once after 3 s, then
    `portalNoTeleport`.
  * `never`: walk in and nudge only (what a VT nav does).
  * The leg records `portalEntry` (`walk`, `use`, `walk+use`) and `portalUses`.
* An unplanned teleport is `portaled`.
