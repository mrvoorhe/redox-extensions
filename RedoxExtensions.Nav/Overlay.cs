using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using RedoxExtensions.Nav.Compat;
using RynthCore.Plugin.RynthNav;

namespace RedoxExtensions.Nav;

public sealed record MapPortal(WorldPoint At, CellPos? Cell, string Name, WorldPoint? Destination,
                               int MinLevel, int MaxLevel, string Layer, string? OpId,
                               string? SpawnGroup = null, IReadOnlyList<string>? Tags = null)
{
    /// <summary>The record's cell as 8 hex digits, also when it has no x/y (<see cref="Cell"/> then stays null).</summary>
    public string? CellId { get; init; }

    /// <summary>Where it takes you, as 8 hex digits, also when that is inside a dungeon (<see cref="Destination"/> then stays null).</summary>
    public string? DestCellId { get; init; }

    public bool Quest { get; init; }

    public bool Closed { get; init; }
}

/// <summary>
/// A portal record with everything it says, on the map or not (most stand in dungeons): what the trip planner builds
/// its links from.  <see cref="NavAtlas.Portals"/> keeps only those on the map with a map destination, for the walker's
/// keep-outs.
/// </summary>
/// <param name="At">Where it stands on the map (from x/y, else ns/ew); null when only the cell is known.</param>
/// <param name="To">Where it lands on the map or in its cell; null when only <see cref="DestCellId"/> is known.</param>
public sealed record PortalRecord(string Name, string? CellId, CellPos? Cell, WorldPoint? At, string? DestCellId, CellPos? DestCell,
                                  WorldPoint? To, string Layer)
{
    public int MinLevel { get; init; }

    public int MaxLevel { get; init; }

    public bool Quest { get; init; }

    public bool Closed { get; init; }

    public string? OpId { get; init; }

    public string? Confidence { get; init; }

    public long? Guid { get; init; }

    public IReadOnlyList<string>? Tags { get; init; }
}

/// <summary>A dungeon the Atlas names, with its landblock.</summary>
public sealed record MapDungeon(string Name, ushort Landblock);

public sealed record MapLocation(string Name, string Type, WorldPoint? At, CellPos? Cell, string Layer, string? OpId)
{
    /// <summary>The record's cell as 8 hex digits, also when it has no x/y (<see cref="Cell"/> then stays null).</summary>
    public string? CellId { get; init; }

    public string? Place { get; init; }

    /// <summary>True when <see cref="At"/> comes only from x/y in an indoor cell (an Observer sighting with no map
    /// coordinates): right for a building, but a dungeon's cells have their own coordinates, so it isn't on the map.</summary>
    public bool CellOnly { get; init; }

    /// <summary>The object id of a fixed object (an observed entry's <c>guid</c>): <c>/ub usel</c> takes it in place of the name.</summary>
    public long? Guid { get; init; }

    /// <summary>The add op's confidence (<c>observed</c>, <c>manual</c>, ...); null for a base record.</summary>
    public string? Confidence { get; init; }

    /// <summary>When the record was last confirmed: the op's <c>evidence.last</c>, else its <c>added</c> date.</summary>
    public string? Seen { get; init; }
}

public sealed record MapRecall(int Spell, string Name, WorldPoint? At, CellPos? Cell, string Layer, string? OpId, JsonObject Record);

public sealed record MapTeleport(string Kind, string Name, WorldPoint? To, CellPos? ToCell, bool PerCharacter, string Layer,
                                 string? OpId, JsonObject Record);

public sealed record TownNetItem(string Section, string Key, string Name, CellPos? Cell, string Layer, string? OpId, JsonObject Record);

public sealed record StaleWalk(string Of, string Key, string Name, int Dropped, string Reason, string Layer, string? OpId);

public sealed record TownNetwork(IReadOnlyList<TownNetItem> Arrivals, IReadOnlyList<TownNetItem> Entries, IReadOnlyList<TownNetItem> Exits,
                                 IReadOnlyList<TownNetItem> Walks, IReadOnlyList<TownNetItem> Npcs, IReadOnlyList<StaleWalk> StaleWalks)
{
    public static TownNetwork Empty { get; } = new(Array.Empty<TownNetItem>(), Array.Empty<TownNetItem>(), Array.Empty<TownNetItem>(),
        Array.Empty<TownNetItem>(), Array.Empty<TownNetItem>(), Array.Empty<StaleWalk>());
}

public sealed record AvoidArea(string Id, string Kind, WorldPoint Center, double Radius,
                               IReadOnlyList<(double X, double Y)>? Polygon, (double Min, double Max)? ZRange,
                               bool Hard, IReadOnlyList<string> Names, string Layer)
{
    /// <summary>The cell position, for a learned spot; one in an indoor cell is an indoor keep-out, not a mesh area.</summary>
    public CellPos? Cell { get; init; }

    /// <summary>How many sightings a learned spot was made from.</summary>
    public int Hits { get; init; }

    public bool Indoor => Cell is { IsIndoor: true };
}

public sealed record ManualLink(string Id, IReadOnlyList<WorldPoint> Points, bool TwoWay, string Layer, double CostFactor = 1.0)
{
    public double Length
    {
        get
        {
            double sum = 0;
            for (var i = 1; i < Points.Count; i++)
                sum += Points[i - 1].DistanceTo(Points[i]);
            return sum;
        }
    }
}

public sealed record OverlayArea(string Id, WorldPoint Center, double Radius, IReadOnlyList<string> Portals, string Layer);

public sealed record OverlayLayerInfo(string Name, string Dir, bool Exists, IReadOnlyList<string> Files,
                                      int Avoid, int Links, int NoMesh, int PortalAvoidOff, int AtlasOps, int Observed = 0);

internal sealed record AtlasOpFile(string Layer, string Kind, string File, IReadOnlyList<JsonObject> Ops);

public sealed class NavOverlay
{
    public static NavOverlay Empty { get; } = new(null, null, null, null, null, null, null);

    private NavOverlay(IEnumerable<AvoidArea>? avoid, IEnumerable<ManualLink>? links, IEnumerable<OverlayArea>? noMesh,
                       IEnumerable<OverlayArea>? portalOff, IEnumerable<string>? warnings,
                       IEnumerable<OverlayLayerInfo>? layers, IEnumerable<AtlasOpFile>? atlas)
    {
        AvoidAreas = (avoid ?? Array.Empty<AvoidArea>()).ToList();
        Links = (links ?? Array.Empty<ManualLink>()).ToList();
        NoMesh = (noMesh ?? Array.Empty<OverlayArea>()).ToList();
        PortalAvoidOff = (portalOff ?? Array.Empty<OverlayArea>()).ToList();
        Warnings = (warnings ?? Array.Empty<string>()).ToList();
        Layers = (layers ?? Array.Empty<OverlayLayerInfo>()).ToList();
        AtlasFiles = (atlas ?? Array.Empty<AtlasOpFile>()).ToList();
    }

    public IReadOnlyList<AvoidArea> AvoidAreas { get; }
    public IReadOnlyList<ManualLink> Links { get; }
    public IReadOnlyList<OverlayArea> NoMesh { get; }
    public IReadOnlyList<OverlayArea> PortalAvoidOff { get; }
    public IReadOnlyList<string> Warnings { get; }
    public IReadOnlyList<OverlayLayerInfo> Layers { get; }
    internal IReadOnlyList<AtlasOpFile> AtlasFiles { get; }

    public static NavOverlay Create(IEnumerable<AvoidArea>? avoid = null, IEnumerable<ManualLink>? links = null,
                                    IEnumerable<OverlayArea>? noMesh = null, IEnumerable<OverlayArea>? portalAvoidOff = null) =>
        new(avoid, links, noMesh, portalAvoidOff, null, null, null);

    /// <param name="includeObserved">False leaves out the World Observer's own output (<c>*.observed.json</c> atlas and
    /// geometry files) and the whole learned layer, so the Observer's analysis never treats its own files as evidence.</param>
    public static NavOverlay Load(NavDataLocation loc, DateTime? nowUtc = null, double learnedMaxAgeDays = LearnedLayer.DefaultMaxAgeDays,
                                  bool includeObserved = true)
    {
        var warnings = new List<string>();
        var avoid = new List<AvoidArea>();
        var links = new List<ManualLink>();
        var noMesh = new List<OverlayArea>();
        var off = new List<OverlayArea>();
        var infos = new List<OverlayLayerInfo>();
        var atlas = new List<AtlasOpFile>();
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var layer in loc.Layers)
        {
            if (!includeObserved && layer.Name == "learned")
            {
                infos.Add(new OverlayLayerInfo(layer.Name, layer.Dir, false, Array.Empty<string>(), 0, 0, 0, 0, 0));
                continue;
            }

            var exists = !string.IsNullOrEmpty(layer.Dir) && Directory.Exists(layer.Dir);
            var files = new List<string>();
            var counts = new int[6];
            if (exists)
            {
                var disables = new List<string>();
                // Hand-written files first, then the World Observer's: a hand-written id wins a duplicate.
                foreach (var file in new[] { "avoid", "avoid.observed", "links", "links.observed" })
                {
                    var name = file.Split('.')[0];
                    var observed = file.EndsWith(".observed", StringComparison.Ordinal);
                    if (observed && !includeObserved)
                        continue;
                    var path = Path.Combine(layer.Dir, "geometry", file + ".json");
                    var root = ReadSchema(path, name, warnings);
                    if (root == null)
                        continue;
                    files.Add(Path.GetRelativePath(layer.Dir, path).Replace('\\', '/'));
                    if (root["entries"] is not JsonArray entries)
                    {
                        warnings.Add($"{path}: no entries list");
                        continue;
                    }

                    if (observed)
                        counts[5] += entries.Count;

                    foreach (var node in entries)
                    {
                        if (node is not JsonObject e)
                        {
                            warnings.Add($"{path}: entry is not an object");
                            continue;
                        }

                        var id = Str(e["id"]);
                        if (string.IsNullOrEmpty(id))
                        {
                            warnings.Add($"{path}: entry without id skipped");
                            continue;
                        }

                        if (Str(e["op"]) == "disable")
                        {
                            disables.Add(id);
                            continue;
                        }

                        if (seen.TryGetValue(id, out var first))
                        {
                            warnings.Add($"{path}: duplicate id {id} (also in {first}) skipped");
                            continue;
                        }

                        try
                        {
                            var added = name == "avoid"
                                ? AddAvoid(e, id, layer.Name, avoid, off)
                                : AddLink(e, id, layer.Name, links, noMesh, off, warnings);
                            if (!added)
                                continue;
                            seen[id] = path;
                        }
                        catch (Exception ex) when (ex is FormatException or InvalidOperationException or KeyNotFoundException or ArgumentException)
                        {
                            warnings.Add($"{path}: entry {id} skipped: {ex.Message}");
                        }
                    }
                }

                foreach (var id in disables)
                {
                    var removed = avoid.RemoveAll(a => a.Id == id) + links.RemoveAll(l => l.Id == id)
                                  + noMesh.RemoveAll(a => a.Id == id) + off.RemoveAll(a => a.Id == id);
                    if (removed == 0)
                        warnings.Add($"overlay-unmatched: disable {id} ({layer.Name})");
                    seen.Remove(id);
                }

                if (layer.Name == "learned")
                {
                    var blocked = Path.Combine(layer.Dir, LearnedLog.BlockedFile);
                    if (File.Exists(blocked))
                    {
                        files.Add(LearnedLog.BlockedFile);
                        foreach (var area in LearnedLayer.LoadBlocked(blocked, layer.Name, nowUtc ?? DateTime.UtcNow, learnedMaxAgeDays, warnings))
                        {
                            if (seen.ContainsKey(area.Id))
                                continue;
                            seen[area.Id] = blocked;
                            avoid.Add(area);
                        }
                    }
                }

                var atlasDir = Path.Combine(layer.Dir, "atlas");
                if (Directory.Exists(atlasDir))
                {
                    foreach (var path in Directory.EnumerateFiles(atlasDir, "*.json").OrderBy(p => p, StringComparer.Ordinal))
                    {
                        if (path.EndsWith(".proposed.json", StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (!includeObserved && path.EndsWith(".observed.json", StringComparison.OrdinalIgnoreCase))
                            continue;
                        var root = ReadSchema(path, null, warnings);
                        if (root == null)
                            continue;
                        var kind = SchemaKind(root)!;
                        if (kind is not ("locations" or "portals" or "recalls" or "townnet" or "teleports"))
                        {
                            warnings.Add($"{path}: schema kind {kind} is not an Atlas file");
                            continue;
                        }

                        var ops = new List<JsonObject>();
                        if (root["ops"] is JsonArray arr && kind != "townnet")
                        {
                            ops.AddRange(arr.OfType<JsonObject>());
                        }
                        else if (root["ops"] is JsonObject sections && kind == "townnet")
                        {
                            foreach (var (section, list) in sections)
                            {
                                foreach (var op in (list as JsonArray)?.OfType<JsonObject>() ?? Enumerable.Empty<JsonObject>())
                                {
                                    var tagged = (JsonObject)op.DeepClone();
                                    tagged["_section"] = section;
                                    ops.Add(tagged);
                                }
                            }
                        }
                        else
                        {
                            warnings.Add($"{path}: no ops {(kind == "townnet" ? "object" : "list")}");
                        }
                        atlas.Add(new AtlasOpFile(layer.Name, kind, path, ops));
                        files.Add(Path.GetRelativePath(layer.Dir, path).Replace('\\', '/'));
                        counts[4] += ops.Count;
                        if (path.EndsWith(".observed.json", StringComparison.OrdinalIgnoreCase))
                            counts[5] += ops.Count;
                    }
                }
            }

            infos.Add(new OverlayLayerInfo(layer.Name, layer.Dir, exists, files, 0, 0, 0, 0, counts[4], counts[5]));
        }

        for (var i = 0; i < infos.Count; i++)
        {
            var name = infos[i].Name;
            infos[i] = infos[i] with
            {
                Avoid = avoid.Count(a => a.Layer == name), Links = links.Count(l => l.Layer == name),
                NoMesh = noMesh.Count(a => a.Layer == name), PortalAvoidOff = off.Count(a => a.Layer == name),
            };
        }

        return new NavOverlay(avoid, links, noMesh, off, warnings, infos, atlas);
    }

    private static string? SchemaKind(JsonObject root)
    {
        var m = Regex.Match(Str(root["schema"]) ?? "", @"^redox-navoverlay/([a-z]+)/(\d+)$");
        return m.Success ? m.Groups[1].Value : null;
    }

    private static JsonObject? ReadSchema(string path, string? expectKind, List<string> warnings)
    {
        if (!File.Exists(path))
            return null;
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(File.ReadAllText(path), null,
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            warnings.Add($"{path}: unreadable: {e.Message}");
            return null;
        }

        if (root == null)
        {
            warnings.Add($"{path}: not a JSON object");
            return null;
        }

        var m = Regex.Match(Str(root["schema"]) ?? "", @"^redox-navoverlay/([a-z]+)/(\d+)$");
        if (!m.Success || (expectKind != null && m.Groups[1].Value != expectKind))
        {
            warnings.Add($"{path}: schema is not redox-navoverlay/{expectKind ?? "<kind>"}/1: skipped");
            return null;
        }

        if (m.Groups[2].Value != "1")
        {
            warnings.Add($"{path}: schema major {m.Groups[2].Value} is not understood: skipped");
            return null;
        }

        return root;
    }

    private static bool AddAvoid(JsonObject e, string id, string layer, List<AvoidArea> avoid, List<OverlayArea> off)
    {
        var kind = Str(e["kind"]) ?? "";
        var shape = Str(e["shape"]);
        var use = Str(e["use"]) ?? "both";
        (double Min, double Max)? zr = null;
        if (e["zRange"] is JsonArray z && z.Count == 2 && Num(z[0]) is { } z0 && Num(z[1]) is { } z1)
            zr = (z0, z1);

        WorldPoint center;
        double radius;
        List<(double X, double Y)>? poly = null;
        if (shape == "circle")
        {
            center = Pos(e["at"]);
            radius = Num(e["radius"]) ?? throw new FormatException("radius missing");
            if (radius <= 0)
                throw new FormatException("radius must be positive");
        }
        else if (shape == "polygon")
        {
            var lb = Convert.ToInt32(Str(e["lb"]) ?? throw new FormatException("lb missing"), 16);
            var ox = (lb >> 8) * WorldPoint.LandblockMeters;
            var oy = (lb & 0xFF) * WorldPoint.LandblockMeters;
            poly = new List<(double X, double Y)>();
            foreach (var p in e["points"]!.AsArray())
                poly.Add((ox + Num(p![0])!.Value, oy + Num(p[1])!.Value));
            if (poly.Count is < 3 or > 32)
                throw new FormatException("polygon needs 3 to 32 points");
            var cx = poly.Average(p => p.X);
            var cy = poly.Average(p => p.Y);
            center = new WorldPoint(cx, cy, double.NaN);
            radius = poly.Max(p => Math.Sqrt((p.X - cx) * (p.X - cx) + (p.Y - cy) * (p.Y - cy)));
        }
        else
        {
            throw new FormatException("shape must be circle or polygon");
        }

        var names = (e["names"] as JsonArray)?.Select(n => Str(n) ?? "").Where(n => n.Length > 0).ToList() ?? new List<string>();
        if (kind == "portal-avoid-off")
        {
            off.Add(new OverlayArea(id, center, radius, names.Count > 0 ? names : new List<string> { "*" }, layer));
            return true;
        }

        avoid.Add(new AvoidArea(id, kind, center, radius, poly, zr, use != "steer", names, layer));
        return true;
    }

    private static bool AddLink(JsonObject e, string id, string layer, List<ManualLink> links, List<OverlayArea> noMesh,
                                List<OverlayArea> off, List<string> warnings)
    {
        var kind = Str(e["kind"]);
        switch (kind)
        {
            case "link":
            {
                var mode = Str(e["mode"]) ?? "straight";
                var pts = new List<WorldPoint>();
                if (mode == "straight")
                {
                    pts.Add(Pos(e["from"]));
                    pts.Add(Pos(e["to"]));
                }
                else if (mode == "proven")
                {
                    foreach (var p in e["points"]!.AsArray())
                        pts.Add(Pos(p));
                    if (pts.Count < 2)
                        throw new FormatException("proven link needs 2 points");
                }
                else
                {
                    throw new FormatException("mode must be straight or proven");
                }

                var cf = Num(e["costFactor"]) ?? 1.0;
                if (cf <= 0)
                    throw new FormatException("costFactor must be positive");
                links.Add(new ManualLink(id, pts, e["bidirectional"]?.GetValueKind() == JsonValueKind.True, layer, cf));
                return true;
            }
            case "nomesh":
            case "portal-avoid-off":
            {
                var center = Pos(e["at"]);
                var radius = Num(e["radius"]) ?? throw new FormatException("radius missing");
                var portals = (e["portals"] as JsonArray)?.Select(n => Str(n) ?? "").Where(n => n.Length > 0).ToList() ?? new List<string>();
                if (kind == "nomesh")
                {
                    noMesh.Add(new OverlayArea(id, center, radius, portals, layer));
                    return true;
                }

                if (portals.Count == 0)
                    throw new FormatException("portal-avoid-off needs a portals list");
                off.Add(new OverlayArea(id, center, radius, portals, layer));
                return true;
            }
            default:
                warnings.Add($"links: entry {id}: unknown kind {kind}: skipped");
                return false;
        }
    }

    internal static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    internal static double? Num(JsonNode? n)
    {
        if (n is not JsonValue v || v.GetValueKind() != JsonValueKind.Number)
            return null;
        return double.Parse(v.ToJsonString(), CultureInfo.InvariantCulture);
    }

    internal static WorldPoint Pos(JsonNode? n)
    {
        if (n is not JsonObject o)
            throw new FormatException("Pos must be an object");
        var cell = Str(o["cell"]) ?? throw new FormatException("Pos needs a cell");
        var c = uint.Parse(cell, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return WorldPoint.FromCell(c, Num(o["x"]) ?? throw new FormatException("Pos needs x"),
            Num(o["y"]) ?? throw new FormatException("Pos needs y"), Num(o["z"]) ?? 0.0);
    }
}

public sealed class NavAtlas
{
    private static readonly string[] TownNetSections = { "arrivals", "entries", "exits", "walks" };

    public IReadOnlyList<MapPortal> Portals { get; }

    /// <summary>Every portal record, including those <see cref="Portals"/> leaves out.</summary>
    public IReadOnlyList<PortalRecord> PortalRecords { get; private init; } = Array.Empty<PortalRecord>();

    public IReadOnlyList<MapDungeon> Dungeons { get; private init; } = Array.Empty<MapDungeon>();

    public IReadOnlyList<MapLocation> Locations { get; }

    public IReadOnlyList<MapRecall> Recalls { get; }

    public TownNetwork TownNet { get; }

    public IReadOnlyList<MapTeleport> Teleports { get; }

    public IReadOnlyList<StaleWalk> StaleWalks => TownNet.StaleWalks;

    public IReadOnlyList<string> Warnings { get; }

    private NavAtlas(IReadOnlyList<MapPortal> portals, IReadOnlyList<MapLocation> locations, IReadOnlyList<MapRecall> recalls,
                     TownNetwork townNet, IReadOnlyList<MapTeleport> teleports, IReadOnlyList<string> warnings)
    {
        Portals = portals;
        Locations = locations;
        Recalls = recalls;
        TownNet = townNet;
        Teleports = teleports;
        Warnings = warnings;
    }

    public static NavAtlas Empty { get; } = new(Array.Empty<MapPortal>(), Array.Empty<MapLocation>(), Array.Empty<MapRecall>(),
        TownNetwork.Empty, Array.Empty<MapTeleport>(), Array.Empty<string>());

    /// <summary>An atlas built from records, without any files (tests, and tools that compare against a hand-made world).</summary>
    public static NavAtlas Create(IEnumerable<MapPortal>? portals = null, IEnumerable<MapLocation>? locations = null,
                                  IEnumerable<MapRecall>? recalls = null, TownNetwork? townNet = null,
                                  IEnumerable<MapTeleport>? teleports = null, IEnumerable<PortalRecord>? portalRecords = null,
                                  IEnumerable<MapDungeon>? dungeons = null) =>
        new((portals ?? Array.Empty<MapPortal>()).ToList(), (locations ?? Array.Empty<MapLocation>()).ToList(),
            (recalls ?? Array.Empty<MapRecall>()).ToList(), townNet ?? TownNetwork.Empty,
            (teleports ?? Array.Empty<MapTeleport>()).ToList(), Array.Empty<string>())
        {
            PortalRecords = (portalRecords ?? Array.Empty<PortalRecord>()).ToList(),
            Dungeons = (dungeons ?? Array.Empty<MapDungeon>()).ToList(),
        };

    public static NavAtlas Load(NavDataLocation loc, NavOverlay overlay)
    {
        var warnings = new List<string>();
        var locPath = loc.Dir == null ? null : Path.Combine(loc.Dir, "locations.json");
        var text = locPath != null && File.Exists(locPath) ? File.ReadAllText(locPath) : null;
        var atlas = text != null ? Atlas.Parse(text, locPath!) : null;
        var townPath = loc.Dir == null ? null : Path.Combine(loc.Dir, "townnet.json");
        var townBase = townPath != null && File.Exists(townPath) ? ReadObject(townPath, warnings) : null;
        var files = overlay.AtlasFiles;
        if (atlas == null && townBase == null && files.Count == 0)
            return Empty;

        List<MapPortal> portals;
        List<MapLocation> locations;
        List<PortalRecord> portalRecords;
        var locOps = files.Where(f => f.Kind is "locations" or "portals").ToList();
        if (locOps.Count == 0 && atlas != null)
        {
            (portals, locations) = BaseLocations(atlas);
            portalRecords = BasePortalRecords(atlas);
        }
        else
        {
            var recs = AtlasMerge.MergeLocations(atlas, locOps, warnings);
            portals = AtlasMerge.ToPortals(recs);
            locations = AtlasMerge.ToLocations(recs);
            portalRecords = AtlasMerge.ToPortalRecords(recs);
        }

        var recallRecs = text != null ? BaseRecalls(text) : new List<JsonObject>();
        AtlasMerge.ApplyLayers(recallRecs, files.Where(f => f.Kind == "recalls").ToList(), AtlasMerge.Recalls, warnings);
        var recalls = recallRecs.Select(r => new MapRecall((int)(NavOverlay.Num(r["spell"]) ?? 0), NavOverlay.Str(r["name"]) ?? "",
            AtlasMerge.WorldOf(r), AtlasMerge.CellOf(r), AtlasMerge.LayerOf(r), NavOverlay.Str(r["_op"]), r)).ToList();

        var townNet = AtlasMerge.MergeTownNet(townBase, files.Where(f => f.Kind == "townnet").ToList(), warnings);

        var teleportRecs = new List<JsonObject>();
        AtlasMerge.ApplyLayers(teleportRecs, files.Where(f => f.Kind == "teleports").ToList(), AtlasMerge.Teleports, warnings);
        var teleports = teleportRecs.Select(r =>
        {
            var to = r["to"] as JsonObject;
            return new MapTeleport(NavOverlay.Str(r["kind"]) ?? "", AtlasMerge.Teleports.Name(r) ?? "",
                to == null ? null : AtlasMerge.WorldOf(to), to == null ? null : AtlasMerge.CellOf(to),
                r["perCharacter"]?.GetValueKind() == JsonValueKind.True, AtlasMerge.LayerOf(r), NavOverlay.Str(r["_op"]), r);
        }).ToList();

        return new NavAtlas(portals, locations, recalls, townNet, teleports, warnings)
        {
            PortalRecords = portalRecords,
            Dungeons = text != null ? BaseDungeons(text) : new List<MapDungeon>(),
        };
    }

    private static JsonObject? ReadObject(string path, List<string> warnings)
    {
        try
        {
            return JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            warnings.Add($"{path}: unreadable: {e.Message}");
            return null;
        }
    }

    private static List<JsonObject> BaseRecalls(string text)
    {
        var list = new List<JsonObject>();
        using var doc = JsonDocument.Parse(text);
        if (doc.RootElement.TryGetProperty("recalls", out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var e in arr.EnumerateArray())
                if (e.ValueKind == JsonValueKind.Object && JsonNode.Parse(e.GetRawText()) is JsonObject o)
                    list.Add(o);
        return list;
    }

    private static List<PortalRecord> BasePortalRecords(Atlas atlas) =>
        atlas.Locations.Where(l => l.Type.Equals("Portal", StringComparison.Ordinal)).Select(l => new PortalRecord(
            l.Name, l.Cell, null, l.OnMap ? WorldPoint.FromNav(l.Ew, l.Ns) : null,
            l.HasDest && l.DestCell.Length > 0 ? l.DestCell : null, null,
            l.HasDest && l.DestOnMap ? WorldPoint.FromNav(l.DestEw, l.DestNs) : null, "base")
        {
            MinLevel = l.MinLevel, MaxLevel = l.MaxLevel, Quest = l.Quest, Closed = l.Closed,
        }).ToList();

    /// <summary>The Dungeon records' landblocks (<c>lb</c>): their position is the entrance, not the dungeon.</summary>
    private static List<MapDungeon> BaseDungeons(string text)
    {
        var list = new List<MapDungeon>();
        using var doc = JsonDocument.Parse(text);
        if (!doc.RootElement.TryGetProperty("locations", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return list;
        foreach (var e in arr.EnumerateArray())
        {
            if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("type", out var t) && t.GetString() == "Dungeon"
                && e.TryGetProperty("name", out var n) && n.GetString() is { } name && e.TryGetProperty("lb", out var lb)
                && ushort.TryParse(lb.GetString(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var landblock))
                list.Add(new MapDungeon(name, landblock));
        }

        return list;
    }

    private static (List<MapPortal>, List<MapLocation>) BaseLocations(Atlas atlas)
    {
        var portals = new List<MapPortal>();
        var locations = new List<MapLocation>(atlas.Locations.Count);
        foreach (var l in atlas.Locations)
        {
            WorldPoint? at = l.OnMap ? WorldPoint.FromNav(l.Ew, l.Ns) : null;
            locations.Add(new MapLocation(l.Name, l.Type, at, null, "base", null) { CellId = l.Cell, Place = l.Place });
            if (at == null || !l.Type.Equals("Portal", StringComparison.Ordinal))
                continue;
            WorldPoint? destination = l.HasDest && l.DestOnMap ? WorldPoint.FromNav(l.DestEw, l.DestNs) : null;
            portals.Add(new MapPortal(at.Value, null, l.Name, destination, l.MinLevel, l.MaxLevel, "base", null)
            {
                CellId = l.Cell, DestCellId = l.HasDest && l.DestCell.Length > 0 ? l.DestCell : null, Quest = l.Quest, Closed = l.Closed,
            });
        }

        return (portals, locations);
    }

    internal static IEnumerable<string> Sections => TownNetSections;

    private HashSet<ushort>? _dungeonLandblocks;

    /// <summary>
    /// A landblock that is a dungeon: it has places in dungeon cells, or a portal on the map leads into it, and no place
    /// of it is on the map (Atlas.DungeonLandblocks).  A dungeon's cells have their own coordinates, so a place in one
    /// has no world position: you get in through a portal.
    /// </summary>
    public bool IsDungeonLandblock(ushort landblock)
    {
        if (_dungeonLandblocks == null)
        {
            var dungeon = new HashSet<ushort>();
            var map = new HashSet<ushort>();
            foreach (var l in Locations)
            {
                if (CellOfId(l.Cell?.Landcell, l.CellId) is not { } cell)
                    continue;
                if (l.At != null && !l.CellOnly)
                    map.Add(Cells.Landblock(cell));
                else if (l.At == null && string.Equals(l.Place, "dungeon", StringComparison.Ordinal))
                    dungeon.Add(Cells.Landblock(cell));
            }

            foreach (var p in Portals)
                if (p.Destination == null && CellOfId(null, p.DestCellId) is { } dest && Cells.IsIndoor(dest))
                    dungeon.Add(Cells.Landblock(dest));
            dungeon.ExceptWith(map);
            _dungeonLandblocks = dungeon;
        }

        return _dungeonLandblocks.Contains(landblock);
    }

    internal static uint? CellOfId(uint? cell, string? id) =>
        cell ?? (id is { Length: 8 } && uint.TryParse(id, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var c) ? c : null);
}

internal static class AtlasMerge
{
    private static readonly string[] Confidence = { "observed", "manual", "nav", "wiki", "retail" };
    private static readonly string[] Low = { "wiki", "retail" };
    private static readonly string[] PositionKeys = { "cell", "x", "y", "ns", "ew" };

    internal delegate bool PosOf(JsonObject rec, out double x, out double y);

    internal sealed record Kind(string Label, Func<JsonObject, string?> Name, Func<JsonObject, string?> Type, PosOf Pos,
                                Func<JsonObject, JsonObject, bool>? Same = null, bool OnMap = false);

    internal static readonly Kind Locations = new("locations", r => NavOverlay.Str(r["name"]), r => NavOverlay.Str(r["type"]), TryWorld, OnMap: true);

    internal static readonly Kind Recalls = new("recalls", r => NavOverlay.Str(r["name"]), r => NavOverlay.Str(r["type"]), TryWorld);

    internal static readonly Kind Teleports = new("teleports", TeleportName, r => NavOverlay.Str(r["kind"]),
        (JsonObject r, out double x, out double y) =>
        {
            x = y = 0;
            return r["to"] is JsonObject to && TryWorld(to, out x, out y);
        });

    private static Kind TownNet(string section) => section switch
    {
        "arrivals" => new("townnet.arrivals", r => NavOverlay.Str(r["id"]), _ => null, TryWorld),
        "walks" => new("townnet.walks", r => NavOverlay.Str(r["exit"]), _ => null, NoPos,
            (a, b) => Eq(a["from"], b["from"]) && Eq(a["to"], b["to"])),
        _ => new("townnet." + section, r => NavOverlay.Str(r["name"]), _ => null, TryWorld,
            (a, b) => NavOverlay.Str(a["guid"]) is { Length: > 0 } && Eq(a["guid"], b["guid"])),
    };

    private static bool Moved(JsonObject before, JsonObject after)
    {
        const double meters = 0.5;
        if (!Eq(before["cell"], after["cell"]))
            return true;
        var a = CellOf(before);
        var b = CellOf(after);
        if (a != null && b != null)
            return Math.Sqrt((a.Value.X - b.Value.X) * (a.Value.X - b.Value.X) + (a.Value.Y - b.Value.Y) * (a.Value.Y - b.Value.Y)) > meters;
        return TryWorld(before, out var ax, out var ay) != TryWorld(after, out var bx, out var by)
               || Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by)) > meters;
    }

    private static bool NoPos(JsonObject r, out double x, out double y)
    {
        x = y = 0;
        return false;
    }

    private static bool Eq(JsonNode? a, JsonNode? b) =>
        string.Equals(NavOverlay.Str(a) ?? "", NavOverlay.Str(b) ?? "", StringComparison.OrdinalIgnoreCase);

    private static string? TeleportName(JsonObject r)
    {
        if (NavOverlay.Str(r["name"]) is { Length: > 0 } name)
            return name;
        if (r["trigger"] is JsonObject t)
            foreach (var k in new[] { "item", "command", "npc", "name" })
                if (NavOverlay.Str(t[k]) is { Length: > 0 } v)
                    return v;
        return NavOverlay.Str(r["trigger"]) ?? NavOverlay.Str(r["kind"]);
    }

    internal static string LayerOf(JsonObject r) => NavOverlay.Str(r["_layer"]) ?? "base";

    internal static WorldPoint? WorldOf(JsonObject r)
    {
        if (!TryWorld(r, out var x, out var y))
            return null;
        return new WorldPoint(x, y, CellOf(r)?.Z ?? double.NaN);
    }

    public static List<JsonObject> MergeLocations(Atlas? atlas, IReadOnlyList<AtlasOpFile> files, List<string> warnings)
    {
        var recs = new List<JsonObject>();
        if (atlas != null)
        {
            foreach (var l in atlas.Locations)
            {
                var r = new JsonObject
                {
                    ["name"] = l.Name, ["type"] = l.Type, ["cell"] = l.Cell, ["ns"] = l.Ns, ["ew"] = l.Ew,
                    ["wcid"] = (double)l.Wcid, ["minLevel"] = l.MinLevel, ["maxLevel"] = l.MaxLevel, ["_onmap"] = l.OnMap,
                };
                if (l.Place.Length > 0)
                    r["place"] = l.Place;
                if (l.Quest)
                    r["quest"] = true;
                if (l.Closed)
                    r["closed"] = true;
                if (l.HasDest)
                {
                    var dest = new JsonObject();
                    if (l.DestCell.Length > 0)
                        dest["cell"] = l.DestCell;
                    if (l.DestOnMap)
                        (dest["ns"], dest["ew"]) = (l.DestNs, l.DestEw);
                    r["dest"] = dest;
                }

                recs.Add(r);
            }
        }

        var converted = files.Select(f => f.Kind == "portals" ? f with { Ops = f.Ops.Select(FromPortalOp).ToList() } : f).ToList();
        ApplyLayers(recs, converted, Locations, warnings);
        return recs;
    }

    public static List<MapPortal> ToPortals(List<JsonObject> recs)
    {
        var portals = new List<MapPortal>();
        foreach (var r in recs)
        {
            if (!string.Equals(NavOverlay.Str(r["type"]), "Portal", StringComparison.Ordinal) || !OnMap(r))
                continue;
            if (!TryWorld(r, out var wx, out var wy))
                continue;
            var cell = CellOf(r);
            var dest = r["dest"] is JsonObject d && TryWorld(d, out var dx, out var dy) ? new WorldPoint(dx, dy) : (WorldPoint?)null;
            portals.Add(new MapPortal(new WorldPoint(wx, wy, cell?.Z ?? double.NaN), cell, NavOverlay.Str(r["name"]) ?? "", dest,
                (int)(NavOverlay.Num(r["minLevel"]) ?? 0), (int)(NavOverlay.Num(r["maxLevel"]) ?? 0), LayerOf(r), NavOverlay.Str(r["_op"]),
                NavOverlay.Str(r["spawnGroup"]),
                r["tags"] is JsonArray tags ? tags.Select(t => NavOverlay.Str(t) ?? "").Where(t => t.Length > 0).ToList() : null)
            {
                CellId = NavOverlay.Str(r["cell"]), DestCellId = r["dest"] is JsonObject dc ? NavOverlay.Str(dc["cell"]) : null,
                Quest = r["quest"]?.GetValueKind() == JsonValueKind.True, Closed = r["closed"]?.GetValueKind() == JsonValueKind.True,
            });
        }

        return portals;
    }

    public static List<PortalRecord> ToPortalRecords(List<JsonObject> recs)
    {
        var portals = new List<PortalRecord>();
        foreach (var r in recs)
        {
            if (!string.Equals(NavOverlay.Str(r["type"]), "Portal", StringComparison.Ordinal))
                continue;
            var dest = r["dest"] as JsonObject;
            WorldPoint? to = dest != null && TryWorld(dest, out var dx, out var dy)
                ? new WorldPoint(dx, dy, CellOf(dest)?.Z ?? double.NaN)
                : null;
            portals.Add(new PortalRecord(NavOverlay.Str(r["name"]) ?? "", NavOverlay.Str(r["cell"]), CellOf(r),
                OnMap(r) ? WorldOf(r) : null, dest == null ? null : NavOverlay.Str(dest["cell"]), dest == null ? null : CellOf(dest),
                to, LayerOf(r))
            {
                MinLevel = (int)(NavOverlay.Num(r["minLevel"]) ?? 0), MaxLevel = (int)(NavOverlay.Num(r["maxLevel"]) ?? 0),
                Quest = r["quest"]?.GetValueKind() == JsonValueKind.True, Closed = r["closed"]?.GetValueKind() == JsonValueKind.True,
                OpId = NavOverlay.Str(r["_op"]), Confidence = NavOverlay.Str(r["_confidence"]),
                Guid = NavOverlay.Num(r["guid"]) is { } g ? (long)g : null,
                Tags = r["tags"] is JsonArray tags ? tags.Select(t => NavOverlay.Str(t) ?? "").Where(t => t.Length > 0).ToList() : null,
            });
        }

        return portals;
    }

    public static List<MapLocation> ToLocations(List<JsonObject> recs) =>
        recs.Select(r => new MapLocation(NavOverlay.Str(r["name"]) ?? "", NavOverlay.Str(r["type"]) ?? "",
            OnMap(r) ? WorldOf(r) : null, CellOf(r), LayerOf(r), NavOverlay.Str(r["_op"]))
        {
            CellId = NavOverlay.Str(r["cell"]), Place = NavOverlay.Str(r["place"]),
            CellOnly = OnMap(r) && CellOf(r) is { IsIndoor: true } && (NavOverlay.Num(r["ns"]) == null || NavOverlay.Num(r["ew"]) == null),
            Guid = NavOverlay.Num(r["guid"]) is { } g ? (long)g : null,
            Confidence = NavOverlay.Str(r["_confidence"]), Seen = NavOverlay.Str(r["_seen"]),
        }).ToList();

    private static bool OnMap(JsonObject r) => r["_onmap"] is not JsonValue v || !v.TryGetValue<bool>(out var on) || on;

    public static TownNetwork MergeTownNet(JsonObject? baseFile, IReadOnlyList<AtlasOpFile> files, List<string> warnings)
    {
        if (baseFile == null && files.Count == 0)
            return TownNetwork.Empty;
        var sections = new Dictionary<string, List<JsonObject>>();
        foreach (var name in NavAtlas.Sections.Append("npcs"))
            sections[name] = (baseFile?[name] as JsonArray)?.OfType<JsonObject>().Select(o => (JsonObject)o.DeepClone()).ToList()
                             ?? new List<JsonObject>();
        var stale = new List<StaleWalk>();
        foreach (var layer in files.Select(f => f.Layer).Distinct())
        {
            foreach (var section in NavAtlas.Sections)
            {
                var ops = files.Where(f => f.Layer == layer).SelectMany(f => f.Ops)
                    .Where(o => NavOverlay.Str(o["_section"]) == section).ToList();
                if (ops.Count == 0)
                    continue;
                var walkKey = section == "exits" ? "to" : section == "arrivals" ? "from" : null;
                Apply(sections[section], layer, ops, TownNet(section), warnings, (op, rec, before) =>
                {
                    if (walkKey == null)
                        return;
                    var removed = before == null;
                    if (!removed && !Moved(before!, rec))
                        return;
                    var key = section == "exits" ? rec["guid"] : rec["id"];
                    var dropped = sections["walks"].RemoveAll(w => Eq(w[walkKey], key));
                    if (dropped > 0)
                        stale.Add(new StaleWalk(section == "exits" ? "exit" : "arrival", NavOverlay.Str(key) ?? "",
                            NavOverlay.Str(rec["name"]) ?? NavOverlay.Str(rec["id"]) ?? "", dropped, removed ? "removed" : "moved",
                            layer, NavOverlay.Str(op["id"])));
                });
            }
        }

        foreach (var f in files)
            foreach (var op in f.Ops.Where(o => !NavAtlas.Sections.Contains(NavOverlay.Str(o["_section"]))))
                warnings.Add($"overlay-bad-op: {NavOverlay.Str(op["id"])} in townnet section {NavOverlay.Str(op["_section"])} ({f.Layer})");

        TownNetItem Item(string section, JsonObject r) => new(section,
            section switch
            {
                "arrivals" => NavOverlay.Str(r["id"]) ?? "",
                "walks" => $"{NavOverlay.Str(r["from"])}>{NavOverlay.Str(r["to"])}",
                _ => NavOverlay.Str(r["guid"]) ?? "",
            },
            TownNet(section).Name(r) ?? "", section == "walks" ? null : CellOf(r), LayerOf(r), NavOverlay.Str(r["_op"]), r);
        List<TownNetItem> Items(string section) => sections[section].Select(r => Item(section, r)).ToList();
        return new TownNetwork(Items("arrivals"), Items("entries"), Items("exits"), Items("walks"), Items("npcs"), stale);
    }

    public static void ApplyLayers(List<JsonObject> recs, IReadOnlyList<AtlasOpFile> files, Kind kind, List<string> warnings)
    {
        foreach (var layer in files.Select(f => f.Layer).Distinct())
            Apply(recs, layer, files.Where(f => f.Layer == layer).SelectMany(f => f.Ops).ToList(), kind, warnings);
    }

    private static void Apply(List<JsonObject> recs, string layer, List<JsonObject> ops, Kind kind, List<string> warnings,
                              Action<JsonObject, JsonObject, JsonObject?>? changed = null)
    {
        foreach (var name in new[] { "remove", "override", "add" })
        {
            foreach (var op in ops.Where(o => OpName(o) == name && o["disabled"]?.GetValueKind() != JsonValueKind.True))
            {
                var id = NavOverlay.Str(op["id"]);
                if (name == "add")
                {
                    Add(recs, op, layer, kind, warnings);
                    continue;
                }

                if (op["match"] is not JsonObject match || match.Count == 0)
                {
                    warnings.Add($"overlay-bad-op: {id} has no match ({kind.Label})");
                    continue;
                }

                List<JsonObject> hits;
                try
                {
                    hits = recs.Where(r => Matches(r, match, kind)).ToList();
                }
                catch (Exception e) when (e is ArgumentException or FormatException or RegexMatchTimeoutException)
                {
                    warnings.Add($"overlay-bad-op: {id}: {e.Message} ({kind.Label})");
                    continue;
                }

                if (hits.Count == 0)
                {
                    warnings.Add($"overlay-unmatched: {id} ({kind.Label}, {layer})");
                    continue;
                }

                if (hits.Count > 1 && match["all"]?.GetValueKind() != JsonValueKind.True)
                {
                    warnings.Add($"overlay-multiple-match: {id} ({hits.Count}) ({kind.Label})");
                    continue;
                }

                foreach (var r in hits)
                {
                    if (name == "remove")
                    {
                        recs.Remove(r);
                        changed?.Invoke(op, r, null);
                        continue;
                    }

                    var before = changed != null ? (JsonObject)r.DeepClone() : null;
                    if (op["set"] is JsonObject set)
                        foreach (var (k, v) in set)
                            r[k] = v?.DeepClone();
                    r["_layer"] = layer;
                    r["_op"] = id;
                    // Only a new position puts a record on the map: a dungeon portal whose quest flag changes stays off it.
                    if (kind.OnMap && op["set"] is JsonObject put && PositionKeys.Any(put.ContainsKey))
                        r["_onmap"] = true;
                    changed?.Invoke(op, r, before);
                }
            }
        }
    }

    private static string? OpName(JsonObject o) => NavOverlay.Str(o["op"]);

    private static JsonObject FromPortalOp(JsonObject op)
    {
        if (OpName(op) != "add" || op["entry"] is not JsonObject e)
            return op;
        var n = (JsonObject)op.DeepClone();
        var entry = (JsonObject)e.DeepClone();
        entry["type"] = "Portal";
        if (entry["src"] is JsonObject src)
        {
            foreach (var k in new[] { "cell", "x", "y", "z" })
                if (src[k] != null)
                    entry[k] = src[k]!.DeepClone();
            entry.Remove("src");
        }

        if (entry["dst"] is JsonObject dst)
        {
            entry["dest"] = dst.DeepClone();
            entry.Remove("dst");
        }

        n["entry"] = entry;
        return n;
    }

    internal static CellPos? CellOf(JsonObject r)
    {
        var cell = NavOverlay.Str(r["cell"]);
        if (string.IsNullOrEmpty(cell) || NavOverlay.Num(r["x"]) is not { } x || NavOverlay.Num(r["y"]) is not { } y
            || !uint.TryParse(cell, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var c))
            return null;
        return new CellPos(c, x, y, NavOverlay.Num(r["z"]) ?? 0);
    }

    internal static bool TryWorld(JsonObject r, out double x, out double y)
    {
        x = y = 0;
        var cell = NavOverlay.Str(r["cell"]);
        var cx = NavOverlay.Num(r["x"]);
        var cy = NavOverlay.Num(r["y"]);
        uint c = 0;
        var cellOk = !string.IsNullOrEmpty(cell) && uint.TryParse(cell, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out c);
        if (cx != null && cy != null && cellOk && !Cells.IsIndoor(c))
        {
            var p = WorldPoint.FromCell(c, cx.Value, cy.Value, 0);
            (x, y) = (p.X, p.Y);
            return true;
        }

        if (NavOverlay.Num(r["ns"]) is { } ns && NavOverlay.Num(r["ew"]) is { } ew)
        {
            var p = WorldPoint.FromNav(ew, ns);
            (x, y) = (p.X, p.Y);
            return true;
        }

        if (cx != null && cy != null && cellOk)
        {
            var p = WorldPoint.FromCell(c, cx.Value, cy.Value, 0);
            (x, y) = (p.X, p.Y);
            return true;
        }

        return false;
    }

    private static bool Matches(JsonObject rec, JsonObject m, Kind kind)
    {
        foreach (var (k, v) in m)
        {
            switch (k)
            {
                case "guid":
                    if (!Eq(rec["guid"], v))
                        return false;
                    break;
                case "type":
                    if (!string.Equals(kind.Type(rec) ?? "", NavOverlay.Str(v) ?? "", StringComparison.OrdinalIgnoreCase))
                        return false;
                    break;
                case "name":
                    if (!string.Equals(kind.Name(rec) ?? "", NavOverlay.Str(v) ?? "", StringComparison.OrdinalIgnoreCase))
                        return false;
                    break;
                case "name~":
                    if (!Regex.IsMatch(kind.Name(rec) ?? "", NavOverlay.Str(v) ?? "", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
                        return false;
                    break;
                case "spell":
                case "wcid":
                    if (NavOverlay.Num(rec[k]) != NavOverlay.Num(v))
                        return false;
                    break;
                case "near":
                    if (v is not JsonObject near || !kind.Pos(rec, out var rx, out var ry))
                        return false;
                    var n = NavOverlay.Pos(near);
                    var radius = NavOverlay.Num(m["radius"]) ?? 5;
                    if (Math.Sqrt((rx - n.X) * (rx - n.X) + (ry - n.Y) * (ry - n.Y)) > radius)
                        return false;
                    break;
            }
        }

        return true;
    }

    private static bool Same(JsonObject a, JsonObject b, Kind kind)
    {
        if (kind.Same != null && kind.Same(a, b))
            return true;
        if (!string.Equals(kind.Name(a), kind.Name(b), StringComparison.OrdinalIgnoreCase) || kind.Type(a) != kind.Type(b))
            return false;
        return kind.Pos(a, out var ax, out var ay) && kind.Pos(b, out var bx, out var by)
               && Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by)) <= 2.0;
    }

    private static void Add(List<JsonObject> recs, JsonObject op, string layer, Kind kind, List<string> warnings)
    {
        var id = NavOverlay.Str(op["id"]);
        if (op["entry"] is not JsonObject entry)
        {
            warnings.Add($"overlay-bad-op: add {id} has no entry ({kind.Label})");
            return;
        }

        var e = (JsonObject)entry.DeepClone();
        foreach (var k in new[] { "spawnGroup", "tags" })
            if (e[k] == null && op[k] != null)
                e[k] = op[k]!.DeepClone();
        var conf = NavOverlay.Str(op["confidence"]) ?? "manual";
        foreach (var r in recs.ToList())
        {
            if (!Same(r, e, kind))
                continue;
            var old = NavOverlay.Str(r["_confidence"]);
            if (old != null && Low.Contains(old) && Array.IndexOf(Confidence, conf) < Array.IndexOf(Confidence, old))
            {
                recs.Remove(r);
                warnings.Add($"replaced {old} seed {NavOverlay.Str(r["_op"])} by {id}");
                break;
            }

            warnings.Add($"duplicate add skipped: {id} ({kind.Label})");
            return;
        }

        e["_layer"] = layer;
        e["_op"] = id;
        e["_confidence"] = conf;
        if ((NavOverlay.Str((op["evidence"] as JsonObject)?["last"]) ?? NavOverlay.Str(op["added"])) is { } seen)
            e["_seen"] = seen;
        if (kind.OnMap)
            e["_onmap"] = true;
        recs.Add(e);
    }
}
