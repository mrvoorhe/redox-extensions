#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

using RedoxExtensions.AgentCli.NavEmit;
using RedoxExtensions.Nav;
using RedoxExtensions.Nav.Trips;

namespace RedoxExtensions.AgentCli;

/// <summary>rectl nav plan: the fastest trip by teleports and walking (Plan-TripPlanner §7).  Offline.</summary>
public partial class Cli
{
    private const string PlanUsage =
        "Usage: rectl nav plan <from> <to> [--profile <file>] [--options <n>] [--format json|text] | rectl nav plan --report-links";

    private sealed record TripEnd(TripPos? At, TripGoal? Goal, string Text);

    private int NavPlan(Arguments parsed, List<string> rest)
    {
        var format = (parsed.Get("format") ?? "json").ToLowerInvariant();
        if (format is not ("json" or "text"))
            throw new ArgumentException("--format must be json or text");
        var ways = parsed.GetInt("options") ?? 3;
        if (ways < 1)
            throw new ArgumentException("--options takes 1 or more (the best way included)");

        var profile = ReadProfileOption(parsed) ?? TripProfile.Unknown;

        if (parsed.Has("report-links"))
            return this.NavPlanReport(parsed, profile, format);

        var character = parsed.Get("character");
        TripPos? live = null;
        if (character != null && (rest.Count == 1 || !profile.Known))
        {
            if (!this.TryReadLiveTraveller(parsed, out var liveProfile, out var liveAt, out var why))
            {
                this._err.WriteLine(why);
                return ExitFailed;
            }

            profile = profile.Known ? profile : liveProfile!;
            live = liveAt;
        }

        if (rest.Count != 2 && !(rest.Count == 1 && live != null))
        {
            this._err.WriteLine(PlanUsage);
            return ExitUsage;
        }

        using var planning = this.OpenTripPlanning(parsed);
        var from = rest.Count == 1 ? new TripEnd(live, null, "where " + character + " stands")
            : this.TripEndOf(parsed, rest[0], false, planning.Data, planning.Set, planning.Walker, NearOption(parsed));
        var to = this.TripEndOf(parsed, rest[^1], true, planning.Data, planning.Set, planning.Walker, NearOption(parsed));

        var plans = new TripPlans(planning.Walker, planning.Walker.Resolve, planning.Set, to.Goal!, p => TripRulesOf(parsed, p), ways);
        var answer = plans.Plan(from.At, new Dictionary<string, string>(), profile);
        return this.WriteTripAnswer(planning, profile, from, to, answer, format);
    }

    /// <summary>--profile's file, or null without the option.</summary>
    private static TripProfile? ReadProfileOption(Arguments parsed)
    {
        if (parsed.Get("profile") is not { } path)
            return null;
        try
        {
            return TripProfile.Parse(File.ReadAllText(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException)
        {
            throw new ArgumentException($"--profile {path}: {e.Message}");
        }
    }

    /// <summary>What both <c>nav plan</c> and <c>go trip</c> plan with.</summary>
    private sealed record TripPlanning(NavData Data, NavDataLocation Location, NavTripWalker Walker, TravelLinkSet Set, bool Dats)
        : IDisposable
    {
        public void Dispose() => this.Data.Dispose();
    }

    private TripPlanning OpenTripPlanning(Arguments parsed)
    {
        var data = this.NavOpen(parsed, out var location);
        var indoor = this.RegisterIndoor(parsed);
        return new TripPlanning(data, location, new NavTripWalker(data, data.CreatePlanner(), indoor), TravelLinks.Build(data.Atlas),
            indoor != null);
    }

    private static JsonObject TripGoalJson(NavTripWalker walker, TripGoal goal) => goal switch
    {
        TripGoal.Point p => TripPosJson(walker.Resolve(p.At)),
        TripGoal.Dungeon d => new JsonObject { ["landblock"] = d.Landblock.ToString("X4") },
        TripGoal.Through t => new JsonObject { ["portal"] = t.Name },
        _ => new JsonObject(),
    };

    /// <summary>The answer as <c>redox-trip/1</c> or text, with the warnings.  Exit 0 with a way, 1 without.</summary>
    private int WriteTripAnswer(TripPlanning planning, TripProfile profile, TripEnd from, TripEnd to, TripAnswer answer, string format)
    {
        var walker = planning.Walker;
        var warnings = new List<string>();
        if (!profile.Known)
            warnings.Add("no profile: your level isn't known (level-limited portals are left out) and no recalls or gems are used");
        if (!planning.Dats)
            warnings.Add("no AC client dats (--ac <dir>): dungeon walk lengths are guesses");
        var unknown = profile.Gems.Where(g => g.Count > 0
                && !planning.Set.Links.Any(l => l.Kind == LinkKind.Gem && PlaceSearch.Key(l.Item!) == PlaceSearch.Key(g.Name)))
            .Select(g => g.Name).ToList();
        if (unknown.Count > 0)
            warnings.Add("gems not used, the Atlas has no landing for them: " + string.Join(", ", unknown));
        warnings.AddRange(answer.Warnings);

        if (format == "text")
        {
            this.WriteTripText(walker, from, to, answer, warnings);
            return answer.Best != null ? ExitOk : ExitFailed;
        }

        var json = new JsonObject
        {
            ["schema"] = "redox-trip/1",
            ["from"] = from.At is { } f ? TripPosJson(walker.Resolve(f)) : new JsonObject { ["anywhere"] = true },
            ["to"] = TripGoalJson(walker, to.Goal!),
            ["profile"] = ProfileText(profile),
        };
        if (answer.Best is { } best)
        {
            AddRoute(json, walker, best);
        }
        else
        {
            json["reason"] = answer.Reason;
            json["steps"] = new JsonArray();
        }

        json["options"] = new JsonArray(answer.Options.Select(o =>
        {
            var option = new JsonObject();
            AddRoute(option, walker, o);
            return (JsonNode)option;
        }).ToArray());
        json["excluded"] = new JsonArray(answer.Excluded.Select(e => (JsonNode)new JsonObject
        {
            ["name"] = e.Link.Name, ["id"] = e.Link.Id, ["reason"] = e.Reason,
        }).ToArray());
        json["warnings"] = new JsonArray(warnings.Distinct().Select(w => (JsonNode)JsonValue.Create(w)!).ToArray());
        this.WriteJson(json);
        return answer.Best != null ? ExitOk : ExitFailed;
    }

    /// <summary>The character's profile and position, asked of its client over the bridge (Plan-TripPlanner §6).</summary>
    private bool TryReadLiveTraveller(Arguments parsed, out TripProfile? profile, out TripPos? at, out string error)
    {
        profile = null;
        at = null;
        var locator = new InstanceLocator(InstanceLocator.ResolveDirectory(parsed.Get("dir"), this._getEnv), this._isAlive);
        var instance = locator.Select(parsed.Get("character"), parsed.GetInt("pid"), out error);
        if (instance == null)
            return false;
        try
        {
            using var client = Connect(instance, DefaultWaitTimeoutMs);
            if (!this.TryReadPose(client, out var pose, out _))
            {
                error = $"{instance.Character}'s client didn't give its position";
                return false;
            }

            at = PoseTripPos(pose);
            profile = TripProfile.Parse(ReadTravelProfile(client, this.NavLoadAtlas(parsed)).ToJsonString());
            return true;
        }
        catch (Exception e) when (e is TravelProfileException or FormatException or IOException or System.Text.Json.JsonException
                                      or System.Net.Sockets.SocketException)
        {
            error = $"{instance.Character}'s travel profile couldn't be read: {e.Message}";
            return false;
        }
    }

    internal static TripPos PoseTripPos(Pose pose) => TripPos.Of(new CellPos(pose.Landcell, pose.X, pose.Y, pose.Z));

    private static TripRules TripRulesOf(Arguments parsed, TripProfile profile) => new()
    {
        Profile = profile,
        AllowQuest = parsed.Has("allow-quest"),
        Avoid = (parsed.Get("avoid") ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        NoGems = parsed.Has("no-gems"),
        NoRecalls = parsed.Has("no-recalls"),
        NoNpcs = parsed.Has("no-npcs"),
        NoTownNet = parsed.Has("no-townnet"),
        NoPortals = parsed.Has("no-portals"),
    };

    private TripEnd TripEndOf(Arguments parsed, string text, bool goal, NavData data, TravelLinkSet set, NavTripWalker walker,
                              WorldPoint? near)
    {
        text = text.Trim();
        TripEnd At(TripPos p, string name) => new(p, new TripGoal.Point(p), name);
        TripEnd Dungeon(ushort landblock, string name) => goal
            ? new TripEnd(null, new TripGoal.Dungeon(landblock), name)
            : throw new ArgumentException($"{name}: a start needs one spot in the dungeon (cell:<hex>,<x>,<y>,<z>)");

        if (text.Equals("anywhere", StringComparison.OrdinalIgnoreCase))
            return goal ? throw new ArgumentException("'anywhere' is a start, not a goal") : new TripEnd(null, null, "anywhere");

        if (IsPlace(text))
        {
            var place = TripPlaces.Resolve(data.Atlas, text.Substring(PlacePrefix.Length), parsed.Get("place-type"), near);
            this._err.WriteLine($"{(goal ? "to" : "from")}: {place.Describe()}");
            return place.Dungeon is { } lb ? Dungeon(lb, place.Describe()) : At(place.At!.Value, place.Describe());
        }

        if (text.StartsWith("landblock:", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryHex(text.Substring("landblock:".Length), out var hex) || hex > 0xFFFF)
                throw new ArgumentException($"bad point '{text}': landblock: takes 4 hex digits");
            var lb = (ushort)hex;
            if (walker.Area(new TripPos(((uint)lb << 16) | 0x100, null)) == lb && data.Atlas.IsDungeonLandblock(lb))
                return Dungeon(lb, $"dungeon {lb:X4}");
            var middle = new WorldPoint((lb >> 8) * WorldPoint.LandblockMeters + 96, (lb & 0xFF) * WorldPoint.LandblockMeters + 96);
            this._err.WriteLine($"landblock {lb:X4} is not a dungeon: going to its middle");
            return At(TripPos.Of(middle), $"the middle of landblock {lb:X4}");
        }

        if (text.StartsWith("portal:", StringComparison.OrdinalIgnoreCase))
        {
            if (!goal)
                throw new ArgumentException("portal: is a goal, not a start");
            return new TripEnd(null, PortalGoal(set, text.Substring("portal:".Length).Trim()), text);
        }

        ResolvedPoint point;
        try
        {
            var hasForm = text.IndexOf(':') > 0;
            point = PointSpec.Parse(hasForm ? text : "nav:" + text);
        }
        catch (PointSpecException e)
        {
            throw new ArgumentException(e.Message);
        }

        if (point.Cell is { } cell)
            return At(TripPos.Of(cell), text);

        // Nav coordinates don't say which cell: with a height, or where there is no open ground (a dungeon), find the floor.
        if (IndoorPlanners.Current is RedoxExtensions.Nav.Indoor.IndoorPathfinder dats
            && (point.At.HasZ || data.GetTileKind(point.At.Landblock) != TileKind.Walkable)
            && dats.LocateAll(point.At, null) is { Count: > 0 } hits)
            return At(TripPos.Of(hits[0].At), text);
        return At(TripPos.Of(point.At), text);
    }

    private static TripGoal PortalGoal(TravelLinkSet set, string name)
    {
        var portals = set.Links.Where(l => l.Kind == LinkKind.Portal).ToList();
        var key = PlaceSearch.Key(name);
        var matches = portals.Where(l => l.Id.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0)
            matches = portals.Where(l => PlaceSearch.Key(l.Name) == key).ToList();
        if (matches.Count == 0 && key.Length > 0)
            matches = portals.Where(l => PlaceSearch.Key(l.Name).Contains(key, StringComparison.Ordinal)).ToList();
        if (matches.Count == 0)
        {
            var left = set.LeftOut.FirstOrDefault(o => PlaceSearch.Key(o.Name) == key);
            throw new PlaceSearchException(left != null ? $"portal '{name}' can't be planned: {left.Reason}" : $"portal '{name}' not found in the Atlas",
                Array.Empty<PlaceMatch>());
        }

        // Several portals to one place are interchangeable; to different places, which one is meant isn't ours to pick.
        var places = matches.GroupBy(l => Cells.IsIndoor(l.Land.Cell) ? l.Land.Cell >> 16 : 0x10000u | (l.Land.Cell >> 16)).ToList();
        if (places.Count > 1)
            throw new PlaceSearchException(
                $"portal '{name}' matches portals leading to {places.Count} different places; use one's id: "
                + string.Join("; ", places.Take(8).Select(g => $"portal:{g.First().Id} \"{g.First().Name}\" to landblock {g.First().Land.Cell >> 16:X4}"))
                + (places.Count > 8 ? "; ..." : ""), Array.Empty<PlaceMatch>());
        return new TripGoal.Through(matches.Select(l => l.Id).ToHashSet(), matches[0].Name);
    }

    private static string ProfileText(TripProfile profile) => profile.Known
        ? $"{profile.Traveller}; {profile.Spells.Count} recall spell(s), {profile.Gems.Count(g => g.Count > 0)} gem(s)"
        : "none";

    private static JsonObject TripPosJson(TripPos p)
    {
        var lb = Cells.Landblock(p.Cell);
        var nav = (p.At ?? new WorldPoint((lb >> 8) * WorldPoint.LandblockMeters + 96, (lb & 0xFF) * WorldPoint.LandblockMeters + 96)).ToNav();
        var json = new JsonObject { ["cell"] = p.Cell.ToString("X8") };
        if (p.CellPos is { } c)
        {
            json["x"] = J(c.X, 2);
            json["y"] = J(c.Y, 2);
            if (!double.IsNaN(c.Z))
                json["z"] = J(c.Z, 2);
        }

        json["ew"] = J(nav.Ew, 5);
        json["ns"] = J(nav.Ns, 5);
        json["indoor"] = Cells.IsIndoor(p.Cell);
        return json;
    }

    private static void AddRoute(JsonObject json, NavTripWalker walker, TripRoute route)
    {
        json["seconds"] = J(route.Seconds, 1);
        json["walkMeters"] = J(route.WalkMeters, 1);
        json["estimated"] = route.Estimated;
        json["steps"] = new JsonArray(route.Steps.Select(s =>
        {
            var step = new JsonObject { ["kind"] = s.Link?.Kind.ToString().ToLowerInvariant() ?? "walk" };
            if (s.Link is { } link)
            {
                step["id"] = link.Id;
                step["name"] = link.Name;
                if (link.Item != null)
                    step["item"] = link.Item;
                if (link.SpellId != null)
                    step["spell"] = link.SpellId;
                if (link.From is { } at)
                {
                    step["at"] = TripPosJson(walker.Resolve(at));
                    step["guid"] = link.Guid;
                    // How well the spot is known: a position, a map point (about 1 m), or only its cell (stood in).
                    step["atSrc"] = at.At == null ? "cell" : at.At.Value.HasZ ? "exact" : "map";
                    step["walkMeters"] = J(s.WalkMeters, 1);
                }

                step["land"] = TripPosJson(walker.Resolve(link.Land));
                step["seconds"] = J(s.Seconds, 1);
                step["layer"] = link.Layer;
            }
            else
            {
                step["to"] = TripPosJson(walker.Resolve(s.To));
                step["walkMeters"] = J(s.WalkMeters, 1);
                step["seconds"] = J(s.Seconds, 1);
            }

            step["notes"] = new JsonArray(s.Notes.Select(n => (JsonNode)JsonValue.Create(n)!).ToArray());
            return (JsonNode)step;
        }).ToArray());
    }

    private static string Where(ITripWalker walker, Func<TripPos, TripPos> resolve, TripPos p)
    {
        p = resolve(p);
        if (walker.Area(p) is var dungeon and > 0)
            return $"dungeon {dungeon:X4} cell {p.Cell:X8}";
        var nav = p.At?.ToNav();
        return nav is { } n
            ? string.Create(CultureInfo.InvariantCulture,
                $"{Math.Abs(n.Ns):0.00}{(n.Ns >= 0 ? "N" : "S")} {Math.Abs(n.Ew):0.00}{(n.Ew >= 0 ? "E" : "W")}")
            : $"cell {p.Cell:X8}";
    }

    internal static string StepLine(ITripWalker walker, Func<TripPos, TripPos> resolve, TripStep s)
    {
        var notes = s.Notes.Count > 0 ? "  [" + string.Join("; ", s.Notes) + "]" : "";
        if (s.Link is not { } link)
            return FormattableString.Invariant($"walk    {s.WalkMeters:0} m to {Where(walker, resolve, s.To)}  ({s.Seconds:0.0} s){notes}");
        var at = link.From is { } from
            ? FormattableString.Invariant($" at {Where(walker, resolve, from)}, {s.WalkMeters:0} m walk")
            : "";
        return FormattableString.Invariant(
            $"{link.Kind.ToString().ToLowerInvariant(),-7} \"{link.Name}\"{at} -> {Where(walker, resolve, link.Land)}  ({s.Seconds:0.0} s, {link.Layer}){notes}");
    }

    private void WriteTripText(NavTripWalker walker, TripEnd from, TripEnd to, TripAnswer answer, List<string> warnings)
    {
        var start = from.At is { } f ? Where(walker, walker.Resolve, f) : "anywhere";
        var end = to.Goal is TripGoal.Point p ? Where(walker, walker.Resolve, p.At) : to.Text;
        this._out.WriteLine($"trip {start} -> {end}");
        if (answer.Best is { } best)
        {
            foreach (var s in best.Steps)
                this._out.WriteLine("  " + StepLine(walker, walker.Resolve, s));
            this._out.WriteLine(FormattableString.Invariant(
                $"total {best.Seconds:0} s, {best.WalkMeters:0} m on foot{(best.Estimated ? " (estimated)" : "")}"));
        }
        else
        {
            this._out.WriteLine("no way: " + answer.Reason);
        }

        foreach (var o in answer.Options)
        {
            var via = o.Steps.Where(s => s.Link != null).Select(s => $"\"{s.Link!.Name}\"").ToList();
            this._out.WriteLine(FormattableString.Invariant(
                $"or    {o.Seconds:0} s, {o.WalkMeters:0} m on foot: {(via.Count > 0 ? string.Join(", ", via) : "walking all the way")}{(o.Estimated ? " (estimated)" : "")}"));
        }

        foreach (var e in answer.Excluded)
            this._out.WriteLine($"not used: \"{e.Link.Name}\" ({e.Link.Id}): {e.Reason}");
        foreach (var w in warnings.Distinct())
            this._out.WriteLine("warning: " + w);
    }

    private int NavPlanReport(Arguments parsed, TripProfile profile, string format)
    {
        var atlas = this.NavLoadAtlas(parsed);
        var set = TravelLinks.Build(atlas);
        var rules = TripRulesOf(parsed, profile);
        var links = new JsonObject();
        foreach (var kind in set.Links.GroupBy(l => l.Kind).OrderBy(g => g.Key))
            links[kind.Key.ToString().ToLowerInvariant()] = ByLayer(kind.Select(l => l.Layer));
        var refused = set.Links.Select(l => rules.Refusal(l, set.TownNetLandblocks)).Where(r => r != null).GroupBy(r => r!)
            .OrderByDescending(g => g.Count()).ToList();
        var reasons = set.LeftOut.GroupBy(o => o.Reason).OrderByDescending(g => g.Count()).ToList();

        if (format == "text")
        {
            foreach (var (kind, counts) in links)
                this._out.WriteLine($"links {kind}: {string.Join(", ", counts!.AsObject().Select(c => $"{c.Key} {c.Value}"))}");
            this._out.WriteLine($"merged {set.Merged} records that were the same portal; {set.KnownWalks.Count} known Town Network walks");
            foreach (var g in refused)
                this._out.WriteLine($"not usable now: {g.Count()} x {g.Key}");
            foreach (var g in reasons)
                this._out.WriteLine($"left out: {g.Count()} x {g.Key}");
            foreach (var o in set.LeftOut)
                this._out.WriteLine($"  {o.Kind.ToString().ToLowerInvariant()} \"{o.Name}\" {o.Cell} ({o.Layer}): {o.Reason}{(o.Hint != null ? "; " + o.Hint : "")}");
            return ExitOk;
        }

        this.WriteJson(new JsonObject
        {
            ["schema"] = "redox-trip-links/1",
            ["profile"] = ProfileText(profile),
            ["links"] = links,
            ["merged"] = set.Merged,
            ["knownWalks"] = set.KnownWalks.Count,
            ["notUsable"] = new JsonObject(refused.Select(g => KeyValuePair.Create(g.Key, (JsonNode?)g.Count()))),
            ["leftOutCounts"] = new JsonObject(reasons.Select(g => KeyValuePair.Create(g.Key, (JsonNode?)g.Count()))),
            ["leftOut"] = new JsonArray(set.LeftOut.Select(o => (JsonNode)new JsonObject
            {
                ["name"] = o.Name, ["kind"] = o.Kind.ToString().ToLowerInvariant(), ["layer"] = o.Layer, ["cell"] = o.Cell,
                ["reason"] = o.Reason, ["hint"] = o.Hint,
            }).ToArray()),
        });
        return ExitOk;
    }
}
