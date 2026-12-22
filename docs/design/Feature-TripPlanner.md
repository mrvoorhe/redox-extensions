# Trip planner (`rectl nav plan`)

The fastest way from one point to another by portals, the Town Network, recall spells, portal gems, NPC teleports
and walking.  Offline: it needs the NavData, and the AC client dats for dungeons; no game.  Code:
`RedoxExtensions.Nav/Trips/`.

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

Exit 0 planned, 1 no way (`reason` in the JSON), 2 usage, 3 no NavData.  `-c <Char>` (asking the client for the
profile and position) is not available yet.

## Profile

```json
{"schema": "redox-travel-profile/1", "level": 275, "pkStatus": 2, "olthoi": false, "vitae": false,
 "spells": [2931, 5175], "gems": [{"name": "Town Network Sending Gem", "count": 1, "usedUp": false}]}
```

A gem whose `usedUp` is not `false` is costed 120 s dearer, so it is taken only when it saves real time.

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

## Limits

* A dungeon walk does not keep away from other portals in that dungeon.
* Where the indoor planner can't walk (Facility Hub's arrival platform is one), the links beyond are not used; after
  three failures from a landing the rest are not tried, and a warning says so.
* Portals that spawn at one of several spots carry a note: they may not be there.
