// Ported from RynthSuite Tools/RynthNav.TownNet/Indoor.cs and WorldLoader.cs (MIT, see
// ThirdParty/RynthNav/LICENSE-RynthSuite.txt): any landblock, solids built per cell on demand, keep-outs instead of
// townnet.json's portal list, and a doorway table.
using System.Numerics;
using RynthNav.TownNet;

namespace RedoxExtensions.Nav.Indoor;

internal sealed class Footprint
{
    public Vector3[] Poly = Array.Empty<Vector3>();
    public bool Filled;
    public Vector2 Center;
    public float Radius;
    public float ZMin, ZMax;
    public string Source = "";

    /// <summary>The cell this solid belongs to; 0 = in the way wherever it is.</summary>
    public uint Cell;

    public float MinX, MinY, MaxX, MaxY;

    /// <summary>A filled polygon that is neither flat nor upright (a sloped ceiling over a ramp): only the part of it
    /// between step-up and head height at the feet's z is in the way.</summary>
    public bool Sloped;

    public float Dist(float x, float y) =>
        Poly.Length == 0 ? MathF.Max(0, Vector2.Distance(Center, new Vector2(x, y)) - Radius) : Geo.DistXY(Poly, x, y, Filled);

    /// <summary>The distance in plan to the part of this solid that is in the way of feet at z.</summary>
    public float Dist(float x, float y, float z)
    {
        if (!Sloped)
            return Dist(x, y);
        var band = ClipZ(ClipZ(Poly, z + IndoorWorld.StepUp, true), z + IndoorWorld.BodyHeight, false);
        return band.Count < 3 ? float.MaxValue : Geo.DistXY(band, x, y, true);
    }

    /// <summary>The part of a convex polygon above (or below) the height h.</summary>
    internal static List<Vector3> ClipZ(IReadOnlyList<Vector3> poly, float h, bool keepAbove)
    {
        var res = new List<Vector3>(poly.Count + 2);
        for (var i = 0; i < poly.Count; i++)
        {
            var a = poly[i];
            var b = poly[(i + 1) % poly.Count];
            var ina = keepAbove ? a.Z >= h : a.Z <= h;
            var inb = keepAbove ? b.Z >= h : b.Z <= h;
            if (ina)
                res.Add(a);
            if (ina != inb)
                res.Add(Vector3.Lerp(a, b, (h - a.Z) / (b.Z - a.Z)));
        }

        return res;
    }

    /// <summary>In the way of feet at z: above step-up height and below head height.</summary>
    public bool Blocks(float z) => ZMax > z + IndoorWorld.StepUp && ZMin < z + IndoorWorld.BodyHeight;

    private void Bounds()
    {
        if (Poly.Length == 0)
        {
            MinX = Center.X - Radius; MaxX = Center.X + Radius; MinY = Center.Y - Radius; MaxY = Center.Y + Radius;
            return;
        }

        MinX = Poly.Min(v => v.X); MaxX = Poly.Max(v => v.X); MinY = Poly.Min(v => v.Y); MaxY = Poly.Max(v => v.Y);
    }

    public static Footprint FromPolygon(Vector3[] p, string source)
    {
        var f = new Footprint { Poly = p, Filled = Geo.AreaXY(p) > 0.01f, ZMin = p.Min(v => v.Z), ZMax = p.Max(v => v.Z), Source = source };
        f.Sloped = f.Filled && f.ZMax - f.ZMin > 0.05f;
        f.Bounds();
        return f;
    }

    public static Footprint Disc(float x, float y, float r, float zmin, float zmax, string source)
    {
        var f = new Footprint { Center = new Vector2(x, y), Radius = r, ZMin = zmin, ZMax = zmax, Source = source };
        f.Bounds();
        return f;
    }
}

/// <summary>Somewhere touching uses or hurts: a portal object or a learned keep-out.</summary>
internal sealed class PortalZone
{
    public string Guid = "";
    public string Name = "";
    public uint Cell;
    public Vector3 Pos;
    public float Radius;
}

/// <summary>A cell portal with a doorway polygon, once per pair of cells.</summary>
internal sealed class Doorway
{
    public int Index;
    public uint A, B;
    public Vector3[] Polygon = Array.Empty<Vector3>();
    public Vector3 Center;
    public float Width;
    public Vector2 Normal;
    public float? FloorA, FloorB;

    public ulong Key => IndoorWorld.DoorwayKey(A, B);

    public uint Other(uint cell) => cell == A ? B : A;

    public float? FloorOf(uint cell) => cell == A ? FloorA : FloorB;
}

internal sealed class IndoorWorld
{
    public const float StepUp = 0.61f; // the human Setup's StepUpHeight (0.6 m), plus a margin
    public const float BodyHeight = 1.8f;
    public const float StepZ = 0.45f;
    public const uint HumanSetup = 0x02000001;
    public const float DefaultRadius = 0.48f;
    private const float Bucket = 4f;

    public readonly Dictionary<uint, EnvCell> Cells = new();
    public readonly HashSet<uint> DungeonCells = new();
    public readonly List<Doorway> Doorways = new();
    public readonly Dictionary<uint, List<Doorway>> DoorwaysOf = new();
    public readonly Dictionary<uint, (Vector2 Min, Vector2 Max, float ZMin, float ZMax)> Bounds = new();
    public readonly List<Footprint> Solids = new();
    public readonly List<PortalZone> Portals = new();
    public readonly List<string> Notes = new();
    public float AgentRadius = DefaultRadius;

    /// <summary>How far a step may go up and down: the player Setup's StepUpHeight and StepDownHeight (TownNet's
    /// 0.45 m both ways when the setup can't be read).</summary>
    public float StepUpLimit = StepZ, StepDownLimit = StepZ;

    public bool CanStep(float fromZ, float toZ) => toZ - fromZ <= StepUpLimit && fromZ - toZ <= StepDownLimit;

    private readonly ModelReader? _models;
    private readonly HashSet<uint> _solidCells = new();
    private readonly Dictionary<(int, int), List<Footprint>> _buckets = new();

    public IndoorWorld(ModelReader? models = null) => _models = models;

    public ushort Landblock { get; init; }

    /// <summary>A Setup's StepUpHeight and StepDownHeight (ACE SetupModel.Unpack: they follow Height and Radius).</summary>
    internal static (float Up, float Down)? SetupStepHeights(byte[]? data)
    {
        if (data == null)
            return null;
        try
        {
            using var r = new BinaryReader(new MemoryStream(data));
            r.ReadUInt32();
            var flags = r.ReadUInt32();
            var parts = r.ReadUInt32();
            if (parts > 1000)
                return null;
            r.BaseStream.Seek(parts * 4L, SeekOrigin.Current);
            if ((flags & 1) != 0)
                r.BaseStream.Seek(parts * 4L, SeekOrigin.Current);
            if ((flags & 2) != 0)
                r.BaseStream.Seek(parts * 12L, SeekOrigin.Current);
            for (var k = 0; k < 2; k++)
                r.BaseStream.Seek(r.ReadInt32() * 36L, SeekOrigin.Current);
            var placements = r.ReadInt32();
            for (var p = 0; p < placements; p++)
            {
                r.ReadInt32();
                r.BaseStream.Seek(parts * 28L, SeekOrigin.Current);
                if (r.ReadUInt32() != 0)
                    return null;
            }

            r.BaseStream.Seek(r.ReadUInt32() * 20L, SeekOrigin.Current);
            r.BaseStream.Seek(r.ReadUInt32() * 16L, SeekOrigin.Current);
            r.ReadSingle();
            r.ReadSingle();
            return (r.ReadSingle(), r.ReadSingle());
        }
        catch (EndOfStreamException)
        {
            return null;
        }
    }

    public static ulong DoorwayKey(uint a, uint b) => a < b ? ((ulong)a << 32) | b : ((ulong)b << 32) | a;

    public static IndoorWorld Load(DatSource dats, ushort landblock)
    {
        var models = new ModelReader(dats.Portal);
        var w = new IndoorWorld(models) { Landblock = landblock };
        w.ConfigureBody(dats, models);
        foreach (var c in CellDat.LoadLandblock(dats.Cell, dats.Portal, landblock))
            w.Cells[c.Id] = c;
        w.AddObjectFloors();
        var broken = w.Cells.Values.Count(c => !c.GeometryOk);
        if (broken > 0)
            w.Notes.Add($"{broken} cells with no physics geometry");
        w.Derive();
        return w;
    }

    /// <summary>The walker's radius and step heights, from the human Setup.</summary>
    internal void ConfigureBody(DatSource dats, ModelReader models)
    {
        var human = models.Get(HumanSetup);
        var body = human.Spheres.Select(sp => sp.Radius).Concat(human.Cylinders.Select(c => c.Radius)).DefaultIfEmpty(0).Max();
        if (body > 0.1f)
            AgentRadius = body;
        else
            Notes.Add($"setup {HumanSetup:X8} has no collision spheres; walker radius {DefaultRadius} m assumed");

        if (SetupStepHeights(dats.Portal.GetFileData(HumanSetup)) is { Up: > 0.1f and < 2f, Down: > 0.1f and < 5f } step)
        {
            StepUpLimit = step.Up;
            StepDownLimit = step.Down;
        }
    }

    /// <summary>Static objects people walk on (ramps, stairs, platforms): their upward-facing physics polygons become
    /// floors of the object's cell, and are left out of the solids.</summary>
    public void AddObjectFloors()
    {
        foreach (var c in Cells.Values)
            OwnFloors[c.Id] = c.Floors.ToList();
        if (_models == null)
            return;
        var adds = new List<(EnvCell Cell, Vector3[] Poly)>();
        foreach (var c in Cells.Values)
        {
            var near = StepTargets(c).Prepend(c.Id).Distinct().Select(id => Cells[id]).Where(n => n.Floors.Count > 0).ToList();
            foreach (var s in c.Stabs)
            {
                var shape = _models.Get(s.Id);
                foreach (var poly in shape.Polygons)
                {
                    var p = poly.Select(v => Vector3.Transform(v, s.Rotation) + s.Origin).ToArray();
                    if (!IsObjectFloor(p))
                        continue;
                    ObjectFloors.Add(p);
                    foreach (var n in near)
                        if (n == c || Overlaps(n, p))
                            adds.Add((n, p));
                }
            }
        }

        foreach (var (cell, poly) in adds)
            if (!cell.Floors.Contains(poly))
                cell.Floors.Add(poly);
        _passages.Clear();
        _passageBoxes.Clear();
        _entries.Clear();
        _touching.Clear();
    }

    /// <summary>Floors of a cell from its own cell structure (not from objects standing in it).</summary>
    public readonly Dictionary<uint, List<Vector3[]>> OwnFloors = new();

    /// <summary>Floor polygons that come from static objects; a cell samples them only over its own floor.</summary>
    public readonly HashSet<Vector3[]> ObjectFloors = new(ReferenceEqualityComparer.Instance);

    public bool OverOwnFloor(EnvCell c, float x, float y, float eps = 0.01f) =>
        !OwnFloors.TryGetValue(c.Id, out var own) || own.Count == 0 || own.Any(f => Geo.InsideXY(f, x, y, eps));

    private static bool Overlaps(EnvCell c, Vector3[] p)
    {
        float minX = p.Min(v => v.X), maxX = p.Max(v => v.X), minY = p.Min(v => v.Y), maxY = p.Max(v => v.Y);
        foreach (var f in c.Floors)
        {
            if (f.Max(v => v.X) < minX || f.Min(v => v.X) > maxX || f.Max(v => v.Y) < minY || f.Min(v => v.Y) > maxY)
                continue;
            if (p.Max(v => v.Z) < f.Min(v => v.Z) - 0.5f)
                continue;
            return true;
        }

        return false;
    }

    internal static bool IsObjectFloor(Vector3[] p) => p.Length >= 3 && CellDat.Normal(p).Z >= CellDat.FloorZ && Geo.AreaXY(p) >= 0.25f;

    private readonly Dictionary<(uint, uint), Vector3[][]> _passages = new();
    private readonly Dictionary<(uint, uint), (float MinX, float MinY, float MaxX, float MaxY)> _passageBoxes = new();

    /// <summary>Is (x, y) within <paramref name="margin"/> of the plan box of the passages from a into b?  A step
    /// shorter than the margin can cross into b only from there.</summary>
    public bool NearPassage(uint a, uint b, float x, float y, float margin)
    {
        if (!_passageBoxes.TryGetValue((a, b), out var box))
        {
            var polys = Passages(a, b);
            box = polys.Length == 0
                ? (float.MaxValue, float.MaxValue, float.MinValue, float.MinValue)
                : (polys.Min(p => p.Min(v => v.X)), polys.Min(p => p.Min(v => v.Y)), polys.Max(p => p.Max(v => v.X)), polys.Max(p => p.Max(v => v.Y)));
            _passageBoxes[(a, b)] = box;
        }

        return x >= box.MinX - margin && x <= box.MaxX + margin && y >= box.MinY - margin && y <= box.MaxY + margin;
    }

    /// <summary>The doorway polygons a step from cell a into cell b may pass through: the doorways between them, and
    /// those along a chain of floorless (open air) cells between them.</summary>
    public Vector3[][] Passages(uint a, uint b)
    {
        if (_passages.TryGetValue((a, b), out var known))
            return known;
        var list = new List<Vector3[]>();
        if (Cells.TryGetValue(a, out var ca))
        {
            list.AddRange(DoorwayPolygons(ca, b));
            foreach (var (to, polys) in AirRoutes(ca))
                if (to == b)
                    list.AddRange(polys.Where(p => !list.Contains(p)));
        }

        return _passages[(a, b)] = list.ToArray();
    }

    private const int MaxAirCells = 3;

    /// <summary>The cells beyond the floorless cells next to a (up to <see cref="MaxAirCells"/> of them in a row), each
    /// with the doorway polygons on the way; a stair top can stand two air cells above its stairwell.</summary>
    private IEnumerable<(uint To, List<Vector3[]> Polys)> AirRoutes(EnvCell a)
    {
        var frontier = new List<(EnvCell Cell, List<Vector3[]> Polys, HashSet<uint> Seen)>();
        foreach (var p in a.Portals)
            if (p.OtherCell != 0xFFFF && p.Polygon.Length >= 3 && Cells.TryGetValue(Full(a, p.OtherCell), out var x) && x.Floors.Count == 0)
                frontier.Add((x, new List<Vector3[]> { p.Polygon }, new HashSet<uint> { a.Id, x.Id }));
        for (var depth = 0; depth < MaxAirCells && frontier.Count > 0; depth++)
        {
            var next = new List<(EnvCell, List<Vector3[]>, HashSet<uint>)>();
            foreach (var (x, polys, seen) in frontier)
                foreach (var q in x.Portals)
                {
                    if (q.OtherCell == 0xFFFF || q.Polygon.Length < 3 || !Cells.TryGetValue(Full(x, q.OtherCell), out var y) || seen.Contains(y.Id))
                        continue;
                    var path = new List<Vector3[]>(polys) { q.Polygon };
                    yield return (y.Id, path);
                    if (y.Floors.Count == 0)
                        next.Add((y, path, new HashSet<uint>(seen) { y.Id }));
                }

            frontier = next;
        }
    }

    private static readonly float[] Lifts = { 0.6f, 0.3f, 0.05f, 1.2f };

    /// <summary>Does a step from a to b (feet on the floor) pass through one of the polygons, at some height of the body?
    /// One height is not enough: a sloped tunnel mouth meets the floor at the cell boundary.</summary>
    public static bool StepCrosses(Vector3[][] polys, Vector3 a, Vector3 b)
    {
        foreach (var lift in Lifts)
        {
            var pa = a with { Z = a.Z + lift };
            var pb = b with { Z = b.Z + lift };
            foreach (var poly in polys)
                if (Geo.SegmentCrosses(poly, pa, pb))
                    return true;
        }

        return false;
    }

    /// <summary>Does a step from a in cell ca to b in cell cb cross into cb?</summary>
    public bool Crosses(uint ca, uint cb, Vector3 a, Vector3 b)
    {
        if (StepCrosses(Passages(ca, cb), a, b))
            return true;
        foreach (var poly in EntryPassages(ca, cb))
            if (FlatCrossing(poly, a, b))
                return true;
        return false;
    }

    private readonly Dictionary<(uint, uint), Vector3[][]> _entries = new();

    /// <summary>The last doorway polygon on each way from cell a into cell b: the one in b's own wall, floor or ceiling.</summary>
    private Vector3[][] EntryPassages(uint a, uint b)
    {
        if (_entries.TryGetValue((a, b), out var known))
            return known;
        var list = new List<Vector3[]>();
        if (Cells.TryGetValue(a, out var ca))
        {
            list.AddRange(DoorwayPolygons(ca, b));
            foreach (var (to, polys) in AirRoutes(ca))
                if (to == b && !list.Contains(polys[^1]))
                    list.Add(polys[^1]);
        }

        return _entries[(a, b)] = list.ToArray();
    }

    /// <summary>A flat doorway at the top of a ramp (the ramp rises through a hole in the floor above and meets it at
    /// the hole's edge): the feet never pass through its plane, so a step crosses it when it crosses the hole's edge in
    /// plan with both feet within a step of its height.</summary>
    private static bool FlatCrossing(Vector3[] poly, Vector3 a, Vector3 b)
    {
        if (poly.Length < 3 || MathF.Abs(CellDat.Normal(poly).Z) < 0.95f)
            return false;
        var h = poly.Average(v => v.Z);
        if (MathF.Abs(a.Z - h) > StepUp || MathF.Abs(b.Z - h) > StepUp)
            return false;
        return Geo.InsideXY(poly, a.X, a.Y, 0.02f) != Geo.InsideXY(poly, b.X, b.Y, 0.02f);
    }

    /// <summary>The cells a step out of cell a can land in: its doorway neighbours, and the cells beyond floorless ones.</summary>
    public IEnumerable<uint> StepTargets(EnvCell a)
    {
        var seen = new HashSet<uint>();
        foreach (var p in a.Portals)
            if (p.OtherCell != 0xFFFF && p.Polygon.Length >= 3 && Cells.TryGetValue(Full(a, p.OtherCell), out var x) && seen.Add(x.Id))
                yield return x.Id;
        foreach (var (to, _) in AirRoutes(a))
            if (to != a.Id && seen.Add(to))
                yield return to;
    }

    /// <summary>Dungeon cells, bounds and the doorway table; call after filling <see cref="Cells"/>.</summary>
    public void Derive()
    {
        DungeonCells.Clear();
        Doorways.Clear();
        DoorwaysOf.Clear();
        Bounds.Clear();
        _touching.Clear();
        foreach (var c in Cells.Values)
        {
            if ((c.Flags & 0x01) == 0)
                DungeonCells.Add(c.Id);
            if (c.Floors.Count > 0)
            {
                var all = c.Floors.SelectMany(f => f);
                Bounds[c.Id] = (new Vector2(all.Min(v => v.X), all.Min(v => v.Y)), new Vector2(all.Max(v => v.X), all.Max(v => v.Y)),
                    all.Min(v => v.Z), all.Max(v => v.Z));
            }
        }

        var seen = new HashSet<ulong>();
        foreach (var c in Cells.Values.OrderBy(c => c.Id))
        {
            foreach (var p in c.Portals)
            {
                if (p.OtherCell == 0xFFFF || p.Polygon.Length < 3)
                    continue;
                var other = Full(c, p.OtherCell);
                if (!Cells.ContainsKey(other) || !seen.Add(DoorwayKey(c.Id, other)))
                    continue;
                var d = MakeDoorway(c, Cells[other], p.Polygon);
                d.Index = Doorways.Count;
                Doorways.Add(d);
                Add(c.Id, d);
                Add(other, d);
            }
        }

        void Add(uint cell, Doorway d)
        {
            if (!DoorwaysOf.TryGetValue(cell, out var list))
                DoorwaysOf[cell] = list = new List<Doorway>();
            list.Add(d);
        }
    }

    private Doorway MakeDoorway(EnvCell a, EnvCell b, Vector3[] poly)
    {
        var center = new Vector3(poly.Average(v => v.X), poly.Average(v => v.Y), poly.Min(v => v.Z));
        float width = 0;
        for (var i = 0; i < poly.Length; i++)
            for (var j = i + 1; j < poly.Length; j++)
                width = MathF.Max(width, Vector2.Distance(new Vector2(poly[i].X, poly[i].Y), new Vector2(poly[j].X, poly[j].Y)));
        var n3 = CellDat.Normal(poly);
        var n = new Vector2(n3.X, n3.Y);
        n = n.LengthSquared() > 1e-6f ? Vector2.Normalize(n) : Vector2.Zero;
        var d = new Doorway { A = a.Id, B = b.Id, Polygon = poly, Center = center, Width = width, Normal = n };
        if (n != Vector2.Zero)
        {
            foreach (var side in new[] { 0.3f, -0.3f })
            {
                var x = center.X + n.X * side;
                var y = center.Y + n.Y * side;
                d.FloorA ??= FloorZ(a, x, y, center.Z, 0.05f) is { } za && MathF.Abs(za - center.Z) < 3 ? za : null;
                d.FloorB ??= FloorZ(b, x, y, center.Z, 0.05f) is { } zb && MathF.Abs(zb - center.Z) < 3 ? zb : null;
            }
        }
        else
        {
            // A horizontal doorway (a hole in a floor or ceiling): its floors are those under its centre.
            d.FloorA = FloorZ(a, center.X, center.Y, center.Z, 0.05f);
            d.FloorB = FloorZ(b, center.X, center.Y, center.Z, 0.05f);
        }

        return d;
    }

    public Doorway? DoorwayBetween(uint a, uint b)
    {
        if (!DoorwaysOf.TryGetValue(a, out var list))
            return null;
        foreach (var d in list)
            if (d.Other(a) == b)
                return d;
        return null;
    }

    public uint Full(EnvCell from, ushort other) => (from.Id & 0xFFFF0000u) | other;

    private readonly Dictionary<uint, (Vector3[] F, float MinX, float MinY, float MaxX, float MaxY)[]> _floorBoxes = new();

    private (Vector3[] F, float MinX, float MinY, float MaxX, float MaxY)[] FloorBoxes(EnvCell c)
    {
        if (!_floorBoxes.TryGetValue(c.Id, out var boxes) || boxes.Length != c.Floors.Count)
            _floorBoxes[c.Id] = boxes = c.Floors.Select(f => (f, f.Min(v => v.X), f.Min(v => v.Y), f.Max(v => v.X), f.Max(v => v.Y))).ToArray();
        return boxes;
    }

    public float? FloorZ(EnvCell c, float x, float y, float? near = null, float eps = 0.01f)
    {
        float? best = null;
        foreach (var (f, minX, minY, maxX, maxY) in FloorBoxes(c))
        {
            if (x < minX - eps || x > maxX + eps || y < minY - eps || y > maxY + eps || !Geo.InsideXY(f, x, y, eps))
                continue;
            if (ObjectFloors.Contains(f) && !OverOwnFloor(c, x, y, MathF.Max(eps, 0.01f)))
                continue;
            var z = Geo.PlaneZ(f, x, y);
            if (best == null || (near != null && MathF.Abs(z - near.Value) < MathF.Abs(best.Value - near.Value)))
                best = z;
        }

        return best;
    }

    public IEnumerable<Vector3[]> DoorwayPolygons(EnvCell a, uint b)
    {
        var bs = (ushort)(b & 0xFFFF);
        foreach (var p in a.Portals)
            if (p.OtherCell == bs && p.Polygon.Length >= 3)
                yield return p.Polygon;
    }

    /// <summary>Follows the straight segment a-b along the floor from cell <paramref name="start"/>; it may change cell
    /// only through a doorway.  The cells visited, or null with the reason.</summary>
    public List<uint>? Trace(Vector3 a, Vector3 b, uint start, out string why, float step = 0.05f, List<uint>? perStep = null)
    {
        why = "";
        if (!Cells.TryGetValue(start, out var cur))
        {
            why = $"no cell {start:X8}";
            return null;
        }

        var cells = new List<uint> { start };
        perStep?.Add(start);
        var len = Vector2.Distance(new Vector2(a.X, a.Y), new Vector2(b.X, b.Y));
        var n = Math.Max(1, (int)MathF.Ceiling(len / step));
        var prev = a;
        var prevZ = FloorZ(cur, a.X, a.Y, a.Z, 0.02f) ?? float.NaN;
        if (float.IsNaN(prevZ))
        {
            why = $"start ({a.X:F2},{a.Y:F2}) is not on the floor of {start:X8}";
            return null;
        }

        for (var i = 1; i <= n; i++)
        {
            var p = Vector3.Lerp(a, b, i / (float)n);
            EnvCell? next = null;
            var pa = new Vector3(prev.X, prev.Y, prevZ);
            foreach (var oid in StepTargets(cur))
            {
                if (!NearPassage(cur.Id, oid, p.X, p.Y, step * 2))
                    continue;
                var other = Cells[oid];
                var oz = FloorZ(other, p.X, p.Y, prevZ, 0.02f);
                if (oz == null || !CanStep(prevZ, oz.Value))
                    continue;
                if (Crosses(cur.Id, oid, pa, new Vector3(p.X, p.Y, oz.Value)))
                {
                    next = other;
                    break;
                }
            }

            if (next != null)
            {
                cur = next;
                cells.Add(cur.Id);
                prevZ = FloorZ(cur, p.X, p.Y, prevZ, 0.02f)!.Value;
            }
            else
            {
                var z = FloorZ(cur, p.X, p.Y, prevZ, 0.02f);
                if (z == null && SlowCrossing(cur, a, b, len, i / (float)n, prevZ, p) is { } late)
                {
                    cur = late.Cell;
                    cells.Add(cur.Id);
                    prevZ = late.Z;
                    prev = p;
                    perStep?.Add(cur.Id);
                    continue;
                }

                if (z == null)
                {
                    why = $"({p.X:F2},{p.Y:F2}) is off the floor of {cur.Id:X8}";
                    return null;
                }

                if (!CanStep(prevZ, z.Value))
                {
                    why = $"({p.X:F2},{p.Y:F2}) height jump {prevZ:F2} -> {z:F2} in {cur.Id:X8}";
                    return null;
                }

                prevZ = z.Value;
            }

            prev = p;
            perStep?.Add(cur.Id);
        }

        return cells;
    }

    /// <summary>A doorway crossed within half a metre of p (a sloped tunnel mouth is crossed at a height the
    /// 5 cm sample steps can miss): the cell beyond it, with its floor at p.</summary>
    private (EnvCell Cell, float Z)? SlowCrossing(EnvCell cur, Vector3 a, Vector3 b, float len, float t, float prevZ, Vector3 p)
    {
        var window = 0.5f / MathF.Max(len, 1e-3f);
        var back = Vector3.Lerp(a, b, MathF.Max(0, t - window));
        var ahead = Vector3.Lerp(a, b, MathF.Min(1, t + window));
        foreach (var oid in StepTargets(cur))
        {
            if (!NearPassage(cur.Id, oid, p.X, p.Y, 0.6f))
                continue;
            var other = Cells[oid];
            if (FloorZ(other, p.X, p.Y, prevZ, 0.02f) is not { } oz || !CanStep(prevZ, oz))
                continue;
            var az = FloorZ(other, ahead.X, ahead.Y, oz, 0.02f) ?? oz;
            if (Crosses(cur.Id, oid, back with { Z = prevZ }, ahead with { Z = az }))
                return (other, oz);
        }

        return null;
    }

    /// <summary>Adds the walls and static objects of these cells to <see cref="Solids"/> (once per cell).</summary>
    public void EnsureSolids(IEnumerable<uint> cells)
    {
        foreach (var id in cells)
        {
            if (!_solidCells.Add(id) || !Cells.TryGetValue(id, out var c))
                continue;
            foreach (var wall in c.Walls)
                AddSolid(Footprint.FromPolygon(wall, $"wall {id:X8}"), id);
            if (_models == null)
                continue;
            foreach (var s in c.Stabs)
            {
                var shape = _models.Get(s.Id);
                if (!shape.IsEmpty)
                    AddShape(shape, s.Origin, s.Rotation, 1f, $"object {s.Id:X8} in {id:X8}", floors: false, cell: id);
            }
        }
    }

    public void AddShape(ModelShape shape, Vector3 origin, Quaternion rot, float scale, string source, bool polygons = true, bool floors = true, uint cell = 0)
    {
        if (polygons)
            foreach (var poly in shape.Polygons)
            {
                var p = poly.Select(v => Vector3.Transform(v * scale, rot) + origin).ToArray();
                if (floors || !IsObjectFloor(p))
                    AddSolid(Footprint.FromPolygon(p, source), cell);
            }
        foreach (var (o, r, h) in shape.Cylinders)
        {
            var c = Vector3.Transform(o * scale, rot) + origin;
            AddSolid(Footprint.Disc(c.X, c.Y, r * scale, c.Z, c.Z + h * scale, source), cell);
        }

        foreach (var (o, r) in shape.Spheres)
        {
            var c = Vector3.Transform(o * scale, rot) + origin;
            AddSolid(Footprint.Disc(c.X, c.Y, r * scale, c.Z - r * scale, c.Z + r * scale, source), cell);
        }
    }

    public ModelShape? Model(uint id) => _models?.Get(id);

    private readonly Dictionary<uint, HashSet<uint>> _touching = new();

    /// <summary>Can a walker in cell <paramref name="from"/> run into the solids of cell <paramref name="of"/>?  The
    /// client collides a body only with its own cell and the cells it reaches through the portals it touches; cells of
    /// a dungeon may share the same space without being connected there.  This takes every chain of portals that stays
    /// within <see cref="NavGrid.ClearMax"/> of the walker's cell, so it is never less than what the client tests.</summary>
    public bool Touches(uint from, uint of) => from == 0 || of == 0 || from == of || !Cells.ContainsKey(from) || Touching(from).Contains(of);

    private HashSet<uint> Touching(uint from)
    {
        if (_touching.TryGetValue(from, out var known))
            return known;
        var set = new HashSet<uint> { from };
        var home = Cells[from];
        var own = home.Floors.Where(f => !ObjectFloors.Contains(f)).Concat(home.Walls).Concat(home.Portals.Select(p => p.Polygon))
            .SelectMany(p => p).ToList();
        if (own.Count > 0)
        {
            var reach = new Vector3(NavGrid.ClearMax);
            var min = own.Aggregate(Vector3.Min) - reach;
            var max = own.Aggregate(Vector3.Max) + reach + new Vector3(0, 0, BodyHeight);
            var queue = new Queue<EnvCell>();
            queue.Enqueue(home);
            while (queue.TryDequeue(out var c))
                foreach (var p in c.Portals)
                {
                    if (p.OtherCell == 0xFFFF || p.Polygon.Length < 3 || !Cells.TryGetValue(Full(c, p.OtherCell), out var next) || set.Contains(next.Id))
                        continue;
                    var lo = p.Polygon.Aggregate(Vector3.Min);
                    var hi = p.Polygon.Aggregate(Vector3.Max);
                    if (lo.X > max.X || hi.X < min.X || lo.Y > max.Y || hi.Y < min.Y || lo.Z > max.Z || hi.Z < min.Z)
                        continue;
                    set.Add(next.Id);
                    queue.Enqueue(next);
                }
        }

        return _touching[from] = set;
    }

    public void AddSolid(Footprint f, uint cell = 0)
    {
        f.Cell = cell;
        Solids.Add(f);
        for (var bx = (int)MathF.Floor(f.MinX / Bucket); bx <= (int)MathF.Floor(f.MaxX / Bucket); bx++)
            for (var by = (int)MathF.Floor(f.MinY / Bucket); by <= (int)MathF.Floor(f.MaxY / Bucket); by++)
            {
                if (!_buckets.TryGetValue((bx, by), out var l))
                    _buckets[(bx, by)] = l = new List<Footprint>();
                l.Add(f);
            }
    }

    /// <summary>The solids whose bounds come within <paramref name="margin"/> of the box.</summary>
    public IEnumerable<Footprint> SolidsNear(float minX, float minY, float maxX, float maxY, float margin)
    {
        var seen = new HashSet<Footprint>();
        for (var bx = (int)MathF.Floor((minX - margin) / Bucket); bx <= (int)MathF.Floor((maxX + margin) / Bucket); bx++)
            for (var by = (int)MathF.Floor((minY - margin) / Bucket); by <= (int)MathF.Floor((maxY + margin) / Bucket); by++)
            {
                if (!_buckets.TryGetValue((bx, by), out var list))
                    continue;
                foreach (var f in list)
                    if (seen.Add(f))
                        yield return f;
            }
    }

    /// <summary>The distance to the nearest solid in the way of feet at (x, y, z) in <paramref name="cell"/>
    /// (0 = whichever cell: every solid counts), up to <paramref name="limit"/>.</summary>
    public float SolidDist(float x, float y, float z, float limit, out Footprint? which, uint cell = 0)
    {
        which = null;
        var best = limit;
        int bx0 = (int)MathF.Floor((x - limit) / Bucket), bx1 = (int)MathF.Floor((x + limit) / Bucket);
        int by0 = (int)MathF.Floor((y - limit) / Bucket), by1 = (int)MathF.Floor((y + limit) / Bucket);
        for (var bx = bx0; bx <= bx1; bx++)
            for (var by = by0; by <= by1; by++)
            {
                if (!_buckets.TryGetValue((bx, by), out var list))
                    continue;
                foreach (var f in list)
                {
                    if (x < f.MinX - best || x > f.MaxX + best || y < f.MinY - best || y > f.MaxY + best)
                        continue;
                    if (!f.Blocks(z) || !Touches(cell, f.Cell))
                        continue;
                    var d = f.Dist(x, y, z);
                    if (d < best)
                    {
                        best = d;
                        which = f;
                    }
                }
            }

        return best;
    }

    public float PortalDist(float x, float y, float z, string? except, out PortalZone? which)
    {
        which = null;
        var best = float.MaxValue;
        foreach (var p in Portals)
        {
            if (p.Guid == except || MathF.Abs(p.Pos.Z - z) > 2.5f)
                continue;
            var d = Vector2.Distance(new Vector2(p.Pos.X, p.Pos.Y), new Vector2(x, y)) - p.Radius;
            if (d < best)
            {
                best = d;
                which = p;
            }
        }

        return best;
    }

    /// <summary>The cell whose floor holds (x, y) nearest to z, within [z - below, z + above].</summary>
    public uint FindCell(float x, float y, float z, float below = 1.0f, float above = 0.5f, IEnumerable<uint>? only = null)
    {
        uint best = 0;
        var bestDz = float.MaxValue;
        foreach (var id in only ?? Cells.Keys)
        {
            if (!Bounds.TryGetValue(id, out var b) || x < b.Min.X - 0.05f || x > b.Max.X + 0.05f || y < b.Min.Y - 0.05f || y > b.Max.Y + 0.05f)
                continue;
            if (FloorZ(Cells[id], x, y, z, 0.02f) is not { } fz || fz < z - below || fz > z + above)
                continue;
            var dz = MathF.Abs(fz - z);
            if (dz < bestDz)
            {
                bestDz = dz;
                best = id;
            }
        }

        return best;
    }
}
