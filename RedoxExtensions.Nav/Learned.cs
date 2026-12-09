using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RedoxExtensions.Nav;

/// <summary>A spot a stuck walk marked (Acquisition 9.4).  <c>Kind</c> is blocked, npc or door.</summary>
public sealed record LearnedSpot(CellPos At, double Radius, double Heading, IReadOnlyList<string> Near, string Kind);

/// <summary>A door the walker used or saw (Acquisition 9.4 doors.jsonl).  <c>Outcome</c> is used, notOpened or seen.
/// <c>Id</c> is the door object's id and <c>Doorway</c> the cells it stands between, when the walker knew them.</summary>
public sealed record LearnedDoor(CellPos At, string Name, string Outcome, uint? Id = null, (uint CellA, uint CellB)? Doorway = null);

/// <summary>A door read back from doors.jsonl: its id, name and the doorway it stands in.</summary>
public sealed record RememberedDoor(uint Id, string Name, ulong DoorwayKey, uint CellA, uint CellB);

/// <summary>Where the walker appends what it learned; may throw on IO failure (the walker turns that into a warning).</summary>
public interface ILearnedLog
{
    void Blocked(LearnedSpot spot);

    void Door(LearnedDoor door);

    /// <summary>The doors written so far that have an id and a doorway (<see cref="LearnedLayer.LoadDoors"/>); none by default.</summary>
    IReadOnlyList<RememberedDoor> LoadDoors(List<string> warnings) => Array.Empty<RememberedDoor>();
}

/// <summary>Appends to <c>navdata/learned/&lt;server&gt;/blocked.jsonl</c> and <c>doors.jsonl</c>, one JSON object per line.</summary>
public sealed class LearnedLog : ILearnedLog
{
    public const string BlockedFile = "blocked.jsonl";
    public const string DoorsFile = "doors.jsonl";

    private readonly string _dir;
    private readonly string? _navDataId;
    private readonly Func<DateTime> _now;

    public LearnedLog(string dir, string? navDataId, Func<DateTime>? nowUtc = null)
    {
        _dir = dir;
        _navDataId = navDataId;
        _now = nowUtc ?? (() => DateTime.UtcNow);
    }

    public string Dir => _dir;

    public void Blocked(LearnedSpot spot) => Append(BlockedFile, BlockedLine(spot, _now(), _navDataId));

    public void Door(LearnedDoor door) => Append(DoorsFile, DoorLine(door, _now(), _navDataId));

    public IReadOnlyList<RememberedDoor> LoadDoors(List<string> warnings) => LearnedLayer.LoadDoors(Path.Combine(_dir, DoorsFile), warnings);

    public static string BlockedLine(LearnedSpot spot, DateTime t, string? navDataId) => new JsonObject
    {
        ["t"] = Stamp(t),
        ["at"] = PosJson(spot.At),
        ["radius"] = Math.Round(spot.Radius, 2),
        ["heading"] = (int)Math.Round(((spot.Heading % 360) + 360) % 360) % 360,
        ["near"] = new JsonArray(spot.Near.Select(n => (JsonNode)JsonValue.Create(n)!).ToArray()),
        ["kind"] = spot.Kind,
        ["navDataId"] = navDataId,
    }.ToJsonString();

    public static string DoorLine(LearnedDoor door, DateTime t, string? navDataId)
    {
        var o = new JsonObject { ["t"] = Stamp(t) };
        if (door.Id is { } id)
            o["id"] = id.ToString("X8", CultureInfo.InvariantCulture);
        o["name"] = door.Name;
        o["at"] = PosJson(door.At);
        if (door.Doorway is { } w)
        {
            o["doorway"] = new JsonArray(JsonValue.Create(w.CellA.ToString("X8", CultureInfo.InvariantCulture)),
                JsonValue.Create(w.CellB.ToString("X8", CultureInfo.InvariantCulture)));
        }

        o["navDataId"] = navDataId;
        o["outcome"] = door.Outcome;
        return o.ToJsonString();
    }

    private static string Stamp(DateTime t) => t.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    private static JsonObject PosJson(CellPos p) => new()
    {
        ["cell"] = p.Landcell.ToString("X8", CultureInfo.InvariantCulture),
        ["x"] = Math.Round(p.X, 2),
        ["y"] = Math.Round(p.Y, 2),
        ["z"] = double.IsNaN(p.Z) ? 0.0 : Math.Round(p.Z, 2),
    };

    private void Append(string file, string line)
    {
        Directory.CreateDirectory(_dir);
        using var stream = new FileStream(Path.Combine(_dir, file), FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        stream.Write(bytes, 0, bytes.Length);
    }
}

/// <summary>
/// The learned layer's blocked spots (Acquisition 9.4): a spot seen 2 or more times within 1 m (on the same floor) is
/// one hard avoid area of kind <c>learned-stuck</c>; spots older than the age limit are dropped.
/// </summary>
public static class LearnedLayer
{
    public const string Kind = "learned-stuck";
    public const double DefaultMaxAgeDays = 30;
    public const int MinHits = 2;
    public const double ClusterMeters = 1.0;
    private const double FloorMeters = 2.5;

    private sealed record Sighting(CellPos Cell, WorldPoint At, double Radius, DateTime T);

    public static List<AvoidArea> LoadBlocked(string path, string layer, DateTime nowUtc, double maxAgeDays, List<string> warnings)
    {
        var areas = new List<AvoidArea>();
        if (!File.Exists(path))
            return areas;
        string[] lines;
        try
        {
            lines = File.ReadAllLines(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            warnings.Add($"{path}: unreadable: {e.Message}");
            return areas;
        }

        var oldest = nowUtc.ToUniversalTime().AddDays(-maxAgeDays);
        var spots = new List<Sighting>();
        for (var i = 0; i < lines.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i]))
                continue;
            try
            {
                var o = JsonNode.Parse(lines[i]) as JsonObject ?? throw new FormatException("not a JSON object");
                var stamp = NavOverlay.Str(o["t"]) ?? throw new FormatException("t missing");
                if (!DateTime.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t))
                    throw new FormatException($"t {stamp} is not a time");
                var cell = Cell(o["at"]);
                var radius = NavOverlay.Num(o["radius"]) ?? throw new FormatException("radius missing");
                if (radius <= 0)
                    throw new FormatException("radius must be positive");
                if (t < oldest)
                    continue;
                spots.Add(new Sighting(cell, cell.ToWorld(), radius, t));
            }
            catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException or OverflowException)
            {
                warnings.Add($"{path}:{i + 1}: skipped: {e.Message}");
            }
        }

        var used = new bool[spots.Count];
        for (var i = 0; i < spots.Count; i++)
        {
            if (used[i])
                continue;
            var group = new List<int> { i };
            for (var j = i + 1; j < spots.Count; j++)
                if (!used[j] && Same(spots[i], spots[j]))
                    group.Add(j);
            if (group.Count < MinHits)
                continue;
            foreach (var j in group)
                used[j] = true;

            var members = group.Select(j => spots[j]).ToList();
            var first = members[0].Cell;
            var x = members.Average(s => s.Cell.X);
            var y = members.Average(s => s.Cell.Y);
            var z = members.Average(s => s.Cell.Z);
            var cell = first with { X = x, Y = y, Z = z };
            var id = string.Create(CultureInfo.InvariantCulture, $"learned-{first.Landcell:X8}-{x:0.0}-{y:0.0}");
            areas.Add(new AvoidArea(id, Kind, cell.ToWorld(), members.Max(s => s.Radius), null, null, true, Array.Empty<string>(), layer)
            {
                Cell = cell, Hits = members.Count,
            });
        }

        return areas;
    }

    /// <summary>The doors in <c>doors.jsonl</c> that have an id and a doorway, the latest line per id winning.  Lines without
    /// a <c>doorway</c> (old lines, the Observer's door list) are skipped; unparseable lines add a warning.</summary>
    public static List<RememberedDoor> LoadDoors(string path, List<string> warnings)
    {
        var byId = new Dictionary<uint, RememberedDoor>();
        var order = new List<uint>();
        if (!File.Exists(path))
            return new List<RememberedDoor>();
        string[] lines;
        try
        {
            lines = File.ReadAllLines(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            warnings.Add($"{path}: unreadable: {e.Message}");
            return new List<RememberedDoor>();
        }

        for (var i = 0; i < lines.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i]))
                continue;
            try
            {
                if (JsonNode.Parse(lines[i]) is not JsonObject o || o["doorway"] is not JsonArray pair || pair.Count != 2)
                    continue;
                var id = Hex(o["id"]);
                var a = Hex(pair[0]);
                var b = Hex(pair[1]);
                if (id == null || a == null || b == null)
                    continue;
                if (!byId.ContainsKey(id.Value))
                    order.Add(id.Value);
                byId[id.Value] = new RememberedDoor(id.Value, NavOverlay.Str(o["name"]) ?? "Door", DoorwayRef.KeyOf(a.Value, b.Value), a.Value, b.Value);
            }
            catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException)
            {
                warnings.Add($"{path}:{i + 1}: skipped: {e.Message}");
            }
        }

        return order.Select(id => byId[id]).ToList();
    }

    /// <summary>Doorway key to door name, for <see cref="IndoorOptions.RememberedDoors"/> (a name per doorway: the latest door wins).</summary>
    public static Dictionary<ulong, string> DoorwayNames(IEnumerable<RememberedDoor> doors)
    {
        var map = new Dictionary<ulong, string>();
        foreach (var d in doors)
            map[d.DoorwayKey] = d.Name;
        return map;
    }

    private static uint? Hex(JsonNode? n)
    {
        if (n is JsonValue v && v.TryGetValue<long>(out var num))
            return num is >= 0 and <= uint.MaxValue ? (uint)num : null;
        var text = NavOverlay.Str(n);
        return text != null && uint.TryParse(text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? text[2..] : text, NumberStyles.HexNumber,
            CultureInfo.InvariantCulture, out var h) ? h : null;
    }

    private static bool Same(Sighting a, Sighting b) =>
        a.Cell.Landblock == b.Cell.Landblock && a.Cell.IsIndoor == b.Cell.IsIndoor
        && a.At.FlatDistanceTo(b.At) <= ClusterMeters && Math.Abs(a.Cell.Z - b.Cell.Z) <= FloorMeters;

    private static CellPos Cell(JsonNode? n)
    {
        if (n is not JsonObject o)
            throw new FormatException("at must be an object");
        var text = NavOverlay.Str(o["cell"]) ?? throw new FormatException("at needs a cell");
        if (!uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var c))
            throw new FormatException($"cell {text} is not hex");
        return new CellPos(c, NavOverlay.Num(o["x"]) ?? throw new FormatException("at needs x"),
            NavOverlay.Num(o["y"]) ?? throw new FormatException("at needs y"), NavOverlay.Num(o["z"]) ?? 0.0);
    }
}
