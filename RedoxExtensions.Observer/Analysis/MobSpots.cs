using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RedoxExtensions.Nav;
using RedoxExtensions.Observer.Publishing;

namespace RedoxExtensions.Observer.Analysis;

/// <summary>One <c>mob_sighting</c> row: where a monster was first seen.</summary>
public sealed record MobSighting(string File, string T, DateTime Time, long ObjId, long? Wcid, string Name, string? Species,
                                 int? Level, CellPos At, double? GameHour, bool? Still, string Source)
{
    public string Date => T.Length >= 10 ? T[..10] : T;

    /// <summary>Imported from a <c>mobsurvey.py</c> recording, not seen by the recorder.</summary>
    public bool Seed => Source != "spool";

    /// <summary>An imported indoor sighting carries the player's cell, not the monster's.</summary>
    public bool CellGuess => Seed && At.IsIndoor;

    public double Weight => Seed
        ? ObserverRules.WeightSeed
        : Still switch { true => ObserverRules.WeightStill, false => ObserverRules.WeightMoving, _ => ObserverRules.WeightUnknown };
}

/// <summary>A spot id once given out, with where its spot last was.  Kept for good so an id is never reused.</summary>
public sealed record MobAnchor(string Id, ushort Landblock, int N, bool Indoor, double X, double Y, double Z);

/// <summary>The rules and file formats of the monster spawn spots (MonsterRecorder.md §4, §5).  <see cref="MobSpotStore"/>
/// keeps the spots themselves.</summary>
public static class MobSpots
{
    public const string Schema = "redox-navoverlay/monster-spawns/1";
    public const string AnchorSchema = "redox-observer/mobspot-anchors/1";

    public static bool RecordsMobs(string recorder) =>
        Version.TryParse(recorder, out var v) && v >= Version.Parse(ObserverRules.MobRecorderVersion);

    /// <summary>The anchors file, or the ids of the published files when there is none.  Missing or bad = none.</summary>
    public static List<MobAnchor> LoadAnchors(string anchorsPath, IEnumerable<string> publishedPaths)
    {
        var anchors = new Dictionary<string, MobAnchor>(StringComparer.Ordinal);
        foreach (var path in publishedPaths)
            foreach (var a in ReadAnchors(path, "spots")) anchors[a.Id] = a;
        foreach (var a in ReadAnchors(anchorsPath, "anchors")) anchors[a.Id] = a;
        return anchors.Values.OrderBy(a => a.Landblock).ThenBy(a => a.N).ToList();
    }

    private static JsonObject? ParseFile(string path)
    {
        try { return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject : null; }
        catch (Exception e) when (e is JsonException or IOException or InvalidOperationException) { return null; }
    }

    private static IEnumerable<MobAnchor> ReadAnchors(string path, string key)
    {
        if (ParseFile(path)?[key] is not JsonArray items) yield break;
        foreach (var it in items.OfType<JsonObject>())
        {
            MobAnchor? a = null;
            try
            {
                var id = it["id"]!.GetValue<string>();
                if (!TryParseId(id, out var lb, out var n)) continue;
                if (key == "anchors")
                {
                    a = new MobAnchor(id, lb, n, it["indoor"]!.GetValue<bool>(), it["x"]!.GetValue<double>(), it["y"]!.GetValue<double>(),
                        it["z"]!.GetValue<double>());
                }
                else if (it["at"] is JsonObject at)
                {
                    a = new MobAnchor(id, lb, n, it["indoor"]?.GetValue<bool>() ?? false, at["x"]!.GetValue<double>(),
                        at["y"]!.GetValue<double>(), at["z"]!.GetValue<double>());
                }
            }
            catch (Exception e) when (e is InvalidOperationException or FormatException or NullReferenceException) { }

            if (a != null) yield return a;
        }
    }

    public static string IdFor(ushort landblock, int n) => $"obs-mobspot-{landblock:x4}-{n}";

    public static bool TryParseId(string id, out ushort landblock, out int n)
    {
        landblock = 0;
        n = 0;
        var parts = id.Split('-');
        return parts.Length == 4 && parts[0] == "obs" && parts[1] == "mobspot"
               && ushort.TryParse(parts[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out landblock)
               && int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out n) && n > 0;
    }

    // -------------------------------------------------------------------------------------------- rules

    public static bool ZClose(bool indoor, double a, double b) =>
        Math.Abs(a - b) <= (indoor ? ObserverRules.SpotIndoorZ : ObserverRules.SpotOutdoorZ);

    public static double Dist(double x1, double y1, double x2, double y2) => Math.Sqrt((x1 - x2) * (x1 - x2) + (y1 - y2) * (y1 - y2));

    public static double WeightedQuantile(IEnumerable<(double Value, double Weight)> items, double q)
    {
        var list = items.OrderBy(i => i.Value).ToList();
        if (list.Count == 0) return 0;
        var total = list.Sum(i => i.Weight);
        var cum = 0.0;
        foreach (var (value, weight) in list)
        {
            cum += weight;
            if (cum >= total * q - 1e-9) return value;
        }

        return list[^1].Value;
    }

    public static uint OutdoorCell(ushort landblock, double x, double y)
    {
        var cx = (int)Math.Clamp(Math.Floor(x / 24), 0, 7);
        var cy = (int)Math.Clamp(Math.Floor(y / 24), 0, 7);
        return ((uint)landblock << 16) | (uint)(cx * 8 + cy + 1);
    }

    public static int HourBucket(double hour) => Math.Clamp((int)Math.Floor(hour / 2), 0, ObserverRules.HourBuckets - 1);

    // -------------------------------------------------------------------------------------------- output

    private static string Day(DateTime t) => t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>One spot as it goes in its landblock's file (MonsterRecorder.md §5).</summary>
    public static JsonObject SpotJson(MobSpotState sp)
    {
        var nav = sp.Pos.ToNav();
        var names = new JsonArray();
        foreach (var (name, a) in sp.NamesByCount())
        {
            var n = new JsonObject
            {
                ["name"] = name,
                ["wcid"] = new JsonArray(a.Wcids.Select(w => (JsonNode)w).ToArray()),
            };
            if (a.TopSpecies is { } species) n["species"] = species;
            if (a.LevelMin is { } lo && a.LevelMax is { } hi) n["level"] = new JsonArray(lo, hi);
            n["count"] = a.Count;
            n["share"] = Math.Round((double)a.Count / sp.Total, 2);
            n["lastSeen"] = Day(a.Last);
            names.Add(n);
        }

        var evidence = new JsonObject { ["sightings"] = sp.Total, ["days"] = sp.Days.Count, ["visits"] = sp.Visits };
        if (sp.Visits > 0) evidence["rate"] = Math.Round((double)sp.Real / sp.Visits, 2);
        evidence["first"] = Day(sp.First);
        evidence["last"] = Day(sp.Last);

        return new JsonObject
        {
            ["id"] = sp.Id,
            ["at"] = new JsonObject
            {
                ["cell"] = sp.Cell.ToString("X8", CultureInfo.InvariantCulture),
                ["x"] = Math.Round(sp.X, 2),
                ["y"] = Math.Round(sp.Y, 2),
                ["z"] = Math.Round(sp.Z, 2),
            },
            ["nav"] = new JsonArray(Math.Round(nav.Ew, 4), Math.Round(nav.Ns, 4), Math.Round(nav.ZNav, 4)),
            ["indoor"] = sp.Indoor,
            ["spread"] = Math.Round(sp.Spread, 1),
            ["kind"] = sp.Kind,
            ["quality"] = sp.Quality,
            ["names"] = names,
            ["evidence"] = evidence,
            ["hours"] = new JsonArray(sp.Hours.Select(h => (JsonNode)h).ToArray()),
        };
    }

    private static string Stamp(DateTime t) => t.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>The file of one landblock: one spot per line, so a diff shows the spots that changed.</summary>
    public static string FileText(string landblock, IReadOnlyCollection<MobSpotState> spots)
    {
        var sb = new StringBuilder();
        sb.Append("{\n  \"schema\": \"").Append(Schema).Append("\",\n  \"source\": \"observer\",\n");
        sb.Append("  \"landblock\": \"").Append(landblock.ToLowerInvariant()).Append("\",\n");
        sb.Append("  \"generated\": \"").Append(Stamp(spots.Max(s => s.Last))).Append("\",\n  \"spots\": [");
        var first = true;
        foreach (var s in spots.OrderBy(s => s.Id, StringComparer.Ordinal))
        {
            sb.Append(first ? "\n    " : ",\n    ").Append(PublishJson.RenderLine(SpotJson(s)));
            first = false;
        }

        return sb.Append("\n  ]\n}\n").ToString();
    }

    /// <summary>All spots in one document, for the queries of `observer mobs`.</summary>
    public static JsonObject MergedJson(IReadOnlyCollection<MobSpotState> spots) => new()
    {
        ["schema"] = Schema,
        ["source"] = "observer",
        ["generated"] = spots.Count == 0 ? null : Stamp(spots.Max(s => s.Last)),
        ["spots"] = new JsonArray(spots.OrderBy(s => s.Id, StringComparer.Ordinal).Select(s => (JsonNode)SpotJson(s)).ToArray()),
    };

    public static JsonObject AnchorsJson(IEnumerable<MobAnchor> anchors)
    {
        var array = new JsonArray();
        foreach (var a in anchors)
            array.Add(new JsonObject
            {
                ["id"] = a.Id, ["indoor"] = a.Indoor, ["x"] = a.X, ["y"] = a.Y, ["z"] = a.Z,
            });
        return new JsonObject { ["schema"] = AnchorSchema, ["anchors"] = array };
    }
}
