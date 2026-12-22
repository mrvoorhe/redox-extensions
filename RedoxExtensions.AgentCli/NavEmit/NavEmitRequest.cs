#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using RedoxExtensions.Nav;

namespace RedoxExtensions.AgentCli.NavEmit;

internal sealed class RequestException : Exception
{
    public RequestException(string message) : base(message) { }
}

internal sealed record LegSpec(int Index, string Kind)
{
    public string To { get; init; } = "";
    public IReadOnlyList<string> Via { get; init; } = Array.Empty<string>();
    public string From { get; init; } = "";
    public string At { get; init; } = "";
    public IReadOnlyList<string> Points { get; init; } = Array.Empty<string>();
    public string Name { get; init; } = "";
    public string Object { get; init; } = "";
    public string ObjectSrc { get; init; } = "request";
    public double StandoffM { get; init; } = 3.0;
    public bool Walk { get; init; } = true;
    public string Land { get; init; } = "";
    public string Arrive { get; init; } = "";
    public int PrePauseMs { get; init; }
    public int PauseMs { get; init; }
    public int Spell { get; init; }
    public string Item { get; init; } = "";
    public string Text { get; init; } = "";
    public int Ms { get; init; }
    /// <summary>Indoor legs: doorways with a door (<c>DoorwayRef.KeyOf</c> to the door's name).</summary>
    public IReadOnlyDictionary<ulong, string> Doors { get; init; } = new Dictionary<ulong, string>();
}

internal sealed record AvoidSpec(string At, double RadiusM, string Why);

internal sealed record EmitOptions
{
    public double ClearanceM { get; init; } = 1.0;
    public double OpenSpacingM { get; init; } = 30;
    public double NearSpacingM { get; init; } = 6;
    public double TightSpacingM { get; init; } = 1.5;
    public double ArriveM { get; init; } = 1.8;
    public IReadOnlyList<double> PortalRadiiM { get; init; } = new[] { 5.0, 3.5, 2.5 };
    public double MaxDetourRatio { get; init; } = 1.3;
    public double SnapRadiusM { get; init; } = 12;
    public bool AvoidPortals { get; init; } = true;
    public bool AvoidBuildingFloors { get; init; }
    public string Mode { get; init; } = "auto";
    public string TargetPortalAt { get; init; } = "";

    public ShaperOptions Shaper => new()
    {
        OpenSpacingM = OpenSpacingM, NearSpacingM = NearSpacingM, TightSpacingM = TightSpacingM, ArriveM = ArriveM,
    };
}

internal sealed class NavEmitRequest
{
    private static readonly HashSet<string> KnownKinds = new() { "walk", "proven", "manual", "indoor", "door", "portal", "recall", "gem", "chat", "pause", "plan" };

    public string Name { get; init; } = "";
    public string Type { get; init; } = "once";
    public string Start { get; init; } = "";
    public IReadOnlyList<LegSpec> Legs { get; init; } = Array.Empty<LegSpec>();
    public IReadOnlyList<AvoidSpec> Avoid { get; init; } = Array.Empty<AvoidSpec>();
    public EmitOptions Options { get; init; } = new();
    public string Builder { get; init; } = "";
    public bool SplitAtTeleports { get; init; } = true;

    public static NavEmitRequest Parse(JsonNode node)
    {
        if (node is not JsonObject o)
            throw new RequestException("request must be a JSON object");
        var type = (string?)o["type"] ?? "once";
        if (type is not ("once" or "circular" or "linear"))
            throw new RequestException($"type '{type}' must be once, circular or linear");
        var start = (string?)o["start"] ?? "";
        var split = (string?)o["split"] ?? "teleports";
        if (split is not ("teleports" or "none"))
            throw new RequestException($"split '{split}' must be teleports or none");

        var legs = new List<LegSpec>();
        var legNodes = o["legs"] as JsonArray ?? throw new RequestException("request has no legs");
        for (var i = 0; i < legNodes.Count; i++)
        {
            var leg = legNodes[i] as JsonObject ?? throw new RequestException($"leg {i}: not an object");
            var kind = (string?)leg["kind"] ?? "walk";
            if (!KnownKinds.Contains(kind))
                throw new RequestException($"leg {i}: unknown kind '{kind}'");
            legs.Add(ParseLeg(i, kind, leg));
        }

        if (legs.Count == 0)
            throw new RequestException("request has no legs");
        if (start.Length == 0 && legs[0].Kind is "walk" or "indoor" && legs[0].From.Length == 0)
            throw new RequestException("request has no start point");

        var avoid = new List<AvoidSpec>();
        foreach (var a in o["avoid"] as JsonArray ?? new JsonArray())
        {
            var ao = a as JsonObject ?? throw new RequestException("avoid entry is not an object");
            avoid.Add(new AvoidSpec((string?)ao["at"] ?? throw new RequestException("avoid entry needs 'at'"),
                (double?)ao["r_m"] ?? 1.0, (string?)ao["why"] ?? ""));
        }

        return new NavEmitRequest
        {
            Name = (string?)o["name"] ?? "",
            Type = type,
            Start = start,
            Legs = legs,
            Avoid = avoid,
            Options = ParseOptions(o["options"] as JsonObject),
            Builder = (string?)o["builder"] ?? "",
            SplitAtTeleports = split == "teleports",
        };
    }

    private static LegSpec ParseLeg(int i, string kind, JsonObject leg)
    {
        string Str(string key) => (string?)leg[key] ?? "";
        string Need(string key) => (string?)leg[key] is { Length: > 0 } v ? v : throw new RequestException($"leg {i}: {kind} leg needs '{key}'");
        List<string> List(string key) => (leg[key] as JsonArray)?.Select(v => (string)v!).ToList() ?? new List<string>();
        int Int(string key, int fallback) => (int?)leg[key] ?? fallback;

        var land = Str("land");
        if (land.Length > 0 && !land.StartsWith("landblock:", StringComparison.OrdinalIgnoreCase) && !land.StartsWith("cell:", StringComparison.OrdinalIgnoreCase))
            throw new RequestException($"leg {i}: land '{land}' must be landblock:<hex> or cell:<hex>");

        var leg0 = new LegSpec(i, kind) { Land = land, Arrive = Str("arrive"), Via = List("via"), From = Str("from") };
        switch (kind)
        {
            case "walk":
                return leg0 with { To = Need("to") };
            case "indoor":
                return leg0 with { To = Need("to"), StandoffM = (double?)leg["standoff_m"] ?? 0, Doors = ParseDoors(i, leg) };
            case "proven":
            case "manual":
            {
                var points = List("points");
                if (points.Count == 0)
                    throw new RequestException(kind == "proven" && leg["from_file"] != null
                        ? $"leg {i}: proven legs read from_file in navgen.py gen; rectl nav emit takes the expanded 'points'"
                        : $"leg {i}: {kind} leg needs 'points'");
                return leg0 with { Points = points };
            }
            case "door":
                return leg0 with { At = Str("at") };
            case "portal":
                return leg0 with
                {
                    Name = Need("name"),
                    Object = Need("object"),
                    ObjectSrc = Str("object_src") is { Length: > 0 } src ? src : "request",
                    StandoffM = (double?)leg["standoff_m"] ?? 3.0,
                    Walk = (bool?)leg["walk"] ?? true,
                    PauseMs = Int("pause_ms", 5000),
                };
            case "recall":
                return leg0 with
                {
                    Spell = (int?)leg["spell"] is > 0 and var spell ? spell : throw new RequestException($"leg {i}: recall leg needs a positive 'spell' id"),
                    PrePauseMs = Int("pre_pause_ms", 1000),
                    PauseMs = Int("pause_ms", 8000),
                };
            case "gem":
                return leg0 with { Item = Need("item"), PrePauseMs = Int("pre_pause_ms", 1000), PauseMs = Int("pause_ms", 8000) };
            case "chat":
                return leg0 with { Text = Need("text"), PauseMs = Int("pause_ms", 0) };
            case "pause":
                return leg0 with { Ms = (int?)leg["ms"] is > 0 and var ms ? ms : throw new RequestException($"leg {i}: pause leg needs a positive 'ms'") };
            case "plan":
                throw new RequestException($"leg {i}: rectl nav emit takes no 'plan' legs; 'navgen.py plan --expand <request>' replaces them with the planned legs");
            default:
                throw new RequestException($"leg {i}: kind '{kind}' is not supported");
        }
    }

    /// <summary><c>"doors": [{"doorway": ["01F80101", "01F80102"], "name": "Door"}]</c>, the form of doors.jsonl.</summary>
    private static Dictionary<ulong, string> ParseDoors(int i, JsonObject leg)
    {
        var doors = new Dictionary<ulong, string>();
        foreach (var d in leg["doors"] as JsonArray ?? new JsonArray())
        {
            if (d is not JsonObject o || o["doorway"] is not JsonArray { Count: 2 } pair
                || !uint.TryParse((string?)pair[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var a)
                || !uint.TryParse((string?)pair[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
                throw new RequestException($"leg {i}: a door is {{\"doorway\": [\"<cell>\", \"<cell>\"], \"name\": \"Door\"}}");
            doors[DoorwayRef.KeyOf(a, b)] = (string?)o["name"] ?? "Door";
        }

        return doors;
    }

    private static EmitOptions ParseOptions(JsonObject? o)
    {
        var d = new EmitOptions();
        if (o == null)
            return d;
        return d with
        {
            ClearanceM = (double?)o["clearance_m"] ?? d.ClearanceM,
            OpenSpacingM = (double?)o["open_spacing_m"] ?? d.OpenSpacingM,
            NearSpacingM = (double?)o["near_spacing_m"] ?? d.NearSpacingM,
            TightSpacingM = (double?)o["tight_spacing_m"] ?? d.TightSpacingM,
            ArriveM = (double?)o["arrive_m"] ?? d.ArriveM,
            PortalRadiiM = (o["portal_radius_m"] as JsonArray)?.Select(v => (double)v!).ToList() ?? d.PortalRadiiM,
            MaxDetourRatio = (double?)o["max_detour_ratio"] ?? d.MaxDetourRatio,
            SnapRadiusM = (double?)o["snap_radius_m"] ?? d.SnapRadiusM,
            AvoidPortals = (bool?)o["avoid_portals"] ?? d.AvoidPortals,
            AvoidBuildingFloors = (bool?)o["avoid_building_floors"] ?? d.AvoidBuildingFloors,
            Mode = (string?)o["mode"] ?? d.Mode,
            TargetPortalAt = (string?)o["target_portal_at"] ?? d.TargetPortalAt,
        };
    }
}
