# Feature: mesh-aware walking (phase 0: offline planning)

`rectl nav ...` plans walks on RynthNav's prebaked Detour navmesh without a game or a bridge instance.  The walker
(`rectl go to --mesh`) is not built yet; this page covers the library and the commands that exist now.

## Pieces

* `RedoxExtensions.Nav` (net10 library): coordinates (`NavPoint`, `WorldPoint`, `CellPos`), `NavDataLocator`,
  `NavData.Open`, `IPathPlanner` (`MeshPlanner`: direct, graph and auto, detour guard, leg marking), `PathTools`,
  and the `IIndoorPlanner` / `NavRouter` declarations (no indoor implementation yet).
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
`REDOX_NAVOVERLAY`, `local.json`, then `<mono-root>/navdata/overlay`.  Overlays are not applied yet.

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

## Agent radius

The shipped tiles are baked with a 0.5 m agent radius (also 2 m height, 1 m climb, 0.25 m cells).  `nav info`
shows the header of a tile: C6A9, A9B4 and 3032 all read `walkableRadius 0.5`.

## Tests

`dotnet test RedoxExtensions.Tests --filter "Category=Nav|Category=NavData"`.  `Nav` tests bake small worlds at test
time and always run.  `NavData` tests read the machine's NavData (found as above) and `legs.json`
(`REDOX_NAV_LEGS`, else `<mono-root>/navdata/fixtures/legs.json`, else `<mono-root>/../RynthNavData/groundtruth/`)
and are skipped when those are absent.
