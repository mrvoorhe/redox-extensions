using System.Globalization;
using System.Text.Json.Nodes;

namespace RedoxExtensions.Nav.Indoor;

public sealed record DungeonEntry(ushort Landblock, int Cells, int DungeonCells, double MinX, double MinY, double MaxX, double MaxY,
    double MinZ, double MaxZ)
{
    /// <summary>Does the world point fall in the box (world metres, with a margin)?</summary>
    public bool Contains(WorldPoint p, double margin = 2.0) =>
        p.X >= MinX - margin && p.X <= MaxX + margin && p.Y >= MinY - margin && p.Y <= MaxY + margin
        && (!p.HasZ || (p.Z >= MinZ - 5 && p.Z <= MaxZ + 5));
}

/// <summary>Every landblock with dungeon cells (EnvCells without SeenOutside) and the world box their cells span.
/// Built once per dats stamp by one walk over the cell dat, kept as dungeon-index.json in the local cache.</summary>
public sealed class DungeonIndex
{
    public const string FileName = "dungeon-index.json";
    private const double CellReach = 15.0;

    private readonly Dictionary<ushort, DungeonEntry> _entries;

    private DungeonIndex(Dictionary<ushort, DungeonEntry> entries, string stamp, long buildMs)
    {
        _entries = entries;
        Stamp = stamp;
        BuildMs = buildMs;
    }

    public string Stamp { get; }

    public long BuildMs { get; }

    public IReadOnlyCollection<DungeonEntry> Entries => _entries.Values;

    public bool IsDungeon(ushort landblock) => _entries.ContainsKey(landblock);

    public DungeonEntry? Get(ushort landblock) => _entries.TryGetValue(landblock, out var e) ? e : null;

    public IEnumerable<DungeonEntry> Containing(WorldPoint p) => _entries.Values.Where(e => e.Contains(p));

    public static string CacheDir(Func<string, string?> getEnv, string stamp)
    {
        var root = getEnv("REDOX_NAVDATA_CACHE");
        if (string.IsNullOrEmpty(root))
        {
            root = OperatingSystem.IsWindows()
                ? Path.Combine(getEnv("LOCALAPPDATA") ?? Path.GetTempPath(), "RedoxNav")
                : OperatingSystem.IsMacOS()
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Caches", "RedoxNav")
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "RedoxNav");
        }

        return Path.Combine(root, "indoor", stamp);
    }

    /// <summary>The cached index for these dats, built (and saved) when missing or when <paramref name="rebuild"/>.</summary>
    public static DungeonIndex Load(DatSource dats, string cacheDir, bool rebuild = false)
    {
        var path = Path.Combine(cacheDir, FileName);
        if (!rebuild && File.Exists(path))
        {
            try
            {
                var loaded = Read(File.ReadAllText(path));
                if (loaded.Stamp == dats.Stamp)
                    return loaded;
            }
            catch (Exception e) when (e is IOException or System.Text.Json.JsonException or InvalidOperationException or FormatException)
            {
            }
        }

        var built = Build(dats);
        Directory.CreateDirectory(cacheDir);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, built.ToJson().ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = false }));
        File.Move(tmp, path, true);
        return built;
    }

    public static DungeonIndex Build(DatSource dats)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var byLandblock = new Dictionary<ushort, List<uint>>();
        foreach (var entry in dats.Cell.EnumerateEntries())
        {
            var low = entry.ObjectId & 0xFFFF;
            if (low < 0x0100 || low > 0xFFFD)
                continue;
            var lb = (ushort)(entry.ObjectId >> 16);
            if (!byLandblock.TryGetValue(lb, out var list))
                byLandblock[lb] = list = new List<uint>();
            list.Add(entry.ObjectId);
        }

        var entries = new Dictionary<ushort, DungeonEntry>();
        foreach (var (lb, ids) in byLandblock)
        {
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            double minZ = double.MaxValue, maxZ = double.MinValue;
            var dungeon = 0;
            foreach (var id in ids)
            {
                if (ReadHeader(dats.Read(id)) is not { } h || (h.Flags & 0x01) != 0)
                    continue;
                dungeon++;
                double x = (lb >> 8) * WorldPoint.LandblockMeters + h.X, y = (lb & 0xFF) * WorldPoint.LandblockMeters + h.Y;
                minX = Math.Min(minX, x - CellReach); maxX = Math.Max(maxX, x + CellReach);
                minY = Math.Min(minY, y - CellReach); maxY = Math.Max(maxY, y + CellReach);
                minZ = Math.Min(minZ, h.Z - CellReach); maxZ = Math.Max(maxZ, h.Z + CellReach);
            }

            if (dungeon > 0)
                entries[lb] = new DungeonEntry(lb, ids.Count, dungeon, minX, minY, maxX, maxY, minZ, maxZ);
        }

        return new DungeonIndex(entries, dats.Stamp, clock.ElapsedMilliseconds);
    }

    /// <summary>An EnvCell's flags and origin (landblock-local), without its geometry.</summary>
    internal static (uint Flags, float X, float Y, float Z)? ReadHeader(byte[]? data)
    {
        if (data == null || data.Length < 16)
            return null;
        var flags = BitConverter.ToUInt32(data, 4);
        var numSurfaces = data[12];
        var at = 16 + numSurfaces * 2 + 4;
        if (data.Length < at + 12)
            return null;
        return (flags, BitConverter.ToSingle(data, at), BitConverter.ToSingle(data, at + 4), BitConverter.ToSingle(data, at + 8));
    }

    public JsonObject ToJson()
    {
        var list = new JsonArray();
        foreach (var e in _entries.Values.OrderBy(e => e.Landblock))
        {
            list.Add(new JsonArray(e.Landblock.ToString("X4"), e.Cells, e.DungeonCells, R(e.MinX), R(e.MinY), R(e.MaxX), R(e.MaxY), R(e.MinZ), R(e.MaxZ)));
        }

        return new JsonObject { ["schema"] = "redox-dungeon-index/1", ["stamp"] = Stamp, ["buildMs"] = BuildMs, ["dungeons"] = list };

        static double R(double v) => Math.Round(v, 1);
    }

    internal static DungeonIndex Read(string text)
    {
        var doc = JsonNode.Parse(text)!.AsObject();
        var entries = new Dictionary<ushort, DungeonEntry>();
        foreach (var n in doc["dungeons"]!.AsArray())
        {
            var a = n!.AsArray();
            var lb = ushort.Parse((string)a[0]!, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            entries[lb] = new DungeonEntry(lb, (int)a[1]!, (int)a[2]!, (double)a[3]!, (double)a[4]!, (double)a[5]!, (double)a[6]!,
                (double)a[7]!, (double)a[8]!);
        }

        return new DungeonIndex(entries, (string)doc["stamp"]!, (long?)doc["buildMs"] ?? 0);
    }
}
