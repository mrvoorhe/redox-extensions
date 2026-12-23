# World Recorder and World Observer

Every game client records the world objects it sees, where it goes and where each teleport lands, as **facts
only**, in spool files.  One World Observer process per machine (`RedoxExtensions.Observer`, net10) reads the spool,
keeps a SQLite cache, and keeps the observed nav overlay files up to date.  Design and rationale: the mono repo's
`docs/research/RynthNavData/Plan-WorldObserver.md`.  This file is the **contract** between the two sides: record
shapes, file locations, settings and the Observer's command line.

## Commands

* `/re worldrec` or `/re worldrec status` - on/off, this client's spool file, counts this session (sightings,
  visits, teleports), last write time, whether the Observer is running, who last started it, current launch back-off,
  and the Observer's lag on this client's spool file (`caught up` / `behind, N bytes unread`, from `observer.json`) with
  the time it last wrote the observed files.
* `/re worldrec on` / `/re worldrec off` - turns recording **on every client on the machine** (writes
  `Global.json`; each client rereads it every 30 s).  `off` also stops clients from launching the Observer.
* Bridge request `worldrec` with `"action": "status"|"on"|"off"` (`on`/`off` need write mode).  CLI:
  `rectl -c <char> worldrec [status|on|off]`.  The status also says `mobs: on, N this session`.
* `/re worldrec mobs [status|on|off]` - monster recording (`mob` records) only: its own status (on/off, `mobsNear`,
  records and distinct names this session, pending 2 s re-reads, last write, time spent on the game thread), or turn it on or off on every client
  (writes `Global.json` `mobs`).  Off flushes what is pending; `sight` lines go on.  Bridge `worldrec` actions
  `mobs-status`, `mobs-on`, `mobs-off` (on/off need write mode).  CLI: `rectl -c <char> worldrec mobs [status|on|off]`.
* Queries on the published spawn spots, offline: `rectl mobs <command>` (see the mono repo's
  `docs/design/MonsterRecorder.md` §7).

## Files

All under the plugin install directory `<bin>` (`WrapperUtilities.RedoxExtensionsBinDirectory`, never the
`TmpDlls` shadow copy):

| Path | What |
|---|---|
| `<bin>/WorldRecorder/Global.json` | Machine-wide settings (below).  Missing file = defaults (recording **on**). |
| `<bin>/WorldRecorder/spool/YYYY-MM-DD.<pid>.jsonl` | One file per game process per local day.  Only that process appends to it. |
| `<bin>/WorldRecorder/spool/archive/YYYY-MM/*.jsonl.gz` | Fully read spool files older than 7 days, gzipped by the Observer.  Never deleted. |
| `<bin>/WorldRecorder/spool/observer.json` | Written by the Observer after a pass that read something and after each publish: `{"schema":"redox-observer/read/1","updated":"<iso>","lastFileWrite":"<iso>"|null,"files":{"<spool file name>":<bytes read>}}` (live files only).  Clients read it for the lag line of `status`. |
| `<bin>/Observer/` | The Observer build (`RedoxExtensions.Observer.exe` + dependencies). |

### Global.json

```json
{
  "enabled": true,
  "classes": ["Npc", "Vendor", "Portal", "Lifestone", "Door"],
  "miscNames": ["Bindstone", "Buffer"],
  "mobs": true,
  "mobsNear": 0,
  "observer": { "monoRoot": "X:\\path\\to\\mono-repo" }
}
```

* Newtonsoft camelCase.  Every key optional: `enabled` defaults to `true`, `classes` and `miscNames` to the values
  above (`miscNames`: substrings, case-insensitive, matched against objects of class `Misc`).  `mobs` (default
  `true`) records monsters while `enabled` is on; `mobsNear` (metres, default 0 = no limit) records only monsters
  within that distance of the character.
* `observer.monoRoot` is written by deploy.  When it is missing the client does not launch the Observer (and says
  so in `status`).
* `/re worldrec on|off` rewrites only `enabled` and keeps every other key (atomic `.tmp` + replace).

## Spool records (version 1)

One JSON object per line, UTF-8 without BOM, `\n`, flushed after each line.  Every record has:

* `"v": 1` - record version.  The Observer skips records with an unknown `v` (and counts them in `status`).
* `"type"` - one of the types below.
* `"t"` - UTC time, ISO 8601 with milliseconds and `Z`: `"2026-12-07T18:04:05.123Z"`.

**Pos** (as `Plan-NavDataAcquisition.md` §9.1): `{"cell": "01A3027D", "x": 47.45, "y": -54.10, "z": -90.00}`.
`cell` is 8 upper-case hex digits, no `0x`.  `x`/`y`/`z` are landblock-local metres (outdoor `x`/`y` 0..192;
dungeon values can be negative), rounded to 2 decimals.

* Player: cell `Actions.Landcell`, `Actions.LocationX/Y/Z`.
* World object: cell = `wo.Values(LongValueKey.Landblock)` (it holds the full landcell, e.g. `0x01A3027D`), x/y/z =
  `wo.RawCoordinates()`.

Never recorded: objects of class `Player`, character or account names, chat text.  Monsters only as `mob` records
(version 2, below).  A name that matches the current character's name is dropped as well.

### `session`

```json
{"v":1,"type":"session","t":"...","event":"start","recorder":"1.0.0","pid":4242,"server":"InfiniteLeaftide"}
```

`event`: `start` (first line of every file, also written when recording is turned on again), `login`, `logout`,
`stop` (recording turned off or plugin unloading).  `server` is a label only.  A new local day starts a new file whose
first line is a `session` `start`.

### `sight`

```json
{"v":1,"type":"sight","t":"...","id":1880766141,"wcid":694200123,"name":"Factory Foreman","class":"Npc",
 "at":{"cell":"01A3027D","x":47.45,"y":-54.10,"z":-90.00},"heading":28.15}
```

From `CreateObject` for a watched class.  `id` is the object id as a signed 32-bit int (Decal's `wo.Id`), `wcid`
is `wo.Type`, `class` is `wo.ObjectClass.ToString()`, `heading` is `DoubleValueKey.Heading` in degrees (omitted if
the object has none).  Written once per object id per session, and again only when the same id is next seen (on a
later `CreateObject`) more than 1 m from where it was last recorded.

### `visit`

```json
{"v":1,"type":"visit","t":"...","lb":"DA55","indoor":false,"enter":"...","leave":null,"cells":[],"grid":[[3,4],[3,5]]}
{"v":1,"type":"visit","t":"...","lb":"01A3","indoor":true,"enter":"...","leave":"...","cells":["01A3022B","01A3027D"],"grid":[]}
```

* A visit starts when the player's landblock changes, or the player moves between outdoors and indoors (indoor =
  landcell low word `>= 0x0100`).
* Written while the visit lasts (`leave: null`): within 5 s of reaching a grid square or cell not yet written (at
  most every 5 s), and at least every 60 s; and once when it ends (`leave` set).  Each record carries
  everything seen **since the visit's `enter`** (not since the last record), so the last record for a
  `(session, lb, enter)` is the whole visit.  The Observer keeps only the latest record per `(pid, lb, enter)`.
* `cells`: indoor cells entered, sorted, as 8 hex digits.  `grid`: outdoor 24 m grid squares visited,
  `[floor(x/24), floor(y/24)]`, sorted.  The other list is empty.
* While in portal space no visit is open; the visit before a teleport ends at portal enter.

### `use`, `useItem`, `cast`

```json
{"v":1,"type":"use","t":"...","id":-260131666,"wcid":1234,"name":"Town Network Portal","class":"Portal","at":{...}}
{"v":1,"type":"useItem","t":"...","id":-256000000,"wcid":5678,"name":"Town Network Sending Gem"}
{"v":1,"type":"cast","t":"...","spell":2645,"spellName":"Portal Recall","target":0}
```

* From outgoing `0xF7B1` messages (`ClientDispatch`): action `0x0036` field `object` is a Use.  An object in the
  player's inventory gives `useItem`, any other world object gives `use` (with `at`, omitted if unknown).  Players
  are never written.
* Action `0x0048` (`spell`) and `0x004A` (`target`, `spell`) are casts.  Only spells whose name matches
  `Recall|Portal|Summon|Gateway|Lifestone` (case-insensitive) are written.  `target` is 0 for `0x0048`.

### `portal`

```json
{"v":1,"type":"portal","t":"...","enter":"...","exit":"...","settled":true,
 "from":{"cell":"DA55001D","x":83.20,"y":105.30,"z":20.00},
 "to":{"cell":"00070145","x":70.00,"y":-80.00,"z":0.01},
 "via":{"type":"use","t":"...","id":1880000000,"wcid":1234,"name":"Shoushi Portal","class":"Portal","at":{...}}}
```

* `ChangePortalMode` enter, then exit.  `t` = when written, after the landing is decided and the exit event has
  arrived.  The exit event can come late (VT may already have walked the character off), so the landing is found
  from position samples (twice a second), which are taken in portal space too.
* `from`: the player's last position before entering.  `to`: the **first** sample taken after the enter that is in
  a different landblock than `from` or more than 20 m from it (the landing).  `settled` is true when that sample,
  or else the next one, stays within 0.2 m of its predecessor over 0.5 s.  Otherwise `"settled": false`, with `to`
  still the first jumped sample.
* If no jumped sample shows up by 30 s after the exit (a short teleport inside one landblock), `to` is the first
  sample taken after the exit, with `"settled": false`.  Entering portal space again before the landing is decided
  writes the earlier record unsettled, the same way.
* `via`: a copy of the last `use`/`useItem`/`cast` record (without `v`) seen within 10 s before entering, else
  `null`.

## Spool records (version 2): `mob`

The recorder (version `1.1.0`) writes one more type, with `"v": 2`.  An Observer that predates it skips the line and
counts it as unknown; version 1 records are unchanged.

```json
{"v":2,"type":"mob","t":"...","id":-264683186,"wcid":12345,"name":"Grievver","at":{"cell":"A9B40022","x":101.20,"y":33.75,"z":42.10},
 "heading":90.00,"level":80,"species":"Grievver","gameHour":5.3,"still":true}
```

* From `CreateObject` of class `Monster`, once per object id per login session (not again when it moves).  `t` is
  the `CreateObject` time; the line is written about 2 s later, after a second position read.
* Left out: pets (`LongValueKey.CreateFlags2` bit `0x08`), monsters that are not attackable
  (`LongValueKey.Behavior` bit `0x10` clear; a missing Behavior counts as attackable), the character's own name, and
  monsters farther than `mobsNear` when it is set.
* `level` (`LongValueKey.CreatureLevel`, omitted when 0) and `species` (`LongValueKey.Species` as a name, e.g.
  `Olthoi`; omitted when 0) are read at `CreateObject` and again at the second read.  No appraisal is sent.
* `gameHour`: the in-game hour 0–16 (an AC day has 16 hours of 476.25 s; day is 4–12), floored to 0.1, from the
  client's tick count.  Omitted when it can't be read.
* `still`: `true` when the monster moved at most 0.3 m between the two reads, `false` when it moved more, `null` when
  it was gone by then or more than 200 were waiting (those are written at once).
* Imported seed data (`meta-tools/mobspawns.py import-survey`, file `<date>.mobsurvey-<hash>.jsonl`) has
  `"source": "mobsurvey"` and no `wcid`, `level`, `species` or `still`.

The Observer groups `mob` sightings into spawn spots, updating only what is new, and publishes one file per landblock,
`navdata/overlay/<server>/monsters/spawns/<landblock>.observed.json` (schema `redox-navoverlay/monster-spawns/1`); spot ids are kept in `navdata/learned/<server>/mobspots.anchors.json`.
Design: the mono repo's `docs/design/MonsterRecorder.md`.

## Observer command line

`RedoxExtensions.Observer.exe <command> [options]`

| Command | Does |
|---|---|
| `run` | Holds the single-instance mutex; ingests continuously; after new lines arrive (debounced) analyses and rewrites output files when they change; commits at most once a day.  Exits by itself when idle.  What the clients launch. |
| `stop` | Signals the running Observer to finish its step and exit; waits up to 30 s for the mutex to be free. |
| `refresh [--timeout <s>]` | Asks the running Observer for a pass now (it reads the spool, analyses if anything is new and writes its files), whatever the minimum gap says, and waits for its answer (default 600 s).  For agents scouting; `rectl observer refresh` and the `rectl` MCP's `observer_refresh` do the same.  Two named events beside the mutex: `<mutex-name>.Refresh` (the request) and `<mutex-name>.Refreshed` (the answer), see `ObserverRefresh` in RedoxExtensions.Nav.  Exit 1 if no Observer runs, it is an older build, or no answer in time. |
| `status` | Spool progress, DB counts, last write, last commit, counts by verdict.  Read-only. |
| `analyse [--dry-run]` | One analysis pass. |
| `publish [--no-commit]` | Full analysis, write files, commit now. |
| `rebuild` | Drop the DB and replay every spool file (live and archived). |
| `explain <id\|name>` | The evidence behind one output entry.  Read-only. |
| `mobs <command> ...` | Spawn spot queries (`where`, `density`, `near`, `along`, `avoid`, `missed`, `names`, `stats`, as `rectl mobs`) on the spots as the next publish would write them, plus `explain <spot-id>` (every sighting behind a spot) and `new [--days 7]` (names first seen lately).  JSON.  Read-only. |

Options (all commands): `--spool <dir>`, `--mono-root <dir>`, `--db <file>`, `--server <name>`.
Test knobs (`run`): `--idle-minutes <n>` (default 15), `--client-process <name>` (default `acclient`),
`--debounce-ms <n>` (default 5000; steady data is analysed after 1 minute at most), `--ingest-gap-ms <n>` (default 2000:
the least time between two reads of the spool), `--min-analysis-seconds <n>` (default 1800: the least time between two analysis
passes, since each one re-reads the whole database; the first pass, the final one at idle exit and the ones asked for
with `refresh` are not held back), `--poll-seconds <n>` (default 30).  `--mutex-name <name>` (default
`Global\RedoxWorldObserver`) applies to every command; the stop event is `<mutex-name>.Stop`.

Defaults: `--mono-root` from `REDOX_MONO_ROOT`, for the read-only commands (`status`, `analyse --dry-run`, `explain`) also from
`NavDataLocator.FindMonoRoot`.  The commands that write (`run`, `publish`, `rebuild`, `analyse`) refuse a root found by
walking up from the exe folder and need `--mono-root` or `REDOX_MONO_ROOT`, so a build or test folder inside a repo never
publishes into that repo; `--spool` from `navdata/local.json`
`observerSpool`, else `<exe dir>/../WorldRecorder/spool`; `--db` from `observerDb`, else
`<mono>/navdata/learned/<server>/observer.db` (next to it each publish writes `coverage.json`: outdoor 24 m squares a
client stood in, `[landblock, floor(x/24), floor(y/24), last UTC day]` rows, which `rectl nav scout` uses to skip
what was seen in the last 7 days); server from `NavDataLocator` (`local.json` `server`, default `ilt`).
`observerAutocommit` (bool, default true) in `local.json` turns the daily commit on or off.

Exit codes: `0` success, or `run` found another Observer holding the mutex; `1` error; `2` usage; `3` a writing
command (`publish`, `rebuild`, `analyse` without `--dry-run`) found another Observer holding the mutex.

## Launching the Observer (client side)

* While recording is on and `observer.monoRoot` is set, every client checks at login and on each 30 s `Global.json`
  reread.  `Mutex.OpenExisting("Global\\RedoxWorldObserver")` succeeds → one is running → do nothing.
* Otherwise start `<bin>/Observer/RedoxExtensions.Observer.exe run --spool <spool> --mono-root <monoRoot>` with no
  window, detached from the client.  acclient runs inside a job object (ThwargLauncher, checked 2026-12-07), so the
  start uses `CREATE_BREAKAWAY_FROM_JOB | DETACHED_PROCESS | CREATE_NO_WINDOW`; if breakaway is refused, it falls
  back to WMI `Win32_Process.Create` (the process is then created by the WMI service, outside the job).
* Back-off: if an Observer this client started is gone within 60 s, wait 1 min before the next try, doubling up to
  30 min; reset once an Observer has stayed up 10 min.
