# Redox Extensions (`/re`, `/rf`, foreign) Commands

> Source: the command handlers in `RedoxExtensions/Commands.Handlers` and
> `RedoxExtensions.Wrapper/WrapperCommandListener.cs`.  `RedoxExtensions.Tests/CommandReferenceTests.cs` checks that
> each table below lists exactly the commands its handler accepts.

`/re help` prints the plugin's own list in game, and `/rf help` prints the fellowship one.

## Notation

- `<x>` — a value you supply.  `[x]` — optional.  `a|b` — one of the listed values.
- The **Command** column lists the command name and its aliases; the **Syntax** column shows how to type it.
- Typed (`/re`, `/rf`) arguments are split on spaces, so a name with a space in it can't be passed as one argument.
  Foreign command arguments are split on `|` instead (`^give Pyreal Mote|1234567|5`).
- `<id>` is a world object id as a decimal number (what `/re use` and `/re goto` parse), not a hex id.
- Commands are case-insensitive.

## `/re` commands

Typed in the chat box (or sent by a meta's chat command action).  Handled by `RedoxExtensionsHandler`.

| Command | Syntax | Description |
| --- | --- | --- |
| `help` | `/re help` | Prints the `/re` command list in game. |
| `exit` | `/re exit` | Logs out, then kills the client process 10 s later. |
| `startmeta`, `sm` | `/re startmeta <name>` | Loads the Normal VT profile, resets VT and fellowship state, then loads and starts the meta (exact name, or a unique partial match).  See [Feature-StartMeta](../../../design/Feature-StartMeta.md). |
| `metachainwatch`, `mcw` | `/re mcw on <minutes>` · `/re mcw off\|status\|reload` | Watches a VT meta chain: a meta that runs past its timeout is recalled and sent to its chain state, else the fallback command runs.  No argument = `status`.  See [Feature-MetaChainWatch](../../../design/Feature-MetaChainWatch.md). |
| `schedule`, `sched` | `/re sched [reload]` | Lists this character's scheduled commands, or re-reads the schedule file (edit it with `rectl schedule`).  See [Feature-ScheduledCommands](../../../design/Feature-ScheduledCommands.md). |
| `unstuck`, `us` | `/re unstuck` | Tries to get a stuck VT meta moving again, once.  See [Feature-Unstuck](../../../design/Feature-Unstuck.md). |
| `unstuckdetect`, `usdetect` | `/re usdetect [on\|off] [minutes]` | Runs `unstuck` by itself after `[minutes]` idle (default 1).  No argument toggles; a number alone turns it on. |
| `recordroute`, `rr` | `/re rr <name> [circular\|linear\|once]` · `/re rr [stop]` | Records a VT nav route as you move (default circular); `stop` (or no argument) stops and loads the route in VT.  See [Feature-Recordroute](../../../design/Feature-Recordroute.md). |
| `recorder`, `rec` | `/re rec start [timeout]` · `/re rec stop [delay]` · `/re rec status` | Records this character's event log to a file (timeouts like `30s`, `5m`, `4.5h`; default 5 h).  See [Feature-Recorder](../../../design/Feature-Recorder.md). |
| `worldrec` | `/re worldrec [status\|on\|off]` · `/re worldrec mobs [status\|on\|off]` | Records the NPCs, portals, doors, teleports (and, with `mobs`, monster spawn spots) this client sees for the World Observer.  `on`/`off` apply to every client on the machine.  See [Feature-WorldRecorder](../../../design/Feature-WorldRecorder.md). |
| `switch` | `/re switch <name> [command]` | Logs out and logs in `<name>` on this account (through Mag-Filter), then runs `[command]` on it.  See [Feature-SwitchCharacter](../../../design/Feature-SwitchCharacter.md). |
| `rotation` | `/re rotation start <run cmd> \| <final cmd> \| <main> \| <char> ...` · `/re rotation done\|status\|stop` | Runs `<run cmd>` on each character in turn, then `<final cmd>` on `<main>`; survives client crashes.  The `start` parts are separated by `\|`.  See [Feature-Rotation](../../../design/Feature-Rotation.md). |
| `track` | `/re track` | Starts (or resets) bank and reward tracking from a new baseline.  See [Feature-ILT-BankStats](../../../design/Feature-ILT-BankStats.md) and [Feature-RewardTracking](../../../design/Feature-RewardTracking.md). |
| `report` | `/re report` | Reports bank balances, rewards and their rate per hour since `track`. |
| `showcolors` | `/re showcolors [on\|off]` | Shows color information when you ID an object; no argument toggles.  See [Feature-ColorId](../../../design/Feature-ColorId.md). |
| `use` | `/re use [<id>]` | Uses the object (portal or NPC) with that id, or the current selection. |
| `give` | `/re give <item> [<target id>]` · `/re give <keyword> [option]` | Gives one `<item>` (by name, one word) to the target or the current selection.  Keywords give groups of items: `keys`, `lvl8`, `cloaks`, `sigils`, `sets <armor set>`, `weapons missile\|melee\|magic`, `jewelry leg\|leg+\|ratings\|max`. |
| `list` | `/re list <item>` · `/re list <keyword> [option]` | Lists the inventory items `give` would pick (same keywords). |
| `cram` | `/re cram <items>` | Not implemented: throws. |
| `face` | `/re face <id\|name>` | Turns to face the object. |
| `navto` | `/re navto <arg>` | Passes `<arg>` to VT's nav-to. |
| `goto` | `/re goto <id>` · `/re goto <ns> <ew>` | Walks to the object, or to the coordinates (decimal degrees, south and west negative). |
| `pets` | `/re pets [on\|off]` | Turns VT pet summoning on (no argument or `on`) or off (anything else). |
| `fellowup` | `/re fellowup` | Creates a fellowship and recruits the characters set up in the plugin's settings. |
| `fellowupb` | `/re fellowupb` | Same as `fellowup`, then force-buffs. |
| `pullkeys` | `/re pullkeys` | Loads the legendary key-pull meta and loot profiles from the plugin's settings and starts VT. |
| `copycat`, `cc` | `/re cc on\|off` | Turns copycat (master) mode on or off. |
| `diag` | `/re diag on\|off` | Turns diagnostic log lines on or off. |
| `clearqueue` | `/re clearqueue` | Clears the plugin's dispatch queue (pending use/give/goto actions). |
| `test` | `/re test [name]` | Developer test hook; does nothing useful. |
| `tele` | `/re tele [<location\|town\|dungeon\|player>]` | PhatAC (private server) admin teleport.  Not for a public server. |
| `teleinto` | `/re teleinto <dungeon>` | Not implemented: throws. |
| `agent` | `/re agent ...` | Claimed here so the plugin doesn't call it unknown; the wrapper handles it (next table). |

## `/re` commands handled by the wrapper

The wrapper plugin (`RedoxExtensions.Wrapper`) loads the main plugin and runs the agent bridge.  It also answers to
the legacy prefix `/rew` (`/rew reload`).

| Command | Syntax | Description |
| --- | --- | --- |
| `agent` | `/re agent [on\|rw\|full\|off\|status]` | Turns the agent bridge on (read-only), `rw`, `full` or off; no argument = `status`.  See [Feature-AgentBridge](../../../design/Feature-AgentBridge.md). |
| `load` | `/re load` | Loads the main plugin. |
| `unload` | `/re unload` | Unloads the main plugin. |
| `reload` | `/re reload` | Unloads and loads the main plugin (picks up a new build). |

## `/rf` commands

Typed by the fellowship leader; each one is told to the fellowship as a foreign `^` command (next section).  Handled
by `RedoxFellowHandler`.  Any command not listed is forwarded as is: `/rf fight` tells the fellowship `^fight`.

| Command | Syntax | Description |
| --- | --- | --- |
| `help` | `/rf help` | Prints the `/rf` command list in game. |
| `use` | `/rf use [args]` | Tells the fellows to `^use` your current selection (plus `[args]`). |
| `give` | `/rf give <item>` | Tells the fellows to `^give` the item to your current selection. |
| `navto` | `/rf navto <args>` | Tells the fellows to `^navto`. |
| `goto` | `/rf goto [target]` | Tells the fellows to `^goto` the target, or your current selection. |

## Foreign commands

Commands another character (or this one) sends through chat, for the receiving characters to run.  Handled by
`ForeignHandler`.

- Prefix: `^` = everyone, `#` = everyone except the sender, `$` = meant for the master (parsed, but not filtered: every
  receiver runs it).
- Channels: fellowship chat, tells, local (area) chat, and Virindi Integrator channels other than General.
- The sender must be on the plugin's master whitelist; commands from anyone else are ignored.
- Arguments are separated by `|`.

| Command | Syntax | Description |
| --- | --- | --- |
| `cmd`, `c` | `^cmd <command text>` | Runs any chat command (`^cmd /vt stop`). |
| `vt` | `^vt <args>` | Runs `/vt <args>`. |
| `mt` | `^mt <args>` | Runs `/mt <args>`. |
| `re` | `^re <args>` | Runs `/re <args>`. |
| `rew` | `^rew <args>` | Runs `/rew <args>`. |
| `ls` | `^ls` | Runs `/ls` (lifestone recall). |
| `ah` | `^ah` | Runs `/ah` (allegiance hometown recall). |
| `hom` | `^hom` | Runs `/hom` (house recall). |
| `tn` | `^tn` | Runs `/tn`. |
| `logout`, `logoff` | `^logout` | Logs out. |
| `exit` | `^exit` | Logs out, then kills the client process. |
| `use` | `^use <id>` | Uses the portal or NPC with that id. |
| `give` | `^give <item>\|<target id>[\|count]` · `^give <keyword>\|<option>` | Gives items by name (all of them unless `count`), or by the same keywords as `/re give`. |
| `list` | `^list <item>` · `^list <keyword>\|<option>` | Lists matching inventory items. |
| `cram` | `^cram <items>` | Not implemented: throws. |
| `hop` | `^hop` | Jumps, if within 4 m of the sender. |
| `shifthop`, `shop` | `^shop` | Shift-jumps (walk jump), if within 4 m of the sender. |
| `hopfull`, `hopf` | `^hopf` | Full-power jump, if within 4 m of the sender. |
| `shifthopfull`, `shopf` | `^shopf` | Full-power shift-jump, if within 4 m of the sender. |
| `recall`, `r` | `^r` | Casts Portal Recall. |
| `rprimary`, `rp` | `^rp` | Casts Primary Portal Recall. |
| `rsecondary`, `rs` | `^rs` | Casts Secondary Portal Recall. |
| `rls` | `^rls` | Casts Lifestone Recall. |
| `rlss` | `^rlss` | Casts Lifestone Sending. |
| `rnef` | `^rnef` | Casts Lost City of Neftet Recall. |
| `rpara` | `^rpara` | Casts Paradox-touched Olthoi Infested Area Recall. |
| `regroup` | `^regroup` | Not implemented: throws. |
| `reunload` | `^reunload` | Runs `/rew unload`. |
| `rereload` | `^rereload` | Runs `/rew reload`. |
| `track` | `^track` | Starts bank and reward tracking (like `/re track`). |
| `report` | `^report` | Reports bank and reward rates to the fellowship, only on characters that are tracking. |
| `clearqueue` | `^clearqueue` | Clears the dispatch queue. |
| `distancecheck`, `distcheck` | `^distcheck` | Tells the sender how far away this character is. |
| `init` | `^init [mule]` | Puts VT in a standard state: default profile and loot profile, normal nav distance, pets off, follow the sender, start VT (the sender also turns on copycat).  `mule`: all states off except auto-cram. |
| `profile` | `^profile [name]` | Loads a VT profile (`normal`, `support`, `light`, ...; default: the character's own). |
| `followme`, `come` | `^come` | Follows the sender (ignored by the sender). |
| `wait` | `^wait` | Turns VT nav off (ignored by the sender). |
| `waitnice`, `waitn` | `^waitn` | Turns VT nav, combat and buffing off (ignored by the sender). |
| `navto` | `^navto <arg>` | Passes `<arg>` to VT's nav-to. |
| `range` | `^range <n>` | Sets VT attack range (the sender sets `n` minus the follow distance). |
| `petrange`, `prange` | `^prange <n>` | Sets VT pet range. |
| `magerange`, `mrange` | `^mrange <n>` | Sets attack range on characters listed as mages in the settings. |
| `attackmagerange`, `amrange` | `^amrange <n>` | Same, for attack mages. |
| `supportmagerange`, `smrange` | `^smrange <n>` | Same, for support mages. |
| `supportrange`, `srange` | `^srange <n>` | Same, for support characters. |
| `archerrange`, `arange` | `^arange <n>` | Same, for archers. |
| `attackarcherrange`, `aarange` | `^aarange <n>` | Same, for attack archers. |
| `supportarcherrange`, `sarange` | `^sarange <n>` | Same, for support archers. |
| `meleerange` | `^meleerange <n>` | Same, for melee characters. |
| `fight` | `^fight` | Turns VT buffing and combat on. |
| `loot` | `^loot` | Turns VT looting on. |
| `buff` | `^buff` | Turns VT buffing on. |
| `fbuff` | `^fbuff` | Force-buffs and starts VT. |
| `peace` | `^peace` | Turns VT combat off and goes to peace mode. |
| `camp` | `^camp [range]` | Nav off, fight and loot on, optional attack range. |
| `nav` | `^nav tight\|normal\|loose` | Sets the VT follow distance (ignored by the sender). |
| `navt` | `^navt` | `nav tight`. |
| `navn` | `^navn` | `nav normal`. |
| `navl` | `^navl` | `nav loose`. |
| `formation` | `^formation <name>` | Sets attack range and looting from the character's formation settings. |
| `pets` | `^pets [on\|off]` | Pet summoning on or off (like `/re pets`). |
| `pmin`, `petdensity`, `petmin` | `^pmin <n>` | Sets VT's pet monster density. |
| `buffon` | `^buffon` | Turns VT buffing on. |
| `tele` | `^tele [<location\|town\|dungeon\|player>]` | PhatAC admin teleport; no argument teleports to the sender.  Not for a public server. |
| `teleinto` | `^teleinto <dungeon>` | Not implemented: throws. |
