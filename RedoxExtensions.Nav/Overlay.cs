using RedoxExtensions.Nav.Compat;
using RynthCore.Plugin.RynthNav;
using RynthNav.Routing;

namespace RedoxExtensions.Nav;

public sealed record MapPortal(WorldPoint At, CellPos? Cell, string Name, WorldPoint? Destination,
                               int MinLevel, int MaxLevel, string Layer, string? OpId);

public sealed record AvoidArea(string Id, string Kind, WorldPoint Center, double Radius,
                               IReadOnlyList<(double X, double Y)>? Polygon, (double Min, double Max)? ZRange,
                               bool Hard, IReadOnlyList<string> Names, string Layer);

public sealed record ManualLink(string Id, IReadOnlyList<WorldPoint> Points, bool TwoWay, string Layer);

public sealed record OverlayArea(string Id, WorldPoint Center, double Radius, IReadOnlyList<string> Portals, string Layer);

public sealed class NavOverlay
{
    public static NavOverlay Empty { get; } = new();

    public IReadOnlyList<AvoidArea> AvoidAreas { get; } = Array.Empty<AvoidArea>();
    public IReadOnlyList<ManualLink> Links { get; } = Array.Empty<ManualLink>();
    public IReadOnlyList<OverlayArea> NoMesh { get; } = Array.Empty<OverlayArea>();
    public IReadOnlyList<OverlayArea> PortalAvoidOff { get; } = Array.Empty<OverlayArea>();
    public IReadOnlyList<string> Warnings { get; } = Array.Empty<string>();

    public static NavOverlay Load(NavDataLocation loc) => Empty;
}

public sealed class NavAtlas
{
    internal Atlas? Raw { get; }

    public IReadOnlyList<MapPortal> Portals { get; }

    private NavAtlas(Atlas? raw, IReadOnlyList<MapPortal> portals)
    {
        Raw = raw;
        Portals = portals;
    }

    public static NavAtlas Empty { get; } = new(null, Array.Empty<MapPortal>());

    public static NavAtlas Load(NavDataLocation loc, NavOverlay overlay)
    {
        var path = loc.Dir == null ? null : Path.Combine(loc.Dir, "locations.json");
        if (path == null || !File.Exists(path))
            return Empty;

        var atlas = Atlas.Load(path);
        var portals = new List<MapPortal>();
        foreach (var l in atlas.Locations)
        {
            if (!l.OnMap || !l.Type.Equals("Portal", StringComparison.Ordinal))
                continue;
            WorldPoint? destination = l.HasDest && l.DestOnMap ? WorldPoint.FromNav(l.DestEw, l.DestNs) : null;
            portals.Add(new MapPortal(WorldPoint.FromNav(l.Ew, l.Ns), null, l.Name, destination, l.MinLevel, l.MaxLevel, "base", null));
        }

        return new NavAtlas(atlas, portals);
    }
}
