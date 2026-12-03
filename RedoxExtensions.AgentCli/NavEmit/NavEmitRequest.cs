#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace RedoxExtensions.AgentCli.NavEmit;

internal sealed class RequestException : Exception
{
    public RequestException(string message) : base(message) { }
}

internal sealed record LegSpec(int Index, string Kind, string To, IReadOnlyList<string> Via);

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

    public static NavEmitRequest Parse(JsonNode node)
    {
        if (node is not JsonObject o)
            throw new RequestException("request must be a JSON object");
        var type = (string?)o["type"] ?? "once";
        if (type is not ("once" or "circular" or "linear"))
            throw new RequestException($"type '{type}' must be once, circular or linear");
        if ((string?)o["start"] is not { Length: > 0 } start)
            throw new RequestException("request has no start point");

        var legs = new List<LegSpec>();
        var legNodes = o["legs"] as JsonArray ?? throw new RequestException("request has no legs");
        for (var i = 0; i < legNodes.Count; i++)
        {
            var leg = legNodes[i] as JsonObject ?? throw new RequestException($"leg {i}: not an object");
            var kind = (string?)leg["kind"] ?? "walk";
            if (!KnownKinds.Contains(kind))
                throw new RequestException($"leg {i}: unknown kind '{kind}'");
            if (kind != "walk")
                throw new RequestException($"leg {i}: kind '{kind}' is not supported yet (single walk legs only)");
            var to = (string?)leg["to"] ?? throw new RequestException($"leg {i}: walk leg needs 'to'");
            var via = (leg["via"] as JsonArray)?.Select(v => (string)v!).ToList() ?? new List<string>();
            legs.Add(new LegSpec(i, kind, to, via));
        }

        if (legs.Count == 0)
            throw new RequestException("request has no legs");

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
        };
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
            Mode = (string?)o["mode"] ?? d.Mode,
            TargetPortalAt = (string?)o["target_portal_at"] ?? d.TargetPortalAt,
        };
    }
}
