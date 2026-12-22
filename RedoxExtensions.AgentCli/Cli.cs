using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

namespace RedoxExtensions.AgentCli;

public partial class Cli
{
    public const int ExitOk = 0;
    public const int ExitFailed = 1;
    public const int ExitUsage = 2;
    public const int ExitNoData = 3;

    private const int DefaultWaitTimeoutMs = 10000;
    private const int ReloadSettleTimeoutMs = 30000;

    private static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true };

    private const string Usage = """
        Usage: rectl [options] <command> [args]

        Talks to a RedoxExtensions agent bridge running inside acclient.  Enable it in game with
        '/re agent on' (read-only), '/re agent rw' (allow commands) or '/re agent full'.

        Options:
          -c, --character <name>   Client to talk to (exact or prefix match)
          --pid <pid>              Client to talk to by process id
          --dir <path>             Discovery directory (default: <install>\Logs\agent-bridge)
          --timeout <ms>           Timeout for wait, exec --wait and reload (default 10000)

        Commands:
          list                         Clients with the bridge enabled
          paths                        Install, discovery and VirindiTank directories (VT_DIR overrides the last)
          ping                         Bridge status for the selected client
          state                        Character, vitals, location and busy state
          characters                   Account, server and the characters on the selected client's account
          world [name-regex] [--class <c1,c2>] [--near <meters>] [--container <id>] [--offset <n>] [--limit <n>]
                                       Nearby objects, closest first (paged, --limit up to 200)
          inventory [name-regex] [--class <c1,c2>] [--container <id>] [--offset <n>] [--limit <n>]
                                       Inventory and equipped items, by name
          object <id>                  Every value Decal has for one object
          travel [--out <file>]        The character's travel profile for the trip planner (redox-travel-profile/1):
                                       level, PK status, Olthoi, vitae, which recall spells of the merged Atlas it
                                       knows, and its portal gems (count, and usedUp where the item's appraisal
                                       tells, else null).  Read-only.  Needs NavData (exit 3 without; takes
                                       [--navdata <dir>] [--overlay <dir>] [--server <name>] [--no-learned]).
          move <name-regex> --to <main|pack<N>|container id>
                                       Move matching inventory items into your main pack or a side pack (pack0 is
                                       the first in the inventory window), one at a time, confirming each.  Needs rw.
          key <name> [--hold <ms>]     Press a key in the client's window (posted to the window, which doesn't need
                                       focus): a DirectInput name as the keymap writes it, e.g. NUMPAD4 or DIK_LEFT.
                                       Held --hold ms (default 100, max 5000), and rectl returns once it's let go.
                                       Needs rw.
          camera <move> [--hold <ms>] [--keymap <path>]
                                       Press the key the keymap binds to a camera action: left, right, up, down,
                                       closer, farther, default, firstperson or lookdown.  Default keymap is
                                       Documents\Asheron's Call\ACClient.keymap.  Needs rw.
          camera rotate|tilt|zoom <n> [--rotate <n>] [--tilt <n>] [--zoom <n>] [--keymap <path>]
                                       Reset to the default view, then move the camera from it, all in steps of 10:
                                       rotate -360..360 degrees (positive right), tilt -90..90 degrees (positive up,
                                       toward top-down; it stops at about +70 and -85), zoom -100..100 percent of the
                                       way to the limit (positive in).  Options add the other moves to the same reset,
                                       e.g. rectl camera rotate 90 --tilt 30 --zoom -50.  Timed, so ballpark.  Needs rw.
          go <move>[:ms] [<move>[:ms] ...] [--hold <ms>] [--keymap <path>]
                                       Hold the movement keys the keymap binds, all starting together: forward, back,
                                       turnleft, turnright, strafeleft, straferight, jump (the hold charges it), stop,
                                       walk or runlock.  Default hold 1000 ms (100 for stop and runlock), e.g.
                                       rectl go forward:2000 turnright:400 runs an arc.  Keys are held as 1 s leases
                                       rectl renews, so they let go soon after rectl stops.  Stop VT first.  Needs rw.
          go turn <degrees> | go face <heading> [--timeout <ms>]
                                       Turn by -360..360 degrees (positive right) or to a heading (0 north, 90 east),
                                       watching the heading; ends within 5 degrees.  Needs rw.
          go forward|back|strafeleft|straferight --meters <m> [--timeout <ms>]
                                       Hold the key until the character is m meters from where it started.  Exit 1
                                       with "stuck" if it moves under 0.5 m in 2 s (a wall, a crowd).  Needs rw.
          go to <ew> <ns> [<ew> <ns> ...] [--radius <m>] [--stuck <ms>] [--timeout <ms>]
                                       Run to nav coordinates (decimal, east and north positive, e.g. 42.1 -33.7),
                                       one after another, steering while running and stopping within --radius
                                       (default 1.5 m) of the last.  --timeout is per point (default 60000).  Exit 1
                                       with "stuck" if it moves under 0.5 m in --stuck ms (default 3000) while
                                       running.  Stop VT first.  Needs rw.
          go trip <to> [--plan-only] [--stop-vt] [--profile <file>] [--avoid <name|id>] [--allow-quest]
                       [--no-gems] [--no-recalls] [--no-townnet] [--no-portals] [--format json|text]
                                       Drive once the way nav plan finds from where the character stands: walk (as
                                       go to --mesh), take portals, cast recalls, use gems.  <to> is as for nav plan.
                                       NPC teleports are not used.  Refuses when VT is running or can't be told
                                       (--stop-vt sends /vt stop first), on a read-only bridge, when dead or in
                                       portal space.  Never turns combat on or starts VT.  Each teleport's landing is
                                       checked; a way that fails is left out and planned again (at most 4 times).
                                       Progress on stderr, the run as JSON on stdout (redox-trip-run/1): outcome
                                       arrived (exit 0), stuck, died, noWay, cancelled, bridge or refused (exit 1).
                                       --plan-only prints the plan from here and sends nothing.  The go to --mesh
                                       tuning options (--radius, --replans, --portals, ...) apply to its walks.
                                       Docs: Feature-TripPlanner.md.  Needs rw.
          go to ... --mesh [--z <navz>] [--portals avoid|off|strict] [--into-portal] [--fallback straight|none]
                           [--portal-use auto|first|never] [--allow-detour] [--avoid-buildings] [--wall <m>] [--replans <n>]
                           [--obstacles Npc,Monster] [--doors on|off] [--plan-only] [--navdata <dir>]
                           [--goal-cell <hex>] [--ac <dats dir>]
                           [--overlay <dir>] [--server <name>] [--no-learned]
                                       Plans round walls, buildings and trees on the RynthNav navmesh and walks the
                                       path (several points are via points, each planned from where the character
                                       is).  Outdoors, in buildings and in dungeons (those two from the AC client
                                       dats); with no dats, or where nothing plans, it falls back to a straight
                                       line (--fallback none fails instead).  Needs NavData (exit
                                       3 without).  --timeout is per leg here, 0 or absent = automatic.  When
                                       stuck it opens a door next to it (/ub usel Door; --doors off to stop that),
                                       marks the spot, steps aside and plans again, up to --replans times a leg
                                       (default 4; 3 m of progress resets the count), then ends "stuck".  Live
                                       portals are avoided (--portals); NPCs are bent round, monsters too with
                                       --obstacles Npc,Monster ("" = none).  Monsters body-blocking give the hint
                                       "turn combat on": rectl never does.  --into-portal makes the last point a
                                       portal to enter: it walks in and, if that doesn't teleport, uses it with
                                       /ub usel <portal name> (--portal-use auto, first = walk to 2 m and use, never
                                       = walk in only).  --z is the height of the last point in VT units
                                       (meters/240).  --plan-only prints the plan from the current pose and doesn't
                                       move.  The JSON adds a "mesh" object with each leg's corners.  Legs in a
                                       building or dungeon are planned from the AC client dats (--ac <dir>, see nav
                                       dats); --goal-cell <hex> names the last point's indoor cell (else located).
          net [off] [--server <types>] [--client <types>]
                                       Show or set which network messages are journaled as "net" events.  Types
                                       are hex (F7B0 game events, F7B1 game actions) or "all".  Resets on reload.
          worldrec [status|on|off]     World Recorder: show it (default), or turn recording on or off for every
                                       client on the machine (on/off need rw).  Docs: Feature-WorldRecorder.md
          worldrec mobs [status|on|off]
                                       Its monster recording (mob records): show it (the status's "mobs"
                                       object), or turn it on or off for every client on the machine (needs rw)
          observer refresh [--timeout <ms>]
                                       Ask the World Observer for an analysis pass now (it waits up to 30 min
                                       between passes) and wait until its observed files are rewritten (default
                                       timeout 600000).  Use it before reading what clients just saw.  JSON out;
                                       exit 1 if no Observer runs, it is too old, or no answer in time.
          mobs where|density|near|along|avoid|missed|names|stats ...
                                       Monster spawn spots (navdata/overlay/<server>/monsters/spawns.observed.json):
                                       where a monster was seen, where most of it is, what a route or meta passes.
                                       Offline (near --char <Char> asks that client for the position).  JSON out.
                                       'rectl mobs help' lists the commands and options.  Docs: the mono repo's
                                       docs/design/MonsterRecorder.md
          exec <text> [--wait <regex>] [--kinds <k1,k2>]
                                       Run a chat command as if typed, optionally wait for a matching event
          events [--since <seq>] [--kinds <k1,k2>] [--max <n>]
                                       Recent events (kinds: chat, plugin, debug, command, net)
          wait <regex> [--since <seq>] [--kinds <k1,k2>]
                                       Wait for an event matching regex
          screenshot [--out <path>] [--scale <n>] [--crop <W>x<H>] [--blank-dialogs]
                                       Save the client's window as PNG, shrunk n times (default %TEMP%\rectl\<character>-<time>.png).
                                       --crop keeps a WxH pixel box at the center, where the character is.
                                       --blank-dialogs paints over the text in popup dialogs.  The window can be
                                       behind others but not minimized.
          reload                       Reload the plugin and wait until it's back
          dev [--repo <path>]          copy_dlls_debug.bat, then reload
          raw <json>                   Send a raw request (token is added)
          schedule add <command> --at <time> [--repeat once|daily] [--grace <min>]
                                       Schedule a chat command on the -c character (exact name; the bridge isn't
                                       needed).  <time>: HH:MM (next time it comes round), 'tomorrow HH:MM',
                                       YYYY-MM-DDTHH:MM or +<n>m.  Runs up to --grace minutes late (default 15).
          schedule list                All characters' scheduled commands, or only -c's
          schedule remove|enable|disable <id>
                                       Change one of -c's scheduled commands
          metatimeout list             Meta chain watch overrides from Global.json, or merged with -c's file
                                       (each timeout shows whether it comes from global or the character)
          metatimeout set <meta> <minutes> [--chain-state <state>]
                                       Set a meta's timeout (decimals allowed) in Global.json, or -c's file.
                                       Without --chain-state the plugin looks in the .met for one.
          metatimeout remove|rm <meta> Remove a meta's timeout from Global.json, or -c's file
          metatimeout fallback <command>|--clear
                                       Set (or clear) the command run when a timed out meta can't be moved on
          nav path <ew> <ns> [<z>] <ew> <ns> [<z>] [--mode auto|direct|graph] [--portals off|avoid|strict]
                   [--wall <m>] [--into-portal] [--no-guard] [--avoid-buildings] [--format json|walkto]
                                       Plan a walk on the RynthNav navmesh (offline: no game needed).  z is VT
                                       units (meters/240).  Prints the corners as JSON.  Exit 1 if the path is
                                       partial or there is none, 3 if there is no NavData.
          nav plan <from> <to> [--profile <file>] [--options <n>] [--format json|text] [--allow-quest]
                   [--avoid <name|id>]... [--no-gems] [--no-recalls] [--no-npcs] [--no-townnet] [--no-portals]
                   [--near <ew>,<ns>] [--place-type <type>] [--ac <dats dir>]
                                       The fastest trip by portals, Town Network, recalls, portal gems, NPC
                                       teleports and walking (offline).  A point: <ew>,<ns>[,<z>], nav:, map:,
                                       cell:<hex>,<x>,<y>,<z>, place:<name>, landblock:<hex> (a dungeon: anywhere
                                       in it); <to> also portal:<name|id> (go through it), <from> also anywhere
                                       (start with a gem or recall).  Recalls and gems need --profile
                                       (redox-travel-profile/1).  Exit 1 no way (the reason is in the JSON), 3 no
                                       NavData.  Docs: docs/design/Feature-TripPlanner.md
          nav plan --report-links      The links the planner builds from the Atlas, by kind and layer, and every
                                       portal or teleport left out with why
          nav find <name> [--type NPC|Vendor|Portal|Town|...] [--near <ew>,<ns>] [--wait <s>] [--limit <n>]
                                       Places in the merged Atlas (every layer, observed files included) whose
                                       name contains <name> (case, spaces, apostrophes, hyphens ignored): position,
                                       cell, layer, confidence, last seen, object id (guid) and the go to args.
                                       A place inside a dungeon is listed at the open map portal into it (no quest
                                       first, then nearest --near), with an "inside" block (landblock, cell,
                                       entrance).  --wait reloads until a match shows up, asking the Observer
                                       for a refresh after the first miss.  Exit 1 if none.
          nav scout <town>|<landblock>[,<landblock>...]|<ew>,<ns> [--radius <m>] [--from <ew>,<ns>] [--fresh] [--format json|walkto]
                                       Stops that bring every part of the area within sight range (the client
                                       gets every NPC, door and portal there, indoors included), ordered from
                                       --from.  Walk them with go to --mesh and run nav find after each.
                                       Skips what clients saw in the last 7 days (the Observer's
                                       learned/<server>/coverage.json) unless --fresh.
          A point can be place:<name> (quoted if it has spaces) in nav path and as go to --mesh's last point:
                                       the Atlas place of that name; indoors it sets the cell, --z and
                                       --goal-cell.  Inside a dungeon, go to --mesh place:<name> (alone) walks
                                       into the portal, waits to land, then walks on inside (to the place's own
                                       spot, else the most open reachable floor of its cell; needs the dats), and
                                       skips the portal when you're already in that dungeon.  Several matches fail
                                       unless --near <ew>,<ns> picks one (--place-type narrows by type).
          nav info <ew> <ns> | <landblock hex>
                                       Tile kind, floors, wall distance and nearest portals at a point
          nav path --from-cell <landcell> <x> <y> <z> --to-cell <landcell> <x> <y> <z> (or nav points for either end)
                   [--hint <landblock>] [--extra <m>] [--climb-clear <m>] [--allow-drops] [--densify] [--indoor-only] [--indoor-climbs] [--no-structures] [--keepout <ew>,<ns>,<navz>,<r>]...
                   [--ac <dats dir>] [--format json|spec|walkto]
                                       Indoor and dungeon paths from the AC client dats (nav ends in a dungeon are
                                       located on its floors).  spec prints vtnav.py spec lines.
          nav dats [--ac <dir>]        Where the AC client dats were found, their stamp, and a smoke read (JSON)
          nav cells <landblock> [--cell <hex>] [--stabs]
                                       A landblock's indoor cells: floors, walls, doorways (width, floor heights)
          nav locate <ew> <ns> [<navz>] [--hint <landblock>]
                                       The indoor cell (dungeon or building) under a nav point, or the outdoor cell
          nav index [--rebuild]        Build or print the dungeon index (cached per dats stamp)
          nav townnet-check [--townnet <townnet.json>]
                                       Re-plan every Town Network walk with the indoor engine and compare (exit 1
                                       unless all pass)
          nav groundtruth --legs <legs.json> [--climb-clear <m>] [--ac <dir>]
                                       Locate, plan and trace proven nav legs indoors ([{name, points: [[ew, ns,
                                       navz], ...]}]); one JSON result per leg
          nav where                    Where the NavData, overlays and server were found (JSON)
          nav check                    nav where, plus the resolution trail, the set id and a graph/tile
                                       agreement sample; exit 1 on any problem
          nav emit --request <file|-> | <from> <to> [--via <pt>]... [--type once|circular|linear]
                   [--avoid <pt>,<r>]... [--clearance M] [--open-spacing M] [--near-spacing M] [--tight-spacing M]
                   [--arrive M] [--portal-radius 5,3.5,2.5] [--max-detour R] [--no-avoid-portals]
                   [--target-portal <name> --portal-at <pt>] [--accept codes] [--mode auto|direct|graph]
                                       Generate a VT nav as JSON from a request (points: nav:<ew>,<ns>[,<z>],
                                       cell:<hex>,<x>,<y>,<z>, map:<ns>N,<ew>E).  A JSON array is a batch.
                                       Exit 1 on validation errors (JSON still printed), 2 on a bad request.
          nav validate --points <file|-> [--type once|circular|linear] [--target-portal <pt>] [--builder-prefix aF]
                                       Check nav nodes (JSON) against the mesh: off-mesh points, blocked segments,
                                       portals, stub tiles, /re in aF builders, spacing (segments over 150 m
                                       are not clearance-checked: use nav clearance)
          nav clearance --points <file|-> [--step M] [--max M] [--min M] [--depth-max M] [--strict-z] [--samples]
                                       Wall clearance along polylines, NavData opened once: {"step":0.5,"max":5,
                                       "min":1.5,"lines":[{"id":..,"points":[[ew,ns,navz?],..]}]}.  Per segment:
                                       minWall, where (at), the wall's point and normal (wall: nx, ny east/north),
                                       samples off the mesh (offMesh: count, first), maxDepth (how far off the
                                       mesh the walk goes, capped at --depth-max, default 6) and deepest, and
                                       with --min tight and pushTo (the wall's point + normal * min).  The mesh
                                       is eroded 0.5 m, so minWall 0-1 m is a brush; maxDepth > 0 is a walk into
                                       something.  A z with no floor is replaced by the ground (zFixed) unless
                                       --strict-z.  Exit 1 when a segment is under --min, 2 on a bad request
                                       (nav takes [--navdata <dir>] [--overlay <dir>] [--server <name>] [--no-learned])

        If exactly one client has the bridge enabled it's used automatically.
        """;

    private readonly TextWriter _out;
    private readonly TextWriter _err;
    private readonly Func<string, string> _getEnv;
    private readonly Func<int, bool> _isAlive;
    private readonly Func<DateTime> _now;

    public Cli(TextWriter output, TextWriter error, Func<string, string> getEnv = null, Func<int, bool> isAlive = null, Func<DateTime> now = null)
    {
        this._out = output;
        this._err = error;
        this._getEnv = getEnv ?? Environment.GetEnvironmentVariable;
        this._isAlive = isAlive;
        this._now = now ?? (() => DateTime.Now);
    }

    public int Run(string[] args)
    {
        try
        {
            if (args.Length > 0 && args[0].Equals("mobs", StringComparison.OrdinalIgnoreCase))
                return this.Mobs(args[1..]);
            return this.RunParsed(Arguments.Parse(args));
        }
        catch (ArgumentException e)
        {
            this._err.WriteLine(e.Message);
            return ExitUsage;
        }
    }

    private int RunParsed(Arguments parsed)
    {
        if (parsed.Command == null || parsed.Command is "help" or "-h" or "--help")
        {
            this._out.WriteLine(Usage);
            return parsed.Command == null ? ExitUsage : ExitOk;
        }

        var locator = new InstanceLocator(InstanceLocator.ResolveDirectory(parsed.Get("dir"), this._getEnv), this._isAlive);

        if (parsed.Command == "list")
            return this.List(locator);
        if (parsed.Command == "paths")
            return this.Paths(locator);
        if (parsed.Command == "schedule")
            return this.Schedule(locator, parsed);
        if (parsed.Command == "metatimeout")
            return this.MetaTimeout(locator, parsed);
        if (parsed.Command == "nav")
            return this.Nav(parsed);
        if (parsed.Command == "observer")
            return this.Observer(parsed);

        var instance = locator.Select(parsed.Get("character"), parsed.GetInt("pid"), out var selectError);
        if (instance == null)
        {
            this._err.WriteLine(selectError);
            return ExitUsage;
        }

        var timeoutMs = parsed.GetInt("timeout") ?? DefaultWaitTimeoutMs;

        try
        {
            return parsed.Command switch
            {
                "ping" => this.Simple(instance, "ping", null),
                "state" => this.Simple(instance, "state", null),
                "characters" => this.Simple(instance, "characters", null),
                "world" => this.World(instance, parsed, "landscape"),
                "inventory" => this.World(instance, parsed, "inventory"),
                "object" => this.Object(instance, parsed),
                "net" => this.Net(instance, parsed),
                "worldrec" => this.WorldRec(instance, parsed),
                "travel" => this.Travel(instance, parsed),
                "screenshot" => this.Screenshot(instance, parsed),
                "move" => this.Move(instance, parsed),
                "key" => this.Key(instance, parsed),
                "camera" => this.Camera(instance, parsed),
                "go" => this.Go(instance, parsed),
                "exec" => this.Exec(instance, parsed, timeoutMs),
                "events" => this.Events(instance, parsed),
                "wait" => this.Wait(instance, parsed, timeoutMs),
                "reload" => this.Reload(instance, timeoutMs),
                "dev" => this.Dev(instance, parsed, timeoutMs),
                "raw" => this.Raw(instance, parsed),
                _ => this.UnknownCommand(parsed.Command)
            };
        }
        catch (Exception e) when (e is IOException or JsonException or System.Net.Sockets.SocketException)
        {
            this._err.WriteLine($"Talking to {instance.Character} (pid {instance.Pid}, port {instance.Port}) failed: {e.Message}");
            return ExitFailed;
        }
    }

    private int UnknownCommand(string command)
    {
        this._err.WriteLine($"Unknown command '{command}'.  Run 'rectl help'.");
        return ExitUsage;
    }

    private int List(InstanceLocator locator)
    {
        var all = locator.FindAll();
        var array = new JsonArray(all.Select(i => (JsonNode)new JsonObject
        {
            ["character"] = i.Character,
            ["server"] = i.Server,
            ["pid"] = i.Pid,
            ["port"] = i.Port,
            ["mode"] = i.Mode,
        }).ToArray());
        this.WriteJson(array);
        return ExitOk;
    }

    private int Paths(InstanceLocator locator)
    {
        var vt = InstanceLocator.ResolveVTankDirectory(this._getEnv);
        this.WriteJson(new JsonObject
        {
            ["install"] = InstanceLocator.ResolveInstallDirectory(this._getEnv),
            ["discovery"] = locator.Directory,
            ["vt"] = vt,
            ["vtExists"] = vt != null && System.IO.Directory.Exists(vt),
        });
        return vt == null ? ExitFailed : ExitOk;
    }

    private int Simple(BridgeInstance instance, string cmd, Dictionary<string, JsonNode> fields)
    {
        using var client = Connect(instance, DefaultWaitTimeoutMs);
        return this.Report(client.Send(cmd, fields));
    }

    private int World(BridgeInstance instance, Arguments parsed, string scope)
    {
        var fields = new Dictionary<string, JsonNode> { ["scope"] = scope };
        if (parsed.Positionals.Count > 0)
            fields["name"] = string.Join(" ", parsed.Positionals);
        if (parsed.Get("class") is { } classes)
            fields["class"] = KindsArray(classes);
        if (parsed.GetLong("container") is { } container)
            fields["container"] = container;
        if (parsed.Get("near") is { } near)
            fields["maxDistance"] = near;
        if (parsed.GetInt("offset") is { } offset)
            fields["offset"] = offset;
        if (parsed.GetInt("limit") is { } limit)
            fields["limit"] = limit;

        return this.Simple(instance, "world", fields);
    }

    private int Object(BridgeInstance instance, Arguments parsed)
    {
        if (parsed.Positionals.Count != 1 || !long.TryParse(parsed.Positionals[0], out var objectId))
        {
            this._err.WriteLine("object needs one object id, e.g. rectl object -263199647");
            return ExitUsage;
        }

        return this.Simple(instance, "object", new Dictionary<string, JsonNode> { ["objectId"] = objectId });
    }

    private const int MoveConfirmTimeoutMs = 15000;
    private const int MoveConfirmPollMs = 150;
    private const int MoveMaxPasses = 5;

    private enum MoveOutcome { Arrived, Merged, TimedOut }

    /// <summary>
    /// Moves every inventory item whose name matches into one container, one at a time.  Each move is confirmed by
    /// watching the item before the next is sent.  Repeats until nothing matching is left outside the destination
    /// (stack merges can leave a remainder behind).  Stops at the first failure.
    /// </summary>
    private int Move(BridgeInstance instance, Arguments parsed)
    {
        var name = string.Join(" ", parsed.Positionals);
        var toText = parsed.Get("to");
        if (name.Length == 0 || string.IsNullOrEmpty(toText))
        {
            this._err.WriteLine("move needs a name regex and --to <main|pack<N>|container id>, e.g. rectl move \"^Titan Mana Charge$\" --to pack0");
            return ExitUsage;
        }

        using var client = Connect(instance, DefaultWaitTimeoutMs);

        long? to = this.ResolveContainer(client, toText, out var resolveError);
        if (to == null)
        {
            this._err.WriteLine(resolveError);
            return resolveError.StartsWith("--to") ? ExitUsage : ExitFailed;
        }

        var moved = 0;
        var merged = 0;
        var alreadyThere = 0;
        int? matched = null;
        JsonObject failure = null;

        // Stacks can merge with a stack already in the destination.  The moved item then disappears, or the server
        // tops up the destination stack and leaves the rest behind with a new stack size.  Either counts as merged,
        // and the next pass picks up whatever is still outside the destination.
        for (var pass = 0; pass < MoveMaxPasses && failure == null; pass++)
        {
            var items = this.FindInventory(client, name, out var queryError);
            if (items == null)
                return this.Report(queryError);

            var pending = items.Where(item => item["container"]?.GetValue<long>() != to).ToList();
            if (matched == null)
            {
                matched = items.Count;
                alreadyThere = items.Count - pending.Count;
            }

            if (pending.Count == 0)
                break;

            if (pass == MoveMaxPasses - 1)
            {
                failure = new JsonObject { ["error"] = $"{pending.Count} item(s) still not in {to} after {MoveMaxPasses} passes" };
                break;
            }

            foreach (var item in pending)
            {
                var id = item["id"].GetValue<long>();
                var response = client.Send("move", new Dictionary<string, JsonNode> { ["objectId"] = id, ["container"] = to.Value });
                if (!IsOk(response))
                {
                    failure = new JsonObject { ["objectId"] = id, ["error"] = response["error"]?.GetValue<string>() };
                    break;
                }

                var outcome = this.WaitForMove(client, id, to.Value, StackOf(item));
                if (outcome == MoveOutcome.TimedOut)
                {
                    failure = new JsonObject { ["objectId"] = id, ["error"] = $"Still not in {to} after {MoveConfirmTimeoutMs} ms" };
                    break;
                }

                if (outcome == MoveOutcome.Arrived)
                    moved++;
                else
                    merged++;
            }
        }

        var result = new JsonObject
        {
            ["matched"] = matched ?? 0,
            ["moved"] = moved,
            ["merged"] = merged,
            ["alreadyThere"] = alreadyThere,
            ["container"] = to.Value,
        };
        if (failure != null)
            result["failed"] = failure;

        this.WriteJson(result);
        return failure == null ? ExitOk : ExitFailed;
    }

    /// <summary>
    /// "main" is the character, "pack&lt;N&gt;" the side pack at slot N (0 = first in the inventory window, the same
    /// order mudsort uses), anything else a container id.
    /// </summary>
    private long? ResolveContainer(BridgeClient client, string text, out string error)
    {
        error = null;
        var lowered = text.Trim().ToLowerInvariant();

        if (lowered == "main")
        {
            var state = client.Send("state");
            if (!IsOk(state))
            {
                error = state["error"]?.GetValue<string>() ?? "state failed";
                return null;
            }
            return state["result"]["character"]["id"].GetValue<long>();
        }

        if (lowered.StartsWith("pack") && int.TryParse(lowered.Substring(4), out var slot))
        {
            var packs = client.Send("world", new Dictionary<string, JsonNode> { ["scope"] = "inventory", ["class"] = "Container", ["limit"] = 200 });
            if (!IsOk(packs))
            {
                error = packs["error"]?.GetValue<string>() ?? "world failed";
                return null;
            }

            foreach (var pack in packs["result"]["objects"].AsArray())
            {
                if (pack["slot"]?.GetValue<int>() == slot)
                    return pack["id"].GetValue<long>();
            }

            error = $"No side pack in slot {slot}";
            return null;
        }

        if (long.TryParse(text, out var id))
            return id;

        error = $"--to must be main, pack<N> or a container id, not '{text}'";
        return null;
    }

    /// <summary>All inventory items matching the name regex, across pages.  Null (with the failed response) on error.</summary>
    private List<JsonNode> FindInventory(BridgeClient client, string name, out JsonObject error)
    {
        error = null;
        var items = new List<JsonNode>();
        var offset = 0;
        while (true)
        {
            var page = client.Send("world", new Dictionary<string, JsonNode>
            {
                ["scope"] = "inventory",
                ["name"] = name,
                ["offset"] = offset,
                ["limit"] = 200,
            });
            if (!IsOk(page))
            {
                error = page;
                return null;
            }

            foreach (var item in page["result"]["objects"].AsArray())
                items.Add(item);

            if (page["result"]["nextOffset"] is JsonValue next)
                offset = next.GetValue<int>();
            else
                return items;
        }
    }

    /// <summary>Stack size as the bridge reports it; "stack" is left out for single items.</summary>
    private static int StackOf(JsonNode item) => item["stack"]?.GetValue<int>() ?? 1;

    /// <summary>
    /// Watches one moved item until it's in the destination (arrived), is gone or has a different stack size
    /// (merged), or the timeout runs out.
    /// </summary>
    private MoveOutcome WaitForMove(BridgeClient client, long objectId, long container, int stack)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(MoveConfirmTimeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            Thread.Sleep(MoveConfirmPollMs);
            var response = client.Send("object", new Dictionary<string, JsonNode> { ["objectId"] = objectId });
            if (!IsOk(response))
            {
                if (response["error"]?.GetValue<string>()?.Contains("No object with id") == true)
                    return MoveOutcome.Merged;
                continue;
            }

            var result = response["result"];
            if (result["container"]?.GetValue<long>() == container)
                return MoveOutcome.Arrived;
            if (StackOf(result) != stack)
                return MoveOutcome.Merged;
        }
        return MoveOutcome.TimedOut;
    }

    private int Screenshot(BridgeInstance instance, Arguments parsed)
    {
        if (!OperatingSystem.IsWindows())
        {
            this._err.WriteLine("screenshot uses PrintWindow and only works on Windows.");
            return ExitUsage;
        }

        var path = parsed.Get("out") ?? Path.Combine(
            Path.GetTempPath(), "rectl", $"{instance.Character}-{DateTime.Now:yyyyMMdd-HHmmss}.png");

        try
        {
            var crop = parsed.Get("crop") is { } cropText ? ScreenCapture.ParseSize(cropText) : ((int, int)?)null;
            var shot = ScreenCapture.CaptureToPng(instance.Pid, path, parsed.GetInt("scale") ?? 1, crop, parsed.Has("blank-dialogs"));
            var json = new JsonObject
            {
                ["path"] = Path.GetFullPath(path),
                ["width"] = shot.Width,
                ["height"] = shot.Height,
                ["window"] = new JsonObject { ["width"] = shot.WindowWidth, ["height"] = shot.WindowHeight },
                ["character"] = instance.Character,
                ["pid"] = instance.Pid,
            };
            if (shot.Crop is { } box)
                json["crop"] = new JsonObject { ["left"] = box.Left, ["top"] = box.Top, ["width"] = box.Width, ["height"] = box.Height };
            if (shot.Dialogs != null)
            {
                json["dialogs"] = new JsonArray(shot.Dialogs.Select(d => (JsonNode)new JsonObject
                {
                    ["left"] = d.Left,
                    ["top"] = d.Top,
                    ["width"] = d.Width,
                    ["height"] = d.Height,
                    ["blankedPixels"] = d.BlankedPixels,
                }).ToArray());
            }
            this.WriteJson(json);
            return ExitOk;
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            this._err.WriteLine($"Screenshot of {instance.Character} (pid {instance.Pid}) failed: {e.Message}");
            return ExitFailed;
        }
    }

    private int WorldRec(BridgeInstance instance, Arguments parsed)
    {
        var action = parsed.Positionals.Count > 0 ? parsed.Positionals[0].ToLowerInvariant() : "status";
        var max = 1;
        if (action == "mobs")
        {
            var sub = parsed.Positionals.Count > 1 ? parsed.Positionals[1].ToLowerInvariant() : "status";
            action = sub is "status" or "on" or "off" ? "mobs-" + sub : "?";
            max = 2;
        }

        if (parsed.Positionals.Count > max || (action != "status" && action != "on" && action != "off"
                                               && action != "mobs-status" && action != "mobs-on" && action != "mobs-off"))
        {
            this._err.WriteLine("Use: rectl worldrec [status|on|off] | rectl worldrec mobs [status|on|off]");
            return ExitUsage;
        }

        return this.Simple(instance, "worldrec", new Dictionary<string, JsonNode> { ["action"] = action });
    }

    private int Net(BridgeInstance instance, Arguments parsed)
    {
        var fields = new Dictionary<string, JsonNode>();
        foreach (var positional in parsed.Positionals)
        {
            if (!positional.Equals("off", StringComparison.OrdinalIgnoreCase))
            {
                this._err.WriteLine($"Unknown net argument '{positional}'.  Use: rectl net [off] [--server <types>] [--client <types>]");
                return ExitUsage;
            }
            fields["off"] = true;
        }

        if (parsed.Get("server") is { } server)
            fields["server"] = KindsArray(server);
        if (parsed.Get("client") is { } client)
            fields["client"] = KindsArray(client);

        return this.Simple(instance, "net", fields);
    }

    private int Exec(BridgeInstance instance, Arguments parsed, int timeoutMs)
    {
        var text = string.Join(" ", parsed.Positionals);
        if (text.Length == 0)
        {
            this._err.WriteLine("exec needs the command text, e.g. rectl exec /vt start");
            return ExitUsage;
        }

        if (LooksLikeConvertedPath(text))
        {
            this._err.WriteLine($"Not sent: \"{text}\" starts with a file path.  A shell such as Git Bash turned the " +
                                "command's leading / into a path.  Run rectl from cmd or PowerShell, or set " +
                                "MSYS_NO_PATHCONV=1.");
            return ExitUsage;
        }

        using var client = Connect(instance, timeoutMs);
        var execResponse = client.Send("exec", new Dictionary<string, JsonNode> { ["text"] = text });

        var waitRegex = parsed.Get("wait");
        if (waitRegex == null || !IsOk(execResponse))
            return this.Report(execResponse);

        var waitResponse = client.Send("wait", this.WaitFields(waitRegex, execResponse["result"]?["seq"]?.GetValue<double>(), parsed, timeoutMs));
        if (!IsOk(waitResponse))
            return this.Report(waitResponse);

        var combined = new JsonObject
        {
            ["exec"] = execResponse["result"]?.DeepClone(),
            ["wait"] = waitResponse["result"]?.DeepClone(),
        };
        this.WriteJson(combined);
        return IsMatched(waitResponse) ? ExitOk : this.NotMatched(waitRegex);
    }

    private int Events(BridgeInstance instance, Arguments parsed)
    {
        var fields = new Dictionary<string, JsonNode>();
        if (parsed.GetLong("since") is { } since)
            fields["since"] = since;
        if (parsed.GetInt("max") is { } max)
            fields["max"] = max;
        if (parsed.Get("kinds") is { } kinds)
            fields["kinds"] = KindsArray(kinds);

        return this.Simple(instance, "events", fields);
    }

    private int Wait(BridgeInstance instance, Arguments parsed, int timeoutMs)
    {
        var regex = string.Join(" ", parsed.Positionals);
        if (regex.Length == 0)
        {
            this._err.WriteLine("wait needs a regex, e.g. rectl wait \"Route saved\"");
            return ExitUsage;
        }

        using var client = Connect(instance, timeoutMs);
        var response = client.Send("wait", this.WaitFields(regex, parsed.GetLong("since"), parsed, timeoutMs));
        var exit = this.Report(response);
        return exit == ExitOk && !IsMatched(response) ? this.NotMatched(regex) : exit;
    }

    private int Reload(BridgeInstance instance, int timeoutMs)
    {
        using (var client = Connect(instance, timeoutMs + ReloadSettleTimeoutMs))
        {
            var response = client.Send("reload");
            if (!IsOk(response) && !IsGameThreadTimeout(response))
                return this.Report(response);
        }

        var deadline = DateTime.UtcNow.AddMilliseconds(Math.Max(timeoutMs, ReloadSettleTimeoutMs));
        JsonObject lastPing = null;
        while (DateTime.UtcNow < deadline)
        {
            using (var client = Connect(instance, DefaultWaitTimeoutMs))
            {
                lastPing = client.Send("ping");
                var result = lastPing["result"];
                if (IsOk(lastPing) && result?["pluginLoaded"]?.GetValue<bool>() == true && result["handlers"] is JsonArray handlers && handlers.Count > 0)
                    return this.Report(lastPing);
            }
            Thread.Sleep(250);
        }

        this._err.WriteLine("Plugin did not come back after reload.");
        if (lastPing != null)
            this.WriteJson(lastPing);
        return ExitFailed;
    }

    private int Dev(BridgeInstance instance, Arguments parsed, int timeoutMs)
    {
        // Else the checkout this rectl was built in: it may be run from the repo that holds this one as a submodule.
        var repo = parsed.Get("repo") is { } given
            ? Path.GetFullPath(given)
            : FindRepoRoot(Directory.GetCurrentDirectory()) ?? FindRepoRoot(AppContext.BaseDirectory);
        if (repo == null)
        {
            this._err.WriteLine("Couldn't find the repo root (RedoxExtensions.slnx).  Pass --repo <path>.");
            return ExitUsage;
        }

        if (!OperatingSystem.IsWindows())
        {
            this._err.WriteLine("dev runs copy_dlls_debug.bat and only works on Windows.");
            return ExitUsage;
        }

        // Full path: cmd.exe won't look in the current directory when NoDefaultCurrentDirectoryInExePath is set.
        var startInfo = new ProcessStartInfo("cmd.exe", $"/c \"\"{Path.Combine(repo, "copy_dlls_debug.bat")}\"\"")
        {
            WorkingDirectory = repo,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        using (var process = Process.Start(startInfo))
        {
            process.OutputDataReceived += (_, e) => { if (e.Data != null) this._err.WriteLine(e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data != null) this._err.WriteLine(e.Data); };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            process.WaitForExit();

            if (process.ExitCode != 0)
            {
                this._err.WriteLine($"copy_dlls_debug.bat failed with exit code {process.ExitCode}; not reloading.");
                return ExitFailed;
            }
        }

        return this.Reload(instance, timeoutMs);
    }

    private int Raw(BridgeInstance instance, Arguments parsed)
    {
        var text = string.Join(" ", parsed.Positionals);
        if (JsonNode.Parse(text) is not JsonObject request)
        {
            this._err.WriteLine("raw needs a JSON object, e.g. rectl raw '{\"cmd\":\"ping\"}'");
            return ExitUsage;
        }

        using var client = Connect(instance, DefaultWaitTimeoutMs + MaxTimeout(request));
        return this.Report(client.SendRaw(request));
    }

    private Dictionary<string, JsonNode> WaitFields(string regex, double? since, Arguments parsed, int timeoutMs)
    {
        var fields = new Dictionary<string, JsonNode>
        {
            ["regex"] = regex,
            ["timeoutMs"] = timeoutMs,
        };
        if (since.HasValue)
            fields["since"] = since.Value;
        if (parsed.Get("kinds") is { } kinds)
            fields["kinds"] = KindsArray(kinds);
        return fields;
    }

    private int Report(JsonObject response)
    {
        if (IsOk(response))
        {
            this.WriteJson(response["result"]);
            return ExitOk;
        }

        this._err.WriteLine(response["error"]?.GetValue<string>() ?? response.ToJsonString());
        return ExitFailed;
    }

    private int NotMatched(string regex)
    {
        this._err.WriteLine($"Timed out waiting for /{regex}/");
        return ExitFailed;
    }

    private void WriteJson(JsonNode node)
    {
        this._out.WriteLine(node?.ToJsonString(PrettyJson) ?? "null");
    }

    private static BridgeClient Connect(BridgeInstance instance, int timeoutMs) => new(instance.Port, instance.Token, timeoutMs + 5000);

    /// <summary>
    /// True for chat text that starts with a Windows path ("C:/Program Files/Git/vt start"): Git Bash converts an
    /// argument's leading / into its install folder, and no in-game command starts with a drive letter.
    /// </summary>
    internal static bool LooksLikeConvertedPath(string text) =>
        text.Length >= 3 && char.IsAsciiLetter(text[0]) && text[1] == ':' && (text[2] == '/' || text[2] == '\\');

    internal static bool IsOk(JsonObject response) => response["ok"]?.GetValue<bool>() == true;

    private static bool IsMatched(JsonObject response) => response["result"]?["matched"]?.GetValue<bool>() == true;

    private static bool IsGameThreadTimeout(JsonObject response) => response["error"]?.GetValue<string>()?.StartsWith("TimeoutException") == true;

    private static int MaxTimeout(JsonObject request) => request["timeoutMs"] is JsonValue v && v.TryGetValue<double>(out var ms) ? (int)ms : 0;

    private static JsonArray KindsArray(string kinds) =>
        new(kinds.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(k => (JsonNode)k).ToArray());

    private static string FindRepoRoot(string start)
    {
        for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "RedoxExtensions.slnx")))
                return dir.FullName;
        }
        return null;
    }

    private class Arguments
    {
        private static readonly Dictionary<string, string> OptionNames = new()
        {
            ["-c"] = "character",
            ["--character"] = "character",
            ["--pid"] = "pid",
            ["--dir"] = "dir",
            ["--timeout"] = "timeout",
            ["--from"] = "from",
            ["--place-type"] = "place-type",
            ["--wait"] = "wait",
            ["--kinds"] = "kinds",
            ["--since"] = "since",
            ["--max"] = "max",
            ["--repo"] = "repo",
            ["--class"] = "class",
            ["--container"] = "container",
            ["--near"] = "near",
            ["--offset"] = "offset",
            ["--limit"] = "limit",
            ["--server"] = "server",
            ["--client"] = "client",
            ["--out"] = "out",
            ["--scale"] = "scale",
            ["--to"] = "to",
            ["--at"] = "at",
            ["--repeat"] = "repeat",
            ["--grace"] = "grace",
            ["--chain-state"] = "chain-state",
            ["--hold"] = "hold",
            ["--keymap"] = "keymap",
            ["--rotate"] = "rotate",
            ["--tilt"] = "tilt",
            ["--zoom"] = "zoom",
            ["--meters"] = "meters",
            ["--radius"] = "radius",
            ["--stuck"] = "stuck",
            ["--crop"] = "crop",
            ["--navdata"] = "navdata",
            ["--overlay"] = "overlay",
            ["--hint"] = "hint",
            ["--mode"] = "mode",
            ["--portals"] = "portals",
            ["--wall"] = "wall",
            ["--format"] = "format",
            ["--request"] = "request",
            ["--base-dir"] = "base-dir",
            ["--accept"] = "accept",
            ["--via"] = "via",
            ["--avoid"] = "avoid",
            ["--type"] = "type",
            ["--clearance"] = "clearance",
            ["--open-spacing"] = "open-spacing",
            ["--near-spacing"] = "near-spacing",
            ["--tight-spacing"] = "tight-spacing",
            ["--arrive"] = "arrive",
            ["--portal-radius"] = "portal-radius",
            ["--max-detour"] = "max-detour",
            ["--target-portal"] = "target-portal",
            ["--portal-at"] = "portal-at",
            ["--points"] = "points",
            ["--builder-prefix"] = "builder-prefix",
            ["--z"] = "z",
            ["--goal-cell"] = "goal-cell",
            ["--portal-use"] = "portal-use",
            ["--fallback"] = "fallback",
            ["--replans"] = "replans",
            ["--obstacles"] = "obstacles",
            ["--doors"] = "doors",
            ["--ac"] = "ac",
            ["--cell"] = "cell",
            ["--townnet"] = "townnet",
            ["--from-cell"] = "from-cell",
            ["--to-cell"] = "to-cell",
            ["--extra"] = "extra",
            ["--climb-clear"] = "climb-clear",
            ["--keepout"] = "keepout",
            ["--legs"] = "legs",
            ["--step"] = "step",
            ["--min"] = "min",
            ["--depth-max"] = "depth-max",
            ["--profile"] = "profile",
            ["--options"] = "options",
        };

        /// <summary>Options that take more than one value (joined with spaces).</summary>
        private static readonly Dictionary<string, int> OptionArity = new() { ["from-cell"] = 4, ["to-cell"] = 4 };

        private static readonly HashSet<string> RepeatedOptions = new() { "via", "avoid", "keepout" };

        private static readonly Dictionary<string, string> FlagNames = new()
        {
            ["--blank-dialogs"] = "blank-dialogs",
            ["--no-learned"] = "no-learned",
            ["--strict-lock"] = "strict-lock",
            ["--into-portal"] = "into-portal",
            ["--no-guard"] = "no-guard",
            ["--avoid-buildings"] = "avoid-buildings",
            ["--no-avoid-portals"] = "no-avoid-portals",
            ["--allow-plan"] = "allow-plan",
            ["--json"] = "json",
            ["--mesh"] = "mesh",
            ["--allow-detour"] = "allow-detour",
            ["--plan-only"] = "plan-only",
            ["--stabs"] = "stabs",
            ["--allow-drops"] = "allow-drops",
            ["--indoor-only"] = "indoor-only",
            ["--indoor-climbs"] = "indoor-climbs",
            ["--no-structures"] = "no-structures",
            ["--densify"] = "densify",
            ["--rebuild"] = "rebuild",
            ["--fresh"] = "fresh",
            ["--samples"] = "samples",
            ["--strict-z"] = "strict-z",
            ["--report-links"] = "report-links",
            ["--allow-quest"] = "allow-quest",
            ["--no-gems"] = "no-gems",
            ["--no-recalls"] = "no-recalls",
            ["--no-npcs"] = "no-npcs",
            ["--no-townnet"] = "no-townnet",
            ["--no-portals"] = "no-portals",
            ["--stop-vt"] = "stop-vt",
        };

        private readonly Dictionary<string, string> _options = new();

        public string Command { get; private set; }

        public List<string> Positionals { get; } = new();

        public static Arguments Parse(string[] args)
        {
            var result = new Arguments();
            for (var i = 0; i < args.Length; i++)
            {
                var arg = args[i];
                // --name=value is the same as --name value (a value that starts with '-', like --from=-1.8,-21.5,
                // needs no quoting this way).
                string inline = null;
                var eq = arg.StartsWith("--", StringComparison.Ordinal) ? arg.IndexOf('=') : -1;
                if (result.Command != "raw" && eq > 2 && OptionNames.ContainsKey(arg[..eq]))
                {
                    inline = arg[(eq + 1)..];
                    arg = arg[..eq];
                }

                if (result.Command != "raw" && OptionNames.TryGetValue(arg, out var name))
                {
                    var arity = OptionArity.TryGetValue(name, out var n) ? n : 1;
                    var fromNext = inline == null ? arity : arity - 1;
                    if (i + fromNext >= args.Length)
                        throw new ArgumentException(arity == 1 ? $"{arg} needs a value" : $"{arg} needs {arity} values");
                    var parts = args.Skip(i + 1).Take(fromNext);
                    var value = string.Join(" ", inline == null ? parts : new[] { inline }.Concat(parts));
                    i += fromNext;
                    result._options[name] = RepeatedOptions.Contains(name) && result._options.TryGetValue(name, out var earlier)
                        ? earlier + "\n" + value
                        : value;
                }
                else if (result.Command != "raw" && FlagNames.TryGetValue(arg, out var flag))
                {
                    result._options[flag] = "true";
                }
                else if (result.Command == null)
                {
                    result.Command = arg.ToLowerInvariant();
                }
                else
                {
                    result.Positionals.Add(arg);
                }
            }
            return result;
        }

        public string Get(string name) => this._options.TryGetValue(name, out var value) ? value : null;

        public bool Has(string name) => this._options.ContainsKey(name);

        /// <summary>Sets an option after parsing (a place: point expands into --to-cell, --z, --goal-cell).</summary>
        public void Set(string name, string value) => this._options[name] = value;

        public void Remove(string name) => this._options.Remove(name);

        public int? GetInt(string name) => this.Get(name) is { } v ? int.TryParse(v, out var i) ? i : throw new ArgumentException($"--{name} must be a number") : null;

        public long? GetLong(string name) => this.Get(name) is { } v ? long.TryParse(v, out var l) ? l : throw new ArgumentException($"--{name} must be a number") : null;
    }
}
