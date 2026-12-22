# Trip planner (`rectl nav plan`, `rectl go trip`)

The fastest way from one point to another by portals, the Town Network, recall spells, portal gems, NPC teleports
and walking.  `nav plan` is offline: it needs the NavData, and the AC client dats for dungeons; no game.  `go trip`
drives a plan once (below).  Code: `RedoxExtensions.Nav/Trips/`, and `TripRunner.cs` in `RedoxExtensions.AgentCli`.

    rectl nav plan place:Holtburg place:Arwic --format text
    rectl nav plan anywhere "place:Arwic Mines" --profile profile.json
    rectl nav plan --report-links

## Points

`<ew>,<ns>[,<z>]`, `nav:`, `map:`, `cell:<hex>,<x>,<y>,<z>`, `place:<name>` (a person in a dungeon is their own
cell; a dungeon's name means anywhere in it), `landblock:<hex>` (a dungeon: anywhere in it; else its middle).
`<to>` can be `portal:<name or link id>` (go through it).  `<from>` can be `anywhere`: the first step is then a gem or
recall.  A start must be one spot, not a whole dungeon.  `--near <ew>,<ns>` picks among places of one name.

## Options

| Option | |
|---|---|
| `--profile <file>` | what the character can use (below); without it the level is unknown and no gems or recalls are used |
| `--options <n>` | ways to return, the best one included (default 3); walking all the way is one when it can be done |
| `--allow-quest` | use portals that need a quest |
| `--avoid <name or id>` | leave a link out (repeatable) |
| `--no-gems` `--no-recalls` `--no-npcs` `--no-townnet` `--no-portals` | leave a kind out |
| `--format json\|text` | `text` is one line a step |
| `--report-links` | the links built from the Atlas, and every portal or teleport left out with why |
| `--ac`, `--navdata`, `--overlay`, `--server` | as for `nav path` |

Exit 0 planned, 1 no way (`reason` in the JSON), 2 usage, 3 no NavData.  With `-c <Char>` the client is asked for
the profile (unless `--profile`), and one point is enough: the start is where the character stands.

## Profile

```json
{"schema": "redox-travel-profile/1", "level": 275, "pkStatus": 2, "olthoi": false, "vitae": false,
 "spells": [2931, 5175], "gems": [{"name": "Town Network Sending Gem", "count": 1, "usedUp": false}]}
```

A gem whose `usedUp` is not `false` is costed 120 s dearer, so it is taken only when it saves real time.  The plugin
says `false` for an identified item with unlimited uses, `true` for one that counts its uses or stacks (consumed one at a
time), else null (not identified).

## Output (`redox-trip/1`)

`from` (or `{"anywhere": true}`), `to`, `profile`, `seconds`, `walkMeters`, `estimated`, `steps`, `options` (the
other ways, each with its own steps), `excluded` (`name`, `id`, `reason`: links that would have made a faster way) and
`warnings`; with no way, `reason` and empty `steps`.

A step is `walk` (`to`, `walkMeters`, `seconds`) or a teleport: `portal`, `recall`, `gem`, `npc`, with `id`, `name`,
`at`, `atSrc` (how well `at` is known: `exact`, `map` = map coordinates, about 1 m, or `cell` = only its cell, so `at`
is a spot stood in it) and `walkMeters` (the walk to it; not for gems and recalls), `land`, `seconds` (that walk included), `layer`,
`notes`.  A position is `cell`, `x`, `y`, `z`, `ew`, `ns`, `indoor`; in a dungeon `ew`/`ns` are the landblock's.
`estimated` = a walk's length is a guess (no dats, or the planning budget ran out).

## How it chooses

Walking is 10 m/s, a portal, recall or gem 12.5 s, an NPC 42.5 s.  A retail portal (`base` or `common` layer) is
costed 15 s dearer than one seen on the server, though `seconds` is the real time.  Walks are planned on the navmesh
only when they are on a candidate route, at most 80 walks and 20 s for the best way.

A portal seen with no destination borrows the destination of a same-named portal within 50 m (or in its cell); else it
is left out and listed by `--report-links`.

## Driving a trip (`rectl go trip`)

    rectl -c <Char> go trip place:Arwic --plan-only
    rectl -c <Char> go trip "place:Arwic Mines" --stop-vt

Plans from where the character stands, with the same options and rules as `nav plan` (except NPC teleports, which it
can't do), and drives the best way once.  Needs rw.  `--plan-only` prints the plan (`redox-trip/1`) and sends nothing.

| Step | What is sent |
|---|---|
| walk | the mesh walk of `go to --mesh` (keys; `/ub usel <door or portal>`); its tuning options apply |
| portal | the same walk with `--into-portal` |
| recall | `/ub mexec getisspellknown[id]`, then `/ub mexec actiontrycastbyid[id]` until 1 (2 = impossible; 12 tries) |
| gem | `/ub usei <item>`, once more if no teleport comes in 10 s; not sent when the item isn't carried |
| after a teleport | `/ub mexec isportaling[]` until 0 |

Before anything moves it refuses (`outcome: "refused"`): a read-only bridge; health 0; `isportaling[]` not 0 or
unanswered; VT running.  VT is told from the newest `[VTank] Macro started/stopped` line the journal still has; with
none it can't be told, and it refuses too.  `--stop-vt` sends `/vt stop` in both cases (and fails if a running VT
doesn't say it stopped).  It never starts VT or turns combat on, and keeps running under attack.

**Landing.**  The landing's landblock (outdoors also within 60 m), two reads in a row, within 20 s.  A wrong landing,
no teleport, a failed cast, a missing gem or a walk that fails on the way to a link leaves that link out for the rest
of the trip and plans again from where the character is, at most 4 times.  A stuck final walk plans again once, and
ends `stuck` unless the new plan has a teleport.  A final walk that is taken to the same landblock twice ends `stuck`
(it runs into a portal), and so does one whose goal stands in the portal that took it; the plan warns of such a goal.

**Ends** (`redox-trip-run/1`, `outcome`): `arrived` (exit 0); `stuck`; `noWay`; `died` (health 0, a death line in
chat, or a teleport nobody asked for that brought vitae); `cancelled` (Ctrl+C, or VT started on the way); `bridge`;
`refused`.  All but `arrived` exit 1.  The JSON has `reason`, `plans`, `replans`, `seconds`, `start`, `end`, `steps`
(each with `plan`, `step`, `kind`, `id`, `name`, `outcome`, `seconds`, `detail`), `banned` and `warnings`.  Progress
goes to stderr, a line a step.

A portal that refuses the character in chat ("You must complete a quest to interact with that portal.") ends that
step at once as `noTeleport`, with the server's line in `detail`; the link is left out and the trip planned again.

## Limits

* A dungeon walk does not keep away from other portals in that dungeon.
* Where the indoor planner can't walk, the links beyond are not used; after
  three failures from a landing the rest are not tried, and a warning says so.
* Portals that spawn at one of several spots carry a note: they may not be there.
