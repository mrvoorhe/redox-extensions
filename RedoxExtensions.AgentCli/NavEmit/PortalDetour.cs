#nullable enable
using System;
using System.Collections.Generic;
using RedoxExtensions.Nav;

namespace RedoxExtensions.AgentCli.NavEmit;

internal sealed record LegPlan(PathResult Result, double? RadiusM, bool DetourWarning, double OffLengthM);

internal static class PortalDetour
{
    public static LegPlan Plan(IMeshProbe probe, WorldPoint from, WorldPoint to, Func<PortalPolicy, double, PathOptions> options,
                               IReadOnlyList<double> radii, double maxRatio, bool avoidPortals)
    {
        var off = probe.FindPath(from, to, options(PortalPolicy.Off, 0));
        if (!avoidPortals || off.Status != PathStatus.Ok)
            return new LegPlan(off, null, false, off.Length2D);

        PathResult? last = null;
        double lastRadius = 0;
        foreach (var r in radii)
        {
            var result = probe.FindPath(from, to, options(PortalPolicy.Avoid, Math.Max(0.5, r - 1)));
            last = result;
            lastRadius = r;
            if (result.Status != PathStatus.Ok)
                continue;
            if (result.PortalsAvoided == 0)
                return new LegPlan(result, r, false, off.Length2D);
            if (result.Length2D <= off.Length2D * maxRatio && result.Length2D <= off.Length2D + 40)
                return new LegPlan(result, r, false, off.Length2D);
        }

        if (last is { Status: PathStatus.Ok })
            return new LegPlan(last, lastRadius, true, off.Length2D);
        return new LegPlan(off, null, true, off.Length2D);
    }
}
