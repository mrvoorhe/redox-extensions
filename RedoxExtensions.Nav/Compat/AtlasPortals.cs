using System.Globalization;
using RynthCore.Plugin.RynthNav;
using RynthNav.Routing;

namespace RedoxExtensions.Nav.Compat;

internal static class AtlasPortals
{
    // Same rules as RynthNavPlugin.EnsurePortalsLoaded (copied from the research harness, Program.cs LoadPortals).
    public static List<PortalLink> LoadPortals(string path)
    {
        var inv = CultureInfo.InvariantCulture;
        var list = new List<PortalLink>();
        if (!File.Exists(path))
            return list;
        foreach (var line in File.ReadAllLines(path))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            var f = line.Split('\t');
            if (f.Length < 4)
                continue;
            if (!double.TryParse(f[0], NumberStyles.Float, inv, out var sns)) continue;
            if (!double.TryParse(f[1], NumberStyles.Float, inv, out var sew)) continue;
            if (!double.TryParse(f[2], NumberStyles.Float, inv, out var dns)) continue;
            if (!double.TryParse(f[3], NumberStyles.Float, inv, out var dew)) continue;
            var name = f.Length > 4 ? f[4] : "";
            if (Entrance.IsDestroyed(name))
                continue;
            list.Add(new PortalLink(sns, sew, dns, dew, name));
        }

        return list;
    }

    // The Atlas "Portal" locations on the map as avoid circles (copied from the research harness, Program.cs Pather).
    public static List<PortalAvoid.Spot> AtlasPortalSpots(Atlas atlas, double radius)
    {
        var spots = new List<PortalAvoid.Spot>();
        foreach (var l in atlas.Locations)
            if (l.OnMap && l.Type.Equals("Portal", StringComparison.Ordinal))
                spots.Add(new PortalAvoid.Spot(NavCoords.WorldX(l.Ew), NavCoords.WorldY(l.Ns), radius, l.Name));
        return spots;
    }

    // Landmass test on two landblocks (research harness Program.cs: NavGraph.SameLand over NavGraph.LandblockAt).
    public static bool? SameLand(NavGraph graph, double ax, double ay, double bx, double by) =>
        graph.SameLand(NavGraph.LandblockAt(ax, ay), NavGraph.LandblockAt(bx, by));
}
