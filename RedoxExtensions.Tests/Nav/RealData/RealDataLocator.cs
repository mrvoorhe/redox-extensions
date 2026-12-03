using System;
using System.IO;

using NUnit.Framework;

using RedoxExtensions.Nav;

namespace RedoxExtensions.Tests.Nav.RealData;

internal static class RealDataLocator
{
    public static NavData OpenOrSkip()
    {
        var location = NavDataLocator.Resolve(new NavDataOptions(), Environment.GetEnvironmentVariable, out var why);
        if (location.State == NavDataState.NotInstalled || location.Dir == null)
            Assert.Ignore("No local NavData: " + why);
        if (!File.Exists(Path.Combine(location.Dir, "navgraph.bin")))
            Assert.Ignore("NavData at " + location.Dir + " has no navgraph.bin");
        return NavData.Open(location);
    }

    public static string? MiniDir()
    {
        var env = Environment.GetEnvironmentVariable("REDOX_NAVDATA_FIXTURE");
        if (!string.IsNullOrEmpty(env))
            return Directory.Exists(env) ? env : null;
        var mono = NavDataLocator.FindMonoRoot(Environment.GetEnvironmentVariable);
        var dir = mono == null ? null : Path.Combine(mono, "navdata", "fixtures", "mini");
        return dir != null && Directory.Exists(dir) ? dir : null;
    }

    public static NavData OpenMiniOrSkip(bool overlays = true)
    {
        var dir = MiniDir();
        if (dir == null)
            Assert.Ignore("No mini fixture (set REDOX_NAVDATA_FIXTURE or run from the mono repo)");
        var location = NavDataLocator.Resolve(new NavDataOptions { NavDataDir = dir }, Environment.GetEnvironmentVariable, out var why);
        if (location.Dir == null)
            Assert.Ignore("Mini fixture not usable: " + why);
        return NavData.Open(location, new NavDataOpenOptions { LoadGraph = false, LoadOverlays = overlays });
    }

    public static NavData OpenFullOrMiniOrSkip(out bool mini)
    {
        var location = NavDataLocator.Resolve(new NavDataOptions(), Environment.GetEnvironmentVariable, out _);
        mini = false;
        if (location.State != NavDataState.NotInstalled && location.Dir != null
            && File.Exists(Path.Combine(location.Dir, "navgraph.bin")))
            return NavData.Open(location);
        mini = true;
        return OpenMiniOrSkip();
    }

    public static string LegsOrSkip()
    {
        var env = Environment.GetEnvironmentVariable("REDOX_NAV_LEGS");
        if (!string.IsNullOrEmpty(env) && File.Exists(env))
            return env;

        var mono = NavDataLocator.FindMonoRoot(Environment.GetEnvironmentVariable);
        if (mono != null)
        {
            foreach (var candidate in new[]
                     {
                         Path.Combine(mono, "navdata", "fixtures", "legs.json"),
                         Path.GetFullPath(Path.Combine(mono, "..", "RynthNavData", "groundtruth", "legs.json")),
                     })
            {
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        Assert.Ignore("No legs.json (set REDOX_NAV_LEGS)");
        return null;
    }
}
