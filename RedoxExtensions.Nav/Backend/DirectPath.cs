using DotRecast.Core.Numerics;
using DotRecast.Detour;
using RynthNav.Routing;
using NavPathApi = RynthCore.Plugin.Shared.RynthNavPathApiV1;

namespace RedoxExtensions.Nav.Backend;

/// <summary>
/// <see cref="NavPathQuery.FindPathEx"/> with any keep-out filter for the corridor (the vendored one takes only an
/// <see cref="AvoidFilter"/>, which knows circles): used when hard avoid polygons are in play.  Same steps otherwise:
/// the plain filter as the fallback, the corners bent round <paramref name="circles"/>, pushed from walls.
/// </summary>
internal static class DirectPath
{
    private static readonly RcVec3f OnMeshExtents = new(0.5f, 24, 0.5f);

    public static int FindPathEx(DtNavMeshQuery q, double sx, double sy, double sz, double gx, double gy, double gz,
                                 int flags, int maxCorners, KeepOutFilter filter, PortalAvoid? circles, double wallClearance,
                                 PathExResult r)
    {
        r.Reset();
        var plain = new DtQueryDefaultFilter();
        var sRef = NavPathQuery.SnapStart(q, new RcVec3f((float)sx, (float)sz, (float)sy), plain, out var sPt);
        if (sRef == 0)
            return r.Fail(NavPathApi.ResultNoMesh, "no navmesh at the start");
        q.FindNearestPoly(new RcVec3f((float)gx, (float)gz, (float)gy), NavPathQuery.WideExtents, plain, out var gRef, out var gPt, out _);
        if (gRef == 0)
            return r.Fail(NavPathApi.ResultNoMesh, "no navmesh at the goal");

        RcVec3f crumbStart = sPt, crumbGoal = gPt;
        bool stepped = false, steppedGoal = false;
        HashSet<long>? sCrumb = NavPathQuery.CrumbOf(q, sRef), gCrumb = NavPathQuery.CrumbOf(q, gRef);
        if (sCrumb != null && !sCrumb.Contains(gRef) && NavPathQuery.StepOffCrumb(q, sPt, sCrumb, plain, out var sOff) is var sNew && sNew != 0)
        {
            sRef = sNew;
            sPt = sOff;
            stepped = true;
            r.SteppedOff = FlatUnits(crumbStart, sOff);
        }

        if (gCrumb != null && !gCrumb.Contains(sRef) && NavPathQuery.StepOffCrumb(q, gPt, gCrumb, plain, out var gOff) is var gNew && gNew != 0)
        {
            gRef = gNew;
            gPt = gOff;
            steppedGoal = true;
            r.GoalSteppedOff = FlatUnits(crumbGoal, gOff);
        }

        filter.AllowA = sRef;
        filter.AllowB = gRef;
        var bendCircles = (flags & NavPathApi.PathAvoidPortals) != 0 && circles is { Count: > 0 };
        r.Portals = bendCircles ? circles!.Count : 0;

        Span<long> polys = new long[NavPathQuery.MaxPolys];
        var pc = NavPathQuery.Corridor(q, sRef, gRef, sPt, gPt, filter, plain, true, polys, out var fellBack, out var st, out _);
        r.Polys = pc;
        r.FellBack = fellBack;
        if (!fellBack && pc > 0 && polys[pc - 1] == gRef && circles is { Count: > 0 }
            && TakePlainIfClear(q, sRef, gRef, sPt, gPt, plain, filter, circles, polys, ref pc, ref st))
        {
            r.Polys = pc;
            r.PlainClear = true;
        }
        if (st.Failed() || pc == 0)
            return r.Fail(NavPathApi.ResultNoPath, "no way on the navmesh");
        var partial = st.IsPartial() || polys[pc - 1] != gRef;

        Span<DtStraightPath> sp = new DtStraightPath[NavPathQuery.MaxStraightCorners];
        var sst = q.FindStraightPath(sPt, gPt, polys[..pc], pc, sp, out var spc, NavPathQuery.MaxStraightCorners, 0);
        if (sst.Failed() || spc < 1)
            return r.Fail(NavPathApi.ResultNoPath, "no straight path");
        r.Truncated = sst.Has(DtStatus.DT_BUFFER_TOO_SMALL);
        var end = sp[spc - 1].pos;
        double slackE = end.X - gPt.X, slackN = end.Z - gPt.Z;
        if (Math.Sqrt(slackE * slackE + slackN * slackN) > NavPathQuery.GoalSlackUnits)
            partial = true;
        if (partial && (flags & NavPathApi.PathAllowPartial) == 0)
            return r.Fail(NavPathApi.ResultNoPath, r.Truncated ? "more corners than it plans" : "the goal can't be reached");

        var wps = new List<(double X, double Y)>(spc + 4);
        var ox = new double[Math.Max(spc, 2)];
        var oy = new double[ox.Length];
        var oz = new double[ox.Length];
        for (var i = 0; i < spc; i++)
        {
            wps.Add((sp[i].pos.X, sp[i].pos.Z));
            ox[i] = sp[i].pos.X;
            oy[i] = sp[i].pos.Z;
            oz[i] = sp[i].pos.Y;
        }

        if (spc == 1)
        {
            wps.Add(wps[0]);
            ox[1] = ox[0];
            oy[1] = oy[0];
            oz[1] = oz[0];
        }

        float ZAt(double x, double y)
        {
            var best = 0;
            var bd = double.MaxValue;
            for (var i = 0; i < ox.Length; i++)
            {
                var d = (ox[i] - x) * (ox[i] - x) + (oy[i] - y) * (oy[i] - y);
                if (d < bd)
                {
                    bd = d;
                    best = i;
                }
            }

            return (float)oz[best];
        }

        if (bendCircles)
        {
            var before = wps.Count;
            wps = NavPathQuery.BendRoundPortals(q, circles!, wps, plain, ZAt);
            r.Bent = wps.Count - before;
        }

        if ((flags & NavPathApi.PathWallClearance) != 0)
            r.Pushed = NavPathQuery.PushFromWalls(q, wps, wallClearance, plain, ZAt);
        if (stepped)
            wps.Insert(0, (crumbStart.X, crumbStart.Z));
        var goalLeg = steppedGoal && !partial;
        if (goalLeg)
            wps.Add((crumbGoal.X, crumbGoal.Z));

        var limit = Math.Max(2, maxCorners);
        if (wps.Count > limit)
        {
            if ((flags & NavPathApi.PathAllowPartial) == 0)
                return r.Fail(NavPathApi.ResultNoPath, $"{wps.Count} corners, room for {limit}");
            wps.RemoveRange(limit, wps.Count - limit);
            partial = true;
            r.Truncated = true;
            goalLeg = false;
        }

        for (var i = 0; i < wps.Count; i++)
        {
            var (x, y) = wps[i];
            var z = double.NaN;
            for (var k = 0; k < ox.Length && double.IsNaN(z); k++)
                if (ox[k] == x && oy[k] == y)
                    z = oz[k];
            if (double.IsNaN(z) && stepped && i == 0)
                z = crumbStart.Y;
            if (double.IsNaN(z) && goalLeg && i == wps.Count - 1)
                z = crumbGoal.Y;
            if (double.IsNaN(z))
            {
                var guess = ZAt(x, y);
                q.FindNearestPoly(new RcVec3f((float)x, guess, (float)y), OnMeshExtents, plain, out var hr, out var np, out _);
                z = hr != 0 ? np.Y : guess;
            }

            r.Corners.Add((x, y, z));
            if (i > 0)
            {
                var a = r.Corners[i - 1];
                r.Length += Math.Sqrt((x - a.X) * (x - a.X) + (y - a.Y) * (y - a.Y) + (z - a.Z) * (z - a.Z));
            }
        }

        var last = r.Corners[^1];
        r.EndDistance = Math.Sqrt((gx - last.X) * (gx - last.X) + (gy - last.Y) * (gy - last.Y) + (gz - last.Z) * (gz - last.Z));
        r.Partial = partial;
        r.Code = partial ? NavPathApi.ResultPartial : NavPathApi.ResultOk;
        return r.Code;
    }

    /// <summary>
    /// <see cref="NavPathQuery.Corridor"/>'s plain-corridor check for a <see cref="KeepOutFilter"/>: the corridor that
    /// ignores the portal circles replaces <paramref name="polys"/> when it reaches the goal, is shorter, its straight
    /// path keeps <see cref="NavPathQuery.PlainClearMargin"/> past every circle, and every polygon on it passes the
    /// filter's other keep-outs (avoid areas, building floors).
    /// </summary>
    private static bool TakePlainIfClear(DtNavMeshQuery q, long sRef, long gRef, RcVec3f sPt, RcVec3f gPt, IDtQueryFilter plain,
                                         KeepOutFilter filter, PortalAvoid circles, Span<long> polys, ref int pc, ref DtStatus status)
    {
        Span<long> alt = new long[polys.Length];
        var st = q.FindPath(sRef, gRef, sPt, gPt, plain, alt, out var apc, alt.Length);
        if (st.Failed() || apc == 0 || alt[apc - 1] != gRef)
            return false;
        var nav = q.GetAttachedNavMesh();
        var withoutCircles = filter.WithoutCircles();
        for (var i = 0; i < apc; i++)
        {
            if (nav.GetTileAndPolyByRef(alt[i], out var tile, out var poly).Failed() || !withoutCircles.PassFilter(alt[i], tile, poly))
                return false;
        }

        if (!NavPathQuery.StraightLength(q, sPt, gPt, alt[..apc], circles, out var plainLen, out var clear) || !clear
            || !NavPathQuery.StraightLength(q, sPt, gPt, polys[..pc], null, out var roundLen, out _) || plainLen >= roundLen - 0.5)
            return false;
        alt[..apc].CopyTo(polys);
        pc = apc;
        status = st;
        return true;
    }

    private static double FlatUnits(RcVec3f a, RcVec3f b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));
}
