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
