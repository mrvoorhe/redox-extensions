using RedoxExtensions.Nav.Backend;
using RedoxExtensions.Nav.Compat;
using RynthCore.Plugin.RynthNav;
using RynthNav.Routing;

namespace RedoxExtensions.Nav;

public enum TileKind { Missing, NotFetched, Stub, Walkable }

public enum LocationKind { Outdoor, BuildingInterior, Dungeon, NoData }

public sealed class NavDataOpenOptions
{
    public bool LoadGraph { get; init; } = true;
    public bool LoadAtlas { get; init; } = true;
    public bool LoadOverlays { get; init; } = true;

    /// <summary>False leaves out the World Observer's own files and the learned layer (see <see cref="NavOverlay.Load"/>).</summary>
    public bool IncludeObserved { get; init; } = true;
}

public sealed class NavData : IDisposable
{
    private readonly Dictionary<ushort, TileKind> _kinds = new();
    private readonly List<string> _warnings = new();

    internal NavGraph? Graph { get; private set; }

    internal string Dir { get; }

    private BuildingOutlines? _buildings;
    private bool _buildingsLoaded;

    /// <summary>The building outlines (worldmap.vec), read on first use; null when the file isn't in the NavData.</summary>
    internal BuildingOutlines? Buildings
    {
        get
        {
            lock (_warnings)
            {
                if (!_buildingsLoaded)
                {
                    _buildings = BuildingOutlines.Load(Path.Combine(Dir, BuildingOutlines.FileName));
                    _buildingsLoaded = true;
                }
                return _buildings;
            }
        }
    }

    /// <summary>Tests: use these outlines (null = none) instead of the file.</summary>
    internal void SetBuildings(BuildingOutlines? outlines)
    {
        lock (_warnings) { _buildings = outlines; _buildingsLoaded = true; }
    }

    private NavData(NavDataLocation location)
    {
        Location = location;
        Dir = location.Dir!;
        Overlay = NavOverlay.Empty;
        Atlas = NavAtlas.Empty;
    }

    public NavDataLocation Location { get; }

    public string SetId { get; private set; } = "";

    public bool HasGraph => Graph != null;

    public IReadOnlyList<string> Warnings => _warnings;

    public NavOverlay Overlay { get; private set; }

    public NavAtlas Atlas { get; private set; }

    public IReadOnlyList<MapPortal> Portals => Atlas.Portals;

    public IReadOnlyList<AvoidArea> StaticAvoids => Overlay.AvoidAreas;

    public IReadOnlyList<ManualLink> ManualLinks => Overlay.Links;

    public void SetOverlay(NavOverlay overlay)
    {
        Overlay = overlay;
        Atlas = NavAtlas.Load(Location, overlay);
    }

    public static NavData Open(NavDataLocation loc, NavDataOpenOptions? options = null)
    {
        options ??= new NavDataOpenOptions();
        if (loc.Dir == null || !Directory.Exists(loc.Dir))
            throw new NavDataException($"NavData not found ({loc.Source}: {loc.Dir ?? "no directory"})");

        var data = new NavData(loc);
        var graphPath = Path.Combine(loc.Dir, NavGraph.FileName);
        if (options.LoadGraph && File.Exists(graphPath))
        {
            try
            {
                data.Graph = NavGraph.Load(graphPath);
                data.Graph.BuildComponents();
            }
            catch (Exception e) when (e is IOException or InvalidDataException or EndOfStreamException)
            {
                data._warnings.Add($"navgraph.bin unreadable: {e.Message}");
            }
        }

        data.SetId = data.Graph?.SetIdHex ?? loc.NavDataId ?? "";
        if (options.LoadOverlays)
            data.Overlay = NavOverlay.Load(loc, includeObserved: options.IncludeObserved);
        if (options.LoadAtlas)
            data.Atlas = NavAtlas.Load(loc, data.Overlay);
        data._warnings.AddRange(data.Overlay.Warnings);
        data._warnings.AddRange(data.Atlas.Warnings);
        return data;
    }

    public TileKind GetTileKind(ushort landblock)
    {
        lock (_kinds)
        {
            if (_kinds.TryGetValue(landblock, out var cached))
                return cached;
            var kind = ReadTileKind(landblock);
            _kinds[landblock] = kind;
            return kind;
        }
    }

    private TileKind ReadTileKind(ushort landblock)
    {
        var path = TileMesh.TilePath(Dir, landblock);
        if (!File.Exists(path))
            return Location.Mode == "subset" ? TileKind.NotFetched : TileKind.Missing;
        try
        {
            return TileMesh.ReadTile(path).header.polyCount <= 1 ? TileKind.Stub : TileKind.Walkable;
        }
        catch (Exception e) when (e is IOException or EndOfStreamException or InvalidDataException)
        {
            _warnings.Add($"nav_{landblock:X4}.tile unreadable: {e.Message}");
            return TileKind.Missing;
        }
    }

    public LocationKind Classify(uint landcell, WorldPoint at)
    {
        var landblock = landcell != 0 ? Cells.Landblock(landcell) : at.Landblock;
        if (landblock == 0xFFFF && landcell == 0)
            return LocationKind.NoData;

        var kind = GetTileKind(landblock);
        if (kind is TileKind.Missing or TileKind.NotFetched)
            return LocationKind.NoData;
        if (kind == TileKind.Stub || (landcell != 0 && Cells.IsIndoor(landcell) && IndoorPlanners.Current?.IsDungeonCell(landcell) == true))
            return LocationKind.Dungeon;
        // A building interior lies inside its landblock; an indoor cell whose position falls outside it (Town Network,
        // 0x0007016E at y -74, where the map-corner tile has real polygons) is a dungeon.
        if (landcell != 0 && Cells.IsIndoor(landcell) && at.Landblock != landblock)
            return LocationKind.Dungeon;
        return landcell != 0 && Cells.IsIndoor(landcell) ? LocationKind.BuildingInterior : LocationKind.Outdoor;
    }

    public bool? SameLand(WorldPoint a, WorldPoint b) =>
        Graph == null ? null : AtlasPortals.SameLand(Graph, a.X, a.Y, b.X, b.Y);

    public IEnumerable<MapPortal> PortalsNear(WorldPoint p, double radius) =>
        Portals.Where(portal => portal.At.FlatDistanceTo(p) <= radius);

    public bool GraphMatchesTile(ushort landblock, out string detail)
    {
        detail = "";
        if (Graph == null)
        {
            detail = "no graph";
            return false;
        }

        var path = TileMesh.TilePath(Dir, landblock);
        if (!File.Exists(path))
        {
            detail = "tile missing";
            return false;
        }

        var h = TileMesh.ReadTile(path).header;
        if (!Graph.TryGetTile(landblock, out _))
        {
            detail = "no graph entry";
            return false;
        }

        if (Graph.Matches(landblock, h.polyCount, h.vertCount, h.detailTriCount))
            return true;
        detail = "tile and graph disagree";
        return false;
    }

    public IPathPlanner CreatePlanner() => new MeshPlanner(this);

    public void Dispose()
    {
    }
}
