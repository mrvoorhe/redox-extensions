#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using RedoxExtensions.Nav;

namespace RedoxExtensions.AgentCli.NavEmit;

internal sealed class TripEmitter
{
    private const double MaxIgnoredGapM = 3.0;

    private readonly IMeshProbe _probe;
    private readonly Func<string, WorldPoint?>? _place;

    public TripEmitter(IMeshProbe probe, Func<string, WorldPoint?>? place = null)
    {
        _probe = probe;
        _place = place;
    }

    public EmitResult Emit(NavEmitRequest request)
    {
        var result = new EmitResult();
        var o = request.Options;
        var shaperOptions = o.Shaper;
        var nav = new EmitNav { RouteType = request.Type };
        result.Navs.Add(nav);

        WorldPoint Resolve(string text, string what)
        {
            try
            {
                return PointSpec.Parse(text, _place).At;
            }
            catch (PointSpecException e)
            {
                throw new RequestException($"{what}: {e.Message}");
            }
        }

        var circles = request.Avoid
            .Select(a =>
            {
                var p = Resolve(a.At, "avoid");
                return new AvoidCircle(p.X, p.Y, a.RadiusM, AvoidKind.Other, a.Why, true);
            }).ToList();
        WorldPoint? targetPortal = o.TargetPortalAt.Length > 0 ? Resolve(o.TargetPortalAt, "target portal") : null;

        var mode = o.Mode switch
        {
            "direct" => PathMode.Direct,
            "graph" => PathMode.Graph,
            _ => PathMode.Auto,
        };

        PathOptions MakeOptions(PortalPolicy policy, double radius) => new()
        {
            Mode = mode,
            Portals = policy,
            TargetPortal = targetPortal,
            PortalRadius = radius > 0 ? radius : new PathOptions().PortalRadius,
            Avoid = circles,
            WallClearance = o.ClearanceM,
            SnapRadius = o.SnapRadiusM,
            Guard = DetourGuard.None,
        };

        var current = Resolve(request.Start, "start");
        foreach (var leg in request.Legs)
        {
            var info = new LegInfo { I = leg.Index, Kind = "walk" };
            nav.Legs.Add(info);
            var stops = leg.Via.Select(v => Resolve(v, $"leg {leg.Index} via")).Append(Resolve(leg.To, $"leg {leg.Index} to")).ToList();
            var lenTotal = 0.0;
            var straightTotal = 0.0;
            foreach (var stop in stops)
            {
                var plan = PortalDetour.Plan(_probe, current, stop, MakeOptions, o.PortalRadiiM, o.MaxDetourRatio, o.AvoidPortals);
                var r = plan.Result;
                info.Mode = r.Mode;
                info.PortalsAvoided += r.PortalsAvoided;
                info.PortalRadiusM = plan.RadiusM;
                lenTotal += r.Length2D;
                straightTotal += r.StraightDistance;

                if (!r.HasPath || r.Status != PathStatus.Ok)
                {
                    info.Status = r.Status.ToString();
                    var code = r.Status switch
                    {
                        PathStatus.Partial => "path_partial",
                        PathStatus.NoPath => "no_path",
                        PathStatus.Indoor => "stub_tile",
                        _ => "no_mesh",
                    };
                    var hint = r.Status == PathStatus.Indoor ? "; use a proven or manual leg" : "";
                    var at = current.ToNav();
                    result.Findings.Add(new Finding("error", code, 0, nav.Nodes.Count, at.Ew, at.Ns, $"leg {leg.Index}: {r.Status} {r.Note}{hint}".TrimEnd()));
                    if (!r.HasPath)
                    {
                        current = stop;
                        continue;
                    }
                }

                if (plan.DetourWarning)
                {
                    var at = current.ToNav();
                    result.Findings.Add(new Finding("warn", "portal_detour", 0, nav.Nodes.Count, at.Ew, at.Ns,
                        $"leg {leg.Index}: {(plan.RadiusM is { } rr ? $"radius {rr:F1} m used, " : "no avoid radius qualified, ")}{r.Length2D:F0} m against {plan.OffLengthM:F0} m with portals ignored"));
                }

                AppendLeg(nav, r, plan.RadiusM, shaperOptions, targetPortal, result);
                current = stop;
            }

            info.LenM = lenTotal;
            info.StraightM = straightTotal;
        }

        if (request.Type == "circular" && nav.Nodes.Count > 2 && Geo.Flat(nav.Nodes[0].At, nav.Nodes[^1].At) < 2.0)
            nav.Nodes.RemoveAt(nav.Nodes.Count - 1);

        FinalizeNodes(nav, shaperOptions, result);
        var validator = new NavValidator(_probe, new ValidatorOptions
        {
            RouteType = request.Type,
            Builder = request.Builder,
            TargetPortals = targetPortal is { } t ? new[] { t } : Array.Empty<WorldPoint>(),
            Shaper = shaperOptions,
        });
        result.Findings.AddRange(validator.Validate(nav.Nodes));
        result.Findings.Sort(CompareFindings);
        return result;
    }

    public static int CompareFindings(Finding a, Finding b)
    {
        var c = a.Nav.CompareTo(b.Nav);
        if (c != 0)
            return c;
        c = a.Node.CompareTo(b.Node);
        return c != 0 ? c : string.CompareOrdinal(a.Code, b.Code);
    }

    private void AppendLeg(EmitNav nav, PathResult r, double? radius, ShaperOptions options, WorldPoint? targetPortal, EmitResult result)
    {
        var keepOut = new List<AvoidCircle>();
        if (radius is { } rad && r.Corners.Count > 0)
        {
            var center = r.Corners[r.Corners.Count / 2].At;
            var reach = r.Corners.Max(c => c.At.FlatDistanceTo(center)) + rad + 5;
            foreach (var portal in _probe.PortalsNear(center, reach))
            {
                if (targetPortal is { } t && t.FlatDistanceTo(portal.At) < 3.5)
                    continue;
                keepOut.Add(new AvoidCircle(portal.At.X, portal.At.Y, rad, AvoidKind.Portal, portal.Name, true));
            }
        }

        var shaper = new VtNavShaper(_probe, options, keepOut);
        var runs = new List<(List<WorldPoint> Points, string Src)>();
        foreach (var c in r.Corners)
        {
            if (runs.Count == 0)
            {
                runs.Add((new List<WorldPoint> { c.At }, "mesh"));
                continue;
            }

            if (c.LegIn is LegKind.Gap or LegKind.ManualLink)
            {
                var src = c.LegIn == LegKind.Gap ? "gap" : "link";
                runs.Add((new List<WorldPoint> { c.At }, src));
                continue;
            }

            runs[^1].Points.Add(c.At);
        }

        foreach (var (points, src) in runs)
        {
            var shaped = points.Count < 2
                ? points.Select(p => new ShapedPoint(p, _probe.Clearance(p, 5), Array.Empty<string>())).ToList()
                : shaper.Shape(points, false);
            for (var k = 0; k < shaped.Count; k++)
            {
                var sp = shaped[k];
                if (nav.Nodes.Count > 0 && nav.Nodes[^1].IsPoint && k == 0 && src == "mesh" && Geo.Flat(nav.Nodes[^1].At, sp.At) < options.DuplicateM)
                    continue;
                var node = new EmitNode { T = "point", At = sp.At, Cell = sp.At.ToOutdoorCell().Landcell, Clear = sp.Clear, Src = k == 0 ? src : "mesh" };
                node.Flags.AddRange(sp.Flags);
                nav.Nodes.Add(node);
            }
        }
    }

    private void FinalizeNodes(EmitNav nav, ShaperOptions options, EmitResult result)
    {
        for (var i = 0; i < nav.Nodes.Count; i++)
        {
            var n = nav.Nodes[i];
            if (!n.IsPoint)
                continue;
            if (!double.IsNaN(n.Clear) && n.Clear < options.TightClearM && !n.Flags.Contains("tight"))
                n.Flags.Add("tight");
            var at = n.At.ToNav();
            foreach (var flag in n.Flags)
            {
                if (flag is "corner_risk" or "z_guess")
                    result.Findings.Add(new Finding("warn", flag, 0, i, at.Ew, at.Ns, flag == "corner_risk" ? "arrival chord stays blocked after moving the corner" : "no mesh floor near the interpolated height"));
            }

            if (n.Src == "gap" && i > 0 && (Geo.Flat(nav.Nodes[i - 1].At, n.At) <= MaxIgnoredGapM || _probe.Raycast(nav.Nodes[i - 1].At, n.At).Fraction >= 0.999))
            {
                n.Src = "mesh";
                n.Flags.Add("gap_walkable");
            }
            else if (n.Src == "gap")
                result.Findings.Add(new Finding("error", "gap_straight", 0, i, at.Ew, at.Ns, "straight line over a mesh gap: add a proven or manual leg, or an overlay link"));
        }
    }
}
