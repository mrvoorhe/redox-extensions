#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using RedoxExtensions.Nav;

namespace RedoxExtensions.AgentCli.NavEmit;

/// <summary>A walk between two cells of a dungeon or building (<c>NavRouter.FindPath</c>).</summary>
internal delegate PathResult IndoorRoute(CellPos from, CellPos to, PathOptions options, IndoorOptions indoor);

internal sealed class TripEmitter
{
    private const double MaxIgnoredGapM = 3.0;

    private readonly IMeshProbe _probe;
    private readonly Func<string, WorldPoint?>? _place;
    private readonly IndoorRoute? _indoor;

    public TripEmitter(IMeshProbe probe, Func<string, WorldPoint?>? place = null, IndoorRoute? indoor = null)
    {
        _probe = probe;
        _place = place;
        _indoor = indoor;
    }

    public EmitResult Emit(NavEmitRequest request)
    {
        var result = new EmitResult();
        var o = request.Options;
        var shaperOptions = o.Shaper;
        var nav = NewNav(result, request.Type);

        // The cells of points given as cell:, so an indoor leg knows which cell it starts in.
        var cells = new Dictionary<WorldPoint, CellPos>();

        WorldPoint Resolve(string text, string what)
        {
            try
            {
                var parsed = PointSpec.Parse(text, _place);
                if (parsed.Cell is { } cell)
                    cells[parsed.At] = cell;
                return parsed.At;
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
        WorldPoint? requestPortal = o.TargetPortalAt.Length > 0 ? Resolve(o.TargetPortalAt, "target portal") : null;

        var mode = o.Mode switch
        {
            "direct" => PathMode.Direct,
            "graph" => PathMode.Graph,
            _ => PathMode.Auto,
        };

        Func<PortalPolicy, double, PathOptions> MakeOptions(WorldPoint? target) => (policy, radius) => new PathOptions
        {
            Mode = mode,
            Portals = policy,
            TargetPortal = target,
            PortalRadius = radius > 0 ? radius : new PathOptions().PortalRadius,
            Avoid = circles,
            WallClearance = o.ClearanceM,
            SnapRadius = o.SnapRadiusM,
            AvoidBuildingFloors = o.AvoidBuildingFloors,
            Guard = DetourGuard.None,
        };

        WorldPoint? current = request.Start.Length > 0 ? Resolve(request.Start, "start") : null;
        var tightHead = 0.0;

        WorldPoint Need(WorldPoint? at, LegSpec leg) =>
            at ?? throw new RequestException($"leg {leg.Index}: {leg.Kind} leg has no start point; set 'start', 'from', or the previous teleport's 'arrive'");

        void Walk(LegSpec leg, LegInfo info, WorldPoint from, IReadOnlyList<WorldPoint> stops, WorldPoint? target, double headM, double tailM)
        {
            var here = from;
            var lenTotal = 0.0;
            var straightTotal = 0.0;
            for (var s = 0; s < stops.Count; s++)
            {
                var stop = stops[s];
                var plan = PortalDetour.Plan(_probe, here, stop, MakeOptions(target ?? requestPortal), o.PortalRadiiM, o.MaxDetourRatio, o.AvoidPortals);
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
                    var at = here.ToNav();
                    result.Findings.Add(new Finding("error", code, result.Navs.Count - 1, nav.Nodes.Count, at.Ew, at.Ns, $"leg {leg.Index}: {r.Status} {r.Note}{hint}".TrimEnd()));
                    if (!r.HasPath)
                    {
                        here = stop;
                        continue;
                    }
                }

                if (plan.DetourWarning)
                {
                    var at = here.ToNav();
                    result.Findings.Add(new Finding("warn", "portal_detour", result.Navs.Count - 1, nav.Nodes.Count, at.Ew, at.Ns,
                        $"leg {leg.Index}: {(plan.RadiusM is { } rr ? $"radius {rr:F1} m used, " : "no avoid radius qualified, ")}{r.Length2D:F0} m against {plan.OffLengthM:F0} m with portals ignored"));
                }

                AppendLeg(nav, r, plan.RadiusM, shaperOptions, target ?? requestPortal, s == 0 ? headM : 0, s == stops.Count - 1 ? tailM : 0);
                here = stop;
            }

            info.LenM = lenTotal;
            info.StraightM = straightTotal;
        }

        void EndNav(string endsWith, string land, WorldPoint? arrive)
        {
            nav.EndsWith = endsWith;
            nav.Land = land;
            if (request.SplitAtTeleports)
                nav = NewNav(result, request.Type);
            current = arrive;
            tightHead = 0;
        }

        WorldPoint? Arrive(LegSpec leg) => leg.Arrive.Length > 0 ? Resolve(leg.Arrive, $"leg {leg.Index} arrive") : null;

        double GroundZ(WorldPoint p, double hint = double.NaN) =>
            double.IsNaN(p.Z) ? (double.IsNaN(_probe.HeightAt(p, hint)) ? 0 : _probe.HeightAt(p, hint)) : p.Z;

        foreach (var leg in request.Legs)
        {
            var info = new LegInfo { I = leg.Index, Kind = leg.Kind };
            nav.Legs.Add(info);
            switch (leg.Kind)
            {
                case "walk":
                {
                    var from = leg.From.Length > 0 ? Resolve(leg.From, $"leg {leg.Index} from") : Need(current, leg);
                    var stops = leg.Via.Select(v => Resolve(v, $"leg {leg.Index} via")).Append(Resolve(leg.To, $"leg {leg.Index} to")).ToList();
                    Walk(leg, info, from, stops, null, tightHead, 0);
                    tightHead = 0;
                    current = stops[^1];
                    break;
                }
                case "indoor":
                {
                    var from = leg.From.Length > 0 ? Resolve(leg.From, $"leg {leg.Index} from") : Need(current, leg);
                    var to = Resolve(leg.To, $"leg {leg.Index} to");
                    CellPos CellOf(WorldPoint p) => cells.TryGetValue(p, out var c) ? c : p.ToOutdoorCell();
                    var path = Indoor(leg, info, CellOf(from), CellOf(to), MakeOptions(null)(PortalPolicy.Avoid, 0));
                    AppendIndoor(nav, path, leg.StandoffM, shaperOptions);
                    current = to;
                    var end = nav.Nodes.LastOrDefault(n => n.IsPoint);
                    if (leg.StandoffM > 0 && end != null)
                        current = end.At;
                    tightHead = 0;
                    break;
                }
                case "proven":
                case "manual":
                {
                    var first = nav.Nodes.Count;
                    foreach (var text in leg.Points)
                    {
                        ResolvedPoint rp;
                        try
                        {
                            rp = PointSpec.Parse(text, _place);
                        }
                        catch (PointSpecException e)
                        {
                            throw new RequestException($"leg {leg.Index}: {e.Message}");
                        }

                        var at = rp.At with { Z = GroundZ(rp.At) };
                        var node = new EmitNode { T = "point", At = at, Src = leg.Kind };
                        if (rp.Cell is { } c && c.IsIndoor)
                        {
                            node.Cell = c.Landcell;
                            node.LocalX = c.X;
                            node.LocalY = c.Y;
                        }
                        else
                            node.Cell = at.ToOutdoorCell().Landcell;
                        node.Clear = _probe.Clearance(at, 5);
                        nav.Nodes.Add(node);
                    }

                    if (leg.Kind == "manual")
                    {
                        var at = nav.Nodes[first].At.ToNav();
                        result.Findings.Add(new Finding("warn", "manual_leg", result.Navs.Count - 1, first, at.Ew, at.Ns, $"leg {leg.Index}: {leg.Points.Count} manual points are not checked against the mesh"));
                    }

                    current = nav.Nodes[^1].At;
                    tightHead = 0;
                    break;
                }
                case "door":
                {
                    if (leg.At.Length > 0)
                    {
                        var at = Resolve(leg.At, $"leg {leg.Index} at");
                        Walk(leg, info, Need(current, leg), new[] { at }, null, tightHead, 4.0);
                        current = at;
                    }

                    nav.Nodes.Add(new EmitNode { T = "chat", Text = "/ub usel Door" });
                    nav.Nodes.Add(new EmitNode { T = "pause", Ms = 800 });
                    tightHead = 4.0;
                    break;
                }
                case "portal":
                {
                    var obj = Resolve(leg.Object, $"leg {leg.Index} object");
                    obj = obj with { Z = GroundZ(obj) };
                    var first = nav.Nodes.Count;
                    if (leg.Walk && (current is null || Geo.Flat(current.Value, obj) > leg.StandoffM + 0.5))
                    {
                        var stops = leg.Via.Select(v => Resolve(v, $"leg {leg.Index} via")).Append(obj).ToList();
                        Walk(leg, info, Need(current, leg), stops, obj, tightHead, 0);
                        StopShort(nav, first, leg.StandoffM, shaperOptions);
                    }

                    nav.Nodes.Add(new EmitNode { T = "portal", Name = leg.Name, Class = 14, Obj = obj, ObjSrc = leg.ObjectSrc });
                    if (leg.PauseMs > 0)
                        nav.Nodes.Add(new EmitNode { T = "pause", Ms = leg.PauseMs });
                    EndNav("portal", leg.Land, Arrive(leg));
                    break;
                }
                case "recall":
                    if (leg.PrePauseMs > 0)
                        nav.Nodes.Add(new EmitNode { T = "pause", Ms = leg.PrePauseMs });
                    nav.Nodes.Add(new EmitNode { T = "recall", Spell = leg.Spell });
                    if (leg.PauseMs > 0)
                        nav.Nodes.Add(new EmitNode { T = "pause", Ms = leg.PauseMs });
                    EndNav("recall", leg.Land, Arrive(leg));
                    break;
                case "gem":
                    if (leg.PrePauseMs > 0)
                        nav.Nodes.Add(new EmitNode { T = "pause", Ms = leg.PrePauseMs });
                    nav.Nodes.Add(new EmitNode { T = "chat", Text = "/ub usei " + leg.Item, Tele = true });
                    if (leg.PauseMs > 0)
                        nav.Nodes.Add(new EmitNode { T = "pause", Ms = leg.PauseMs });
                    EndNav("gem", leg.Land, Arrive(leg));
                    break;
                case "chat":
                {
                    var tele = leg.Land.Length > 0 || NavValidator.IsTeleportChat(leg.Text);
                    nav.Nodes.Add(new EmitNode { T = "chat", Text = leg.Text, Tele = tele });
                    if (tele && leg.PauseMs > 0)
                        nav.Nodes.Add(new EmitNode { T = "pause", Ms = leg.PauseMs });
                    if (tele)
                        EndNav(leg.Text.TrimStart().StartsWith("/ub usei", StringComparison.OrdinalIgnoreCase) ? "gem" : "portal", leg.Land, Arrive(leg));
                    break;
                }
                case "pause":
                    nav.Nodes.Add(new EmitNode { T = "pause", Ms = leg.Ms });
                    break;
            }
        }

        if (result.Navs.Count > 1 && nav.Nodes.Count == 0)
            result.Navs.Remove(nav);

        if (result.Navs.Count > 1)
        {
            for (var k = 0; k < result.Navs.Count; k++)
            {
                result.Navs[k].Suffix = (k + 1).ToString();
                result.Navs[k].RouteType = "once";
            }
        }
        else if (request.Type == "circular" && nav.Nodes.Count > 2 && nav.Nodes[0].IsPoint && nav.Nodes[^1].IsPoint && Geo.Flat(nav.Nodes[0].At, nav.Nodes[^1].At) < 2.0)
            nav.Nodes.RemoveAt(nav.Nodes.Count - 1);

        var validator = new NavValidator(_probe, new ValidatorOptions
        {
            RouteType = request.Type,
            Builder = request.Builder,
            TargetPortals = requestPortal is { } t ? new[] { t } : Array.Empty<WorldPoint>(),
            Shaper = shaperOptions,
        });
        for (var k = 0; k < result.Navs.Count; k++)
        {
            FinalizeNodes(result.Navs[k], k, shaperOptions, result);
            result.Findings.AddRange(validator.Validate(result.Navs[k].Nodes, k));
        }

        result.Findings.Sort(CompareFindings);
        return result;
    }

    private static EmitNav NewNav(EmitResult result, string routeType)
    {
        var nav = new EmitNav { RouteType = routeType };
        result.Navs.Add(nav);
        return nav;
    }

    private void StopShort(EmitNav nav, int startIdx, double standoff, ShaperOptions options)
    {
        var idx = Enumerable.Range(startIdx, nav.Nodes.Count - startIdx).Where(i => nav.Nodes[i].IsPoint).ToList();
        if (idx.Count < 2 || standoff <= 0)
            return;
        WorldPoint At(int k) => nav.Nodes[idx[k]].At;

        var remaining = standoff;
        var keep = 0;
        var stop = At(0);
        for (var k = idx.Count - 1; k > 0; k--)
        {
            var seg = Geo.Flat(At(k - 1), At(k));
            if (seg >= remaining && seg > 1e-6)
            {
                stop = Geo.Lerp(At(k), At(k - 1), remaining / seg);
                keep = k;
                break;
            }

            remaining -= seg;
        }

        if (keep == 0)
        {
            nav.Nodes.RemoveRange(idx[1], nav.Nodes.Count - idx[1]);
            return;
        }

        var before = At(keep - 1);
        nav.Nodes.RemoveRange(idx[keep], nav.Nodes.Count - idx[keep]);
        var gap = Geo.Flat(before, stop);
        if (gap > options.TightSpacingM)
        {
            var pre = Geo.Lerp(stop, before, options.TightSpacingM / gap);
            nav.Nodes.Add(new EmitNode { T = "point", At = pre, Cell = pre.ToOutdoorCell().Landcell, Clear = _probe.Clearance(pre, 5) });
        }

        var node = new EmitNode { T = "point", At = stop, Cell = stop.ToOutdoorCell().Landcell, Clear = _probe.Clearance(stop, 5) };
        node.Flags.Add("standoff");
        nav.Nodes.Add(node);
    }

    public static int CompareFindings(Finding a, Finding b)
    {
        var c = a.Nav.CompareTo(b.Nav);
        if (c != 0)
            return c;
        c = a.Node.CompareTo(b.Node);
        return c != 0 ? c : string.CompareOrdinal(a.Code, b.Code);
    }

    private void AppendLeg(EmitNav nav, PathResult r, double? radius, ShaperOptions options, WorldPoint? targetPortal, double headM, double tailM)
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

        for (var ri = 0; ri < runs.Count; ri++)
        {
            var (points, src) = runs[ri];
            var shaped = points.Count < 2
                ? points.Select(p => new ShapedPoint(p, _probe.Clearance(p, 5), Array.Empty<string>())).ToList()
                : shaper.Shape(points, false, null, ri == 0 ? headM : 0, ri == runs.Count - 1 ? tailM : 0);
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

    private PathResult Indoor(LegSpec leg, LegInfo info, CellPos from, CellPos to, PathOptions options)
    {
        var where = $"leg {leg.Index}: indoor walk from {from.Landcell:X8} to {to.Landcell:X8}";
        if (_indoor == null)
            throw new RequestException($"{where}: no indoor planner here");
        var path = _indoor(from, to, options, new IndoorOptions { DensifyForVt = true, RememberedDoors = leg.Doors });
        // Never a straight line: unlike a walk leg's partial path, a failed indoor plan can't be accepted.
        if (path.Status != PathStatus.Ok || path.Corners.Count == 0)
            throw new RequestException($"{where} failed: {path.Status} {path.Note}".TrimEnd());
        info.Mode = path.Mode;
        info.LenM = path.Length2D;
        info.StraightM = path.StraightDistance;
        return path;
    }

    /// <summary>The indoor planner's corners as they are (already spaced for VT), a remembered door as a door step, and
    /// the outdoor stretches of a walk through a building doorway shaped as mesh walks.</summary>
    private void AppendIndoor(EmitNav nav, PathResult path, double standoff, ShaperOptions options)
    {
        var corners = TrimEnd(path.Corners, standoff);
        for (var i = 0; i < corners.Count;)
        {
            var indoors = Cells.IsIndoor(corners[i].Landcell);
            var j = i + 1;
            while (j < corners.Count && Cells.IsIndoor(corners[j].Landcell) == indoors)
                j++;
            if (!indoors)
            {
                AppendLeg(nav, new PathResult { Status = PathStatus.Ok, Corners = corners.Skip(i).Take(j - i).ToList() }, null, options, null, 0, 0);
                i = j;
                continue;
            }

            for (; i < j; i++)
            {
                var c = corners[i];
                var last = nav.Nodes.LastOrDefault();
                if (last is not { IsPoint: true } || Geo.Flat(last.At, c.At) >= options.DuplicateM)
                {
                    var node = new EmitNode
                    {
                        T = "point", At = c.At, Cell = c.Landcell, Src = "indoor",
                        LocalX = c.At.X - (c.Landcell >> 24) * WorldPoint.LandblockMeters,
                        LocalY = c.At.Y - ((c.Landcell >> 16) & 0xFF) * WorldPoint.LandblockMeters,
                    };
                    nav.Nodes.Add(node);
                }

                if (c.Kind == CornerKind.Door)
                {
                    nav.Nodes.Add(new EmitNode { T = "chat", Text = "/ub usel Door" });
                    nav.Nodes.Add(new EmitNode { T = "pause", Ms = 800 });
                }
            }
        }
    }

    /// <summary>The walk cut <paramref name="meters"/> short of its end (before a portal: VT uses it from there).</summary>
    private static IReadOnlyList<PathCorner> TrimEnd(IReadOnlyList<PathCorner> corners, double meters)
    {
        if (meters <= 0)
            return corners;
        var kept = corners.ToList();
        while (kept.Count > 1)
        {
            var a = kept[^2];
            var b = kept[^1];
            var length = Geo.Flat(a.At, b.At);
            if (length > meters)
            {
                var t = (length - meters) / length;
                kept[^1] = b with { At = Geo.Lerp(a.At, b.At, t), Landcell = t < 0.5 ? a.Landcell : b.Landcell, Kind = CornerKind.Turn };
                return kept;
            }

            meters -= length;
            // A door passed this close to the end still has to be opened.
            if (b.Kind == CornerKind.Door)
                return kept;
            kept.RemoveAt(kept.Count - 1);
        }

        return kept;
    }

    private void FinalizeNodes(EmitNav nav, int navIndex, ShaperOptions options, EmitResult result)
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
                    result.Findings.Add(new Finding("warn", flag, navIndex, i, at.Ew, at.Ns, flag == "corner_risk" ? "arrival chord stays blocked after moving the corner" : "no mesh floor near the interpolated height"));
            }

            if (n.Src == "gap" && i > 0 && (Geo.Flat(nav.Nodes[i - 1].At, n.At) <= MaxIgnoredGapM || _probe.Raycast(nav.Nodes[i - 1].At, n.At).Fraction >= 0.999))
            {
                n.Src = "mesh";
                n.Flags.Add("gap_walkable");
            }
            else if (n.Src == "gap")
                result.Findings.Add(new Finding("error", "gap_straight", navIndex, i, at.Ew, at.Ns, "straight line over a mesh gap: add a proven or manual leg, or an overlay link"));
        }
    }
}
