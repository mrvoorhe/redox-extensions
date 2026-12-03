#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using RedoxExtensions.Nav;

namespace RedoxExtensions.AgentCli.NavEmit;

internal sealed record ValidatorOptions
{
    public string RouteType { get; init; } = "once";
    public string Builder { get; init; } = "";
    public IReadOnlyList<WorldPoint> TargetPortals { get; init; } = Array.Empty<WorldPoint>();
    public ShaperOptions Shaper { get; init; } = new();
    public double SnapReach { get; init; } = 2.0;
    public double MaxSegmentChecked { get; init; } = 150;
    public double SelfApproachM { get; init; } = 5;
    public double SelfApproachAlongM { get; init; } = 25;
    public bool IsFarmBuilder => Builder.StartsWith("aF", StringComparison.Ordinal);
}

internal sealed class NavValidator
{
    private static readonly Regex TeleportChat = new(@"^/ub\s+use(?:i|p|lp)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ReCommand = new(@"^/re(\s|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private const double RayEndToleranceM = 0.3;
    private static bool FromFile(string src) => src is "proven" or "manual" or "indoor";
    private const double EndPortalExemptM = 5.0;

    private readonly IMeshProbe _probe;
    private readonly ValidatorOptions _o;

    public NavValidator(IMeshProbe probe, ValidatorOptions options)
    {
        _probe = probe;
        _o = options;
    }

    public static bool IsTeleportChat(string text) => TeleportChat.IsMatch(text.Trim());

    public List<Finding> Validate(IReadOnlyList<EmitNode> nodes, int navIndex = 0)
    {
        var findings = new List<Finding>();
        void Add(string sev, string code, int node, WorldPoint? at, string detail)
        {
            var nav = at?.ToNav();
            findings.Add(new Finding(sev, code, navIndex, node, nav?.Ew ?? 0, nav?.Ns ?? 0, detail));
        }

        var portals = new List<WorldPoint>(_o.TargetPortals);
        foreach (var n in nodes)
            if (n.T == "portal" && n.Obj is { } obj)
                portals.Add(obj);

        CheckPoints(nodes, Add);
        CheckSegments(nodes, portals, Add);
        CheckSelfApproach(nodes, Add);
        CheckNodes(nodes, Add);
        return findings;
    }

    private void CheckPoints(IReadOnlyList<EmitNode> nodes, Action<string, string, int, WorldPoint?, string> add)
    {
        string? runCode = null;
        for (var i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            if (!n.IsPoint)
                continue;
            var kind = n.Cell != 0 && Cells.IsIndoor(n.Cell) ? TileKind.Stub : _probe.TileKindAt(n.At);
            if (kind is TileKind.Stub or TileKind.Missing or TileKind.NotFetched)
            {
                var code = kind == TileKind.Stub ? "stub_tile" : "no_mesh";
                var sev = FromFile(n.Src) ? "warn" : "error";
                if (runCode != code)
                    add(sev, code, i, n.At, $"{kind} tile {(n.Cell != 0 && Cells.IsIndoor(n.Cell) ? Cells.Landblock(n.Cell) : n.At.Landblock):X4} (first of a run)");
                runCode = code;
                continue;
            }

            runCode = null;

            if (n.Src is "gap" or "link")
                continue;
            if (!_probe.Snap(n.At, _o.SnapReach, out var ground))
            {
                add(n.Src == "manual" ? "warn" : "error", "off_mesh_point", i, n.At, $"no mesh within {_o.SnapReach:F1} m");
                continue;
            }

            var d = ground.FlatDistanceTo(n.At);
            if (d > 1.0)
                add(n.Src == "manual" ? "warn" : "error", "off_mesh_point", i, n.At, $"{d:F2} m from the mesh");
            else if (d >= 0.05)
                add("warn", "off_mesh_point", i, n.At, $"{d:F2} m from the mesh");
        }
    }

    private void CheckSegments(IReadOnlyList<EmitNode> nodes, List<WorldPoint> portals,
                               Action<string, string, int, WorldPoint?, string> add)
    {
        var s = _o.Shaper;
        var pointNodes = nodes.Where(x => x.IsPoint).ToList();
        var ends = pointNodes.Count > 0 ? new[] { pointNodes[0].At, pointNodes[^1].At } : Array.Empty<WorldPoint>();
        int? prev = null;
        for (var i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            if (n.IsTeleport)
            {
                prev = null;
                continue;
            }

            if (!n.IsPoint)
                continue;
            if (prev is not { } pi)
            {
                prev = i;
                continue;
            }

            var a = nodes[pi].At;
            var b = n.At;
            var len = Geo.Flat(a, b);
            if (len > 60)
                add("warn", "spacing", i, b, $"{len:F0} m between waypoints {pi} and {i}");

            var aKind = _probe.TileKindAt(a);
            var bKind = _probe.TileKindAt(b);
            var checkable = !FromFile(nodes[pi].Src) && !FromFile(n.Src) && (n.Cell == 0 || !Cells.IsIndoor(n.Cell)) && aKind == TileKind.Walkable && bKind == TileKind.Walkable;
            if (checkable && n.Src is not ("gap" or "link") && len <= _o.MaxSegmentChecked && len > s.ArriveM)
            {
                var minClear = Math.Min(_probe.Clearance(a, s.MinSegClearM + 1), _probe.Clearance(b, s.MinSegClearM + 1));
                var samples = (int)Math.Floor(len);
                for (var k = 1; k < samples; k++)
                    minClear = Math.Min(minClear, _probe.Clearance(Geo.Lerp(a, b, k / len), s.MinSegClearM + 1));

                var ray = _probe.Raycast(a, b);
                if (ray.Fraction < 0.999 && (1 - ray.Fraction) * len > RayEndToleranceM)
                {
                    var plan = _probe.FindPath(a, b, new PathOptions { Portals = PortalPolicy.Off, Guard = DetourGuard.None });
                    if (plan.Status != PathStatus.Ok || plan.Length2D > 1.5 * Math.Max(len, 0.1))
                        add("error", "seg_blocked", i, b, $"segment {pi}->{i}: {len:F1} m straight, walkable route {(plan.Status == PathStatus.Ok ? plan.Length2D.ToString("F1") + " m" : plan.Status.ToString())}");
                }
                else if (minClear < s.MinSegClearM)
                {
                    add("warn", "seg_tight", i, b, $"segment {pi}->{i}: clearance {minClear:F2} m");
                }

                if (len > s.TightSpacingM * 1.5 && minClear < s.TightClearM)
                    add("warn", "spacing", i, b, $"{len:F1} m gap where clearance is {minClear:F2} m");
            }

            if (checkable && n.Src is not ("gap" or "link"))
                CheckPortals(a, b, i, pi, portals, ends, add);

            if (checkable && n.Src is not ("gap" or "link") && i + 1 < nodes.Count)
                CheckChord(nodes, pi, i, add);

            prev = i;
        }
    }

    private void CheckChord(IReadOnlyList<EmitNode> nodes, int pi, int i, Action<string, string, int, WorldPoint?, string> add)
    {
        var j = i + 1;
        while (j < nodes.Count && !nodes[j].IsPoint)
        {
            if (nodes[j].IsTeleport)
                return;
            j++;
        }

        if (j >= nodes.Count)
            return;
        var prev = nodes[pi].At;
        var at = nodes[i].At;
        var next = nodes[j].At;
        if (Geo.TurnDegrees(prev, at, next) <= 20 || _probe.TileKindAt(next) != TileKind.Walkable)
            return;
        var d = Geo.Flat(prev, at);
        var start = d <= _o.Shaper.ArriveM ? prev : Geo.Lerp(at, prev, _o.Shaper.ArriveM / d);
        var blocked = _probe.Raycast(start, next).Fraction < 0.999;
        if (!blocked)
        {
            var len = Geo.Flat(start, next);
            for (var k = 1; k < (int)len && !blocked; k++)
                blocked = _probe.Clearance(Geo.Lerp(start, next, k / len), _o.Shaper.MinSegClearM + 0.5) < _o.Shaper.MinSegClearM;
        }

        if (blocked)
            add("warn", "chord_blocked", i, at, $"arrival chord into node {j} is blocked");
    }

    private void CheckPortals(WorldPoint a, WorldPoint b, int i, int pi, List<WorldPoint> targets, IReadOnlyList<WorldPoint> ends,
                              Action<string, string, int, WorldPoint?, string> add)
    {
        var mid = Geo.Lerp(a, b, 0.5);
        var reach = Geo.Flat(a, b) / 2 + 5;
        foreach (var portal in _probe.PortalsNear(mid, reach))
        {
            if (targets.Any(t => t.FlatDistanceTo(portal.At) < 3.5) || ends.Any(t => t.FlatDistanceTo(portal.At) < EndPortalExemptM))
                continue;
            var d = Geo.SegDistance(portal.At.X, portal.At.Y, a, b);
            if (d < 2.5)
                add("error", "portal_near", i, b, $"segment {pi}->{i} passes {d:F1} m from '{portal.Name}'");
            else if (d < 4)
                add("warn", "portal_near", i, b, $"segment {pi}->{i} passes {d:F1} m from '{portal.Name}'");
        }
    }

    private void CheckSelfApproach(IReadOnlyList<EmitNode> nodes, Action<string, string, int, WorldPoint?, string> add)
    {
        if (_o.RouteType == "circular")
            return;
        var pts = nodes.Select((n, i) => (n, i)).Where(t => t.n.IsPoint).ToList();
        var along = new double[pts.Count];
        for (var k = 1; k < pts.Count; k++)
            along[k] = along[k - 1] + Geo.Flat(pts[k - 1].n.At, pts[k].n.At);
        for (var k = 0; k < pts.Count; k++)
        {
            for (var m = k + 1; m < pts.Count; m++)
            {
                if (along[m] - along[k] < _o.SelfApproachAlongM)
                    continue;
                if (Geo.Flat(pts[k].n.At, pts[m].n.At) < _o.SelfApproachM)
                {
                    add("warn", "self_approach", pts[m].i, pts[m].n.At, $"waypoint {pts[m].i} is within {_o.SelfApproachM:F0} m of waypoint {pts[k].i}; VT starts at the nearest waypoint");
                    break;
                }
            }
        }
    }

    private void CheckNodes(IReadOnlyList<EmitNode> nodes, Action<string, string, int, WorldPoint?, string> add)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            if (n.T == "chat" && ReCommand.IsMatch(n.Text.Trim()))
                add(_o.IsFarmBuilder ? "error" : "warn", "re_command", i, null, $"chat '{n.Text}'");
            if (n.T is "portal" or "use" or "talk" && string.Equals(n.Name.Trim(), "Door", StringComparison.OrdinalIgnoreCase))
                add("error", "door_use_node", i, n.Obj, "doors go through '/ub usel Door', not a use node");
            if (n.IsTeleport)
            {
                if (i + 1 >= nodes.Count || nodes[i + 1].T != "pause" || nodes[i + 1].Ms < 5000)
                    add("warn", "teleport_no_pause", i, n.Obj, "teleport not followed by a pause of at least 5000 ms");
            }
        }
    }
}
