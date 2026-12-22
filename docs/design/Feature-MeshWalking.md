# Feature: mesh-aware walking (phase 0: offline planning)

`rectl nav ...` plans walks on RynthNav's prebaked Detour navmesh without a game or a bridge instance, and
`rectl go to --mesh` walks them.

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
               [--wall <m>] [--into-portal] [--no-guard] [--avoid-buildings] [--format json|walkto]
rectl nav info <ew> <ns> | <landblock hex>
rectl nav clearance --points <file|-> [--step <m>] [--max <m>] [--min <m>] [--samples]
rectl nav where
rectl nav check
```

`--avoid-buildings` (off by default) keeps the path off building floors where there is another way: it reads the
building outlines in the NavData's `worldmap.vec` and leaves out every navmesh polygon whose middle is inside one (the
polygons under the path's start and goal are always allowed).  Graph mode does it in the vendored path finder, Direct
mode in a first pass before the usual portal/avoid-area pass.  When there is no way round, the path goes through as
before (Direct adds the note `no way round the building floors`; it is not the portal fallback, so `--portals strict`
still holds).  Without `worldmap.vec` the note is `no building outlines (worldmap.vec)` and the path is unchanged.

All take `--navdata`, `--overlay`, `--server`, `--no-learned`.  Coordinates are nav (east, north) as `go to` takes
them; `z` is VT units (meters / 240).  Four numbers mean no z, six mean both; five is refused.

`nav path` prints JSON: `status` (`Ok`, `Partial`, `NoMeshAtStart`, `NoMeshAtGoal`, `NoPath`, `NoLand`, `Indoor`,
`NoData`), `mode` (`direct`, `graph`, `graph(after direct partial)`), `note`, lengths, counts and `corners`
(`ew`, `ns`, `navZ`, `landcell`, `x`, `y`, `z`, `leg` = `Mesh`/`Gap`, `kind`, `note`).  Exit 0 for `Ok`, 1 for
anything else, 3 when there is no NavData.  `--format walkto` prints the corners as `ew ns ew ns ...` for
`rectl go to`.

Climbs (stairs, ramps, their landings) planned indoors keep their corners `--climb-clear` metres (default 1, 0 = off)
from walls and drop edges where the strip allows; `climbClearance` is what the walk keeps.  A point on a ramp, steps or a
deck standing in outdoor cells is reached over that structure's own floors (`--no-structures` turns it off).
`--indoor-climbs` also plans a building's stairs with the indoor engine where the mesh has a path.

How a path is made:

* Short legs (the straight tile box fits 49 landblocks) use the mesh directly (`FindPathEx` with portal avoidance
  and a 1 m wall push); longer ones, or a partial direct result, use the route graph and then Detour per piece.
* `--wall` (default 1 m) keeps the legs off walls too, in both modes (RynthNav pushes only the corners, so a straight
  leg could slide along a building): each leg is sampled every 0.5 m (Detour `FindDistanceToWall`), a corner still
  by a wall is pushed out along the wall's normal, and a leg that passes closer than `--wall` gets the corner next to
  its worst sample moved, or a corner inserted there (two at the ends of a stretch over 2 m) pushed out to `--wall`
  or as far as the mesh allows.  A change is kept only when the new legs pass a mesh raycast, are on the mesh every
  metre, enter no portal/avoid circle, avoid polygon or (with `--avoid-buildings`) building floor the old leg kept out
  of, and are clearer; 6 rounds, 48 changes at most; inserted corners a later bend made redundant are dropped.  The
  start and goal never move, and the first and last `--wall` + 0.5 m of a leg whose end is itself by a wall (a door,
  an NPC) are not judged.  JSON: `legsBent` (corners added or moved) and `minClearance` (the least wall distance
  along the legs, so judged, capped at `--wall` + 1; null with `--wall 0`).

`nav clearance` measures existing polylines the same way, NavData opened once (one call with ~850 samples takes
~35 ms after the ~3.5 s start-up).  Input `{"step":0.5,"max":5,"min":1.5,"lines":[{"id":"..","points":[[ew,ns,navz],
...]}]}` (a bare array of lines, or one line object, also works; `navz` null or left out = the lowest floor there, then
the last sample's).  `--step`, `--max`, `--min` override the file's.  Each sample is snapped to the floor near its z
and is off the mesh when nothing is within 0.3 m across (inside a building's footprint).  Output: `step`, `max`,
`min`, `samples`, `tight` (segments under `min`), `openMs`, `ms` and per line `id`, `points`, `minWall`, `worstSeg`,
`offMesh` (count), `segments`: `seg`, `length`, `samples`, `minWall` (capped at `max`), `at` (the worst sample),
`wall` (its nearest wall point with `nx`, `ny`, the unit normal east/north from the wall toward the sample; null when
none within `max`), `offMesh` `{count, first}` (only when some are), with `min` also `tight` and `pushTo` (wall point
+ normal * min), with `--samples` also `all` (`[ew, ns, z, wall distance or null]`).  Exit 1 when a segment is under
`min`, 2 on a bad request, 3 without NavData.

The mesh is eroded by the agent radius (0.5 m), so `minWall` 0-1 m is free space the character brushes past (proven
routes pass pillars at 0.1 m).  What tells a walk *into* something is how far it goes past the mesh's edge: every
off-mesh sample gets a depth, the flat distance to the nearest walkable point (searched within `--depth-max`, default
6 m; at the sample's z, any floor for none), capped at `--depth-max`.  Per segment `maxDepth` (0 when it stays on the
mesh) and `deepest` (with `offMesh`), per line `maxDepth`; with `--samples` an off-mesh sample is
`[ew, ns, z, null, depth]` (5 items; on the mesh it stays 4, `[ew, ns, z, wallDistance]`).  A sample whose z finds no
floor (a trace's straight-line z over a hill) is moved onto the ground under it when there is one floor there (or none
right there) and no building outline holds it; such samples are counted in the segment's `zFixed`.  `--strict-z` (or
`"strict_z": true`) turns that off.  The top level echoes `depthMax` and `strictZ`.  `nav validate` checks segments only up to 150 m long (and through
`TrySnap` reach 1 m), so a long straight leg is never clearance-checked there.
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
  * A turn over 60 degrees (`IndoorStopTurnDegrees`, measured over 2 m each way) is stopped at, not run through.
  * A corner to stop at is reached within 1 m, a door's within 2 m after 3 s: the shortest forward tap moves a fast
    character 1.7 m.  15 taps without moving count as stuck.
  * Portals are kept off by 1.5 m plus the body, 1 m where that leaves no way.
  * The planner gets keep-outs:
    * the walk's blocked spots (1 m);
    * live portals (1.5 m, 1 m where that leaves no way);
    * NPCs and monsters (0.6 m, at their own height: a dungeon has floors above each other).
  * With `--into-portal` and an indoor goal, the portal being entered is not a keep-out for the planner to avoid: it is
    named by its object id (`GoalPortalToEnter` plus a keep-out carrying the same id), so the plan's last corner is a
    `Portal` corner.
  * Each leg's JSON lists its `cells`.
* **Door and Portal corners (`go to --mesh`, indoors):** the walker does not skip these and does not run through them.
  * A **Door** corner is 1.2 m before a doorway the walker remembers a door in (see "Door memory").  It stops there and, with
    `--doors on`, sends `/ub usel <door name>` (the full name from the `world` query), waits 800 ms and goes on.  It is not a
    stuck try.  A door it used less than 25 s ago in this walk is not used again (doors close by themselves after about
    30 s, and using an open door closes it, see `DoorDetection.md`), so a path that passes a door twice opens it once.  A
    door that stays shut stalls the walk, and the stuck ladder below handles it as before.
  * A **Portal** corner (the last corner of an `--into-portal` walk to an indoor portal; also one in the middle of a path)
    stops within 2 m and uses the portal the way `--into-portal` does (below), whether or not it is the last point.
* **Door memory** (`doors.jsonl` in the learned layer, the same folder as `blocked.jsonl`; nothing is read or written with
  `--no-learned`):
  * At the start of a walk with an indoor end, one `world --class Door --near 40` request matches each door to the doorway
    it stands in (within 2 m) and writes a `seen` line (door id, name, position, the two cells of the doorway) for each door
    whose id the file doesn't have yet.
  * The doors with an id and a doorway in that file (latest line per id) go to the planner as `RememberedDoors`, which puts
    a Door corner before each of their doorways the path crosses.  Lines without a doorway (older ones, the Observer's) are
    ignored.
  * A door used by a Door corner is written as `used`; one the stuck ladder opens is written as `used` or `notOpened`, with
    its id and doorway when they are known.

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
steering of plain `go to`.  `--avoid-buildings` (off by default) is the same flag as in `nav path`: the plan keeps off
building floors where there is another way.  `MeshWalker` is the state machine (Plan, Follow, Fallback), `WorldObstacles` turns `world`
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
leg) does the same steps but walks straight on instead of planning.  Blocked spots (never monsters) and the doors it
used or failed to open are appended to the learned layer (`blocked.jsonl`, `doors.jsonl`) unless `--no-learned`.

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
