using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using RedoxExtensions.Nav;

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

/// <summary>A spawn spot: sightings of any names grouped within a few metres (MonsterRecorder.md §4.2).</summary>
public sealed class MobSpot
{
    public string Id { get; set; } = "";
    public int N { get; set; }
    public ushort Landblock { get; init; }
    public bool Indoor { get; init; }
    public List<MobSighting> Sightings { get; } = new();
    public double X { get; set; }
    public double Y { get; set; }
    public double Z { get; set; }
    public uint Cell { get; set; }
    public double Spread { get; set; }
    public string Kind { get; set; } = "unknown";
    public string Quality { get; set; } = "ok";
    public int Visits { get; set; }
    public DateTime First => Sightings.Min(s => s.Time);

    public CellPos Pos => new(Cell, X, Y, Z);
}

/// <summary>A spot id once given out, with where its spot last was.  Kept for good so an id is never reused.</summary>
public sealed record MobAnchor(string Id, ushort Landblock, int N, bool Indoor, double X, double Y, double Z);

public sealed class MobResult
{
    public List<MobSpot> Spots { get; } = new();
    public List<MobAnchor> Anchors { get; } = new();
    public List<ReportItem> Report { get; } = new();

    /// <summary>Sightings dropped by an ignore-list name rule.</summary>
    public int IgnoredSightings { get; set; }

    /// <summary>Names in this result that the previous file didn't have.</summary>
    public List<string> NewNames { get; } = new();

    /// <summary>The newest sighting behind the spots (UTC), the file's <c>generated</c>.</summary>
    public DateTime? Newest { get; set; }
}

/// <summary>
/// Groups monster sightings into spawn spots and says what each spot is (MonsterRecorder.md §4.2-4.5).  A pure function
/// of the sightings, the visits and the anchors (ids already given out), so a rebuild gives the same file.
/// </summary>
public static class MobSpots
{
    public const string Schema = "redox-navoverlay/monster-spawns/1";
    public const string AnchorSchema = "redox-observer/mobspot-anchors/1";

    // -------------------------------------------------------------------------------------------- loading

    public static List<MobSighting> Load(SqliteConnection db)
    {
        var list = new List<MobSighting>();
        using var c = db.CreateCommand();
        c.CommandText = "SELECT p.name, m.t, m.obj_id, m.wcid, m.name, m.species, m.level, m.cell, m.x, m.y, m.z, m.game_hour, " +
                        "m.still, m.source FROM mob_sighting m JOIN spool_progress p ON p.id = m.file_id " +
                        "ORDER BY m.t, p.name, m.obj_id";
        using var r = c.ExecuteReader();
        while (r.Read())
        {
            if (!uint.TryParse(r.GetString(7), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var cell))
                continue;
            var t = r.GetString(1);
            if (!DateTime.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time))
                continue;
            list.Add(new MobSighting(r.GetString(0), t, time, r.GetInt64(2), r.IsDBNull(3) ? null : r.GetInt64(3), r.GetString(4),
                r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : (int)r.GetInt64(6),
                new CellPos(cell, r.GetDouble(8), r.GetDouble(9), r.GetDouble(10)),
                r.IsDBNull(11) ? null : r.GetDouble(11), r.IsDBNull(12) ? null : r.GetInt64(12) != 0, r.GetString(13)));
        }

        return list;
    }

    /// <summary>Spool files with a session written by a recorder that records monsters: only their visits count.</summary>
    public static HashSet<string> MobRecorderFiles(SqliteConnection db)
    {
        var files = new HashSet<string>(StringComparer.Ordinal);
        using var c = db.CreateCommand();
        c.CommandText = "SELECT DISTINCT p.name, s.recorder FROM session s JOIN spool_progress p ON p.id = s.file_id WHERE s.recorder IS NOT NULL";
        using var r = c.ExecuteReader();
        while (r.Read())
            if (RecordsMobs(r.GetString(1)))
                files.Add(r.GetString(0));
        return files;
    }

    public static bool RecordsMobs(string recorder) =>
        Version.TryParse(recorder, out var v) && v >= Version.Parse(ObserverRules.MobRecorderVersion);

    /// <summary>The anchors file, or the ids of a published file when there is none.  Missing or bad = none.</summary>
    public static List<MobAnchor> LoadAnchors(string anchorsPath, string publishedPath)
    {
        var anchors = new Dictionary<string, MobAnchor>(StringComparer.Ordinal);
        foreach (var a in ReadAnchors(publishedPath, "spots")) anchors[a.Id] = a;
        foreach (var a in ReadAnchors(anchorsPath, "anchors")) anchors[a.Id] = a;
        return anchors.Values.OrderBy(a => a.Landblock).ThenBy(a => a.N).ToList();
    }

    /// <summary>The names a published file lists (for "first seen" in the report).</summary>
    public static HashSet<string> PublishedNames(string publishedPath)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (ParseFile(publishedPath)?["spots"] is not JsonArray spots) return names;
        foreach (var s in spots.OfType<JsonObject>())
            if (s["names"] is JsonArray ns)
                foreach (var n in ns.OfType<JsonObject>())
                    if (n["name"]?.GetValue<string>() is { } name)
                        names.Add(name);
        return names;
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

    // -------------------------------------------------------------------------------------------- analysis

    /// <param name="ignoreName">True for a monster name an ignore rule drops.</param>
    /// <param name="previousNames">Names in the previous file, for the "new names" report line; null = no line.</param>
    /// <param name="previousIds">Ids in the previous file, for the merged/split report lines; null = no lines.</param>
    public static MobResult Analyse(IReadOnlyList<MobSighting> sightings, IReadOnlyList<VisitInfo> visits, ISet<string> mobFiles,
                                    IReadOnlyList<MobAnchor> anchors, Func<string, bool>? ignoreName = null,
                                    ISet<string>? previousNames = null, ISet<string>? previousIds = null)
    {
        var result = new MobResult();
        var kept = new List<MobSighting>();
        foreach (var s in sightings)
        {
            if (ignoreName != null && ignoreName(s.Name)) result.IgnoredSightings++;
            else kept.Add(s);
        }

        var ordered = kept.OrderBy(s => s.Time).ThenBy(s => s.File, StringComparer.Ordinal).ThenBy(s => s.ObjId).ToList();
        var groups = new Dictionary<(ushort, bool), List<MobSpot>>();
        foreach (var s in ordered)
        {
            var key = (s.At.Landblock, s.At.IsIndoor);
            if (!groups.TryGetValue(key, out var list)) groups[key] = list = new List<MobSpot>();
            MobSpot? best = null;
            var bestD = double.MaxValue;
            foreach (var sp in list)
            {
                if (!ZClose(sp.Indoor, sp.Z, s.At.Z)) continue;
                var d = Dist(sp.X, sp.Y, s.At.X, s.At.Y);
                if (d <= ObserverRules.SpotRadius && d < bestD)
                {
                    best = sp;
                    bestD = d;
                }
            }

            if (best == null)
            {
                best = new MobSpot { Landblock = key.Item1, Indoor = key.Item2, X = s.At.X, Y = s.At.Y, Z = s.At.Z };
                list.Add(best);
            }

            best.Sightings.Add(s);
            var n = best.Sightings.Count;
            if (n <= 32 || (n & (n - 1)) == 0) Recompute(best);
        }

        foreach (var list in groups.Values)
        {
            foreach (var sp in list) Recompute(sp);
            Merge(list);
            Split(list);
        }

        var spots = groups.OrderBy(g => g.Key.Item1).ThenBy(g => g.Key.Item2).SelectMany(g => g.Value).ToList();
        var coverage = new Coverage(visits, mobFiles);
        foreach (var sp in spots)
            Describe(sp, coverage);

        AssignIds(spots, anchors, result);
        result.Spots.AddRange(spots.OrderBy(s => s.Id, StringComparer.Ordinal));
        if (result.Spots.Count > 0)
            result.Newest = result.Spots.SelectMany(s => s.Sightings).Max(s => s.Time);

        if (previousNames != null)
        {
            result.NewNames.AddRange(result.Spots.SelectMany(s => s.Sightings).Select(s => s.Name).Distinct(StringComparer.Ordinal)
                .Where(n => !previousNames.Contains(n)).OrderBy(n => n, StringComparer.Ordinal));
            if (result.NewNames.Count > 0)
                result.Report.Add(new ReportItem("mob-new-names", "monsters", $"{result.NewNames.Count} monster name(s) seen for the first time (observer mobs new)"));
        }

        if (previousIds != null)
            ReportMergesAndSplits(result, previousIds);
        return result;
    }

    private static bool ZClose(bool indoor, double a, double b) =>
        Math.Abs(a - b) <= (indoor ? ObserverRules.SpotIndoorZ : ObserverRules.SpotOutdoorZ);

    private static double Dist(double x1, double y1, double x2, double y2) => Math.Sqrt((x1 - x2) * (x1 - x2) + (y1 - y2) * (y1 - y2));

    /// <summary>The weighted median of x, y and z and the spread (weighted 80th percentile of the x/y distance).</summary>
    private static void Recompute(MobSpot sp)
    {
        sp.X = WeightedQuantile(sp.Sightings.Select(s => (s.At.X, s.Weight)), 0.5);
        sp.Y = WeightedQuantile(sp.Sightings.Select(s => (s.At.Y, s.Weight)), 0.5);
        sp.Z = WeightedQuantile(sp.Sightings.Select(s => (s.At.Z, s.Weight)), 0.5);
        sp.Spread = WeightedQuantile(sp.Sightings.Select(s => (Dist(s.At.X, s.At.Y, sp.X, sp.Y), s.Weight)), 0.8);
    }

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

    /// <summary>Spots closer than <see cref="ObserverRules.SpotMerge"/> become one; the one seen first keeps its place.</summary>
    private static void Merge(List<MobSpot> list)
    {
        while (true)
        {
            MobSpot? a = null, b = null;
            var bestD = double.MaxValue;
            for (var i = 0; i < list.Count; i++)
            for (var j = i + 1; j < list.Count; j++)
            {
                if (!ZClose(list[i].Indoor, list[i].Z, list[j].Z)) continue;
                var d = Dist(list[i].X, list[i].Y, list[j].X, list[j].Y);
                if (d < ObserverRules.SpotMerge && d < bestD)
                {
                    bestD = d;
                    a = list[i];
                    b = list[j];
                }
            }

            if (a == null || b == null) return;
            var (keep, gone) = a.First <= b.First ? (a, b) : (b, a);
            keep.Sightings.AddRange(gone.Sightings);
            keep.Sightings.Sort((x, y) => x.Time.CompareTo(y.Time));
            list.Remove(gone);
            Recompute(keep);
        }
    }

    /// <summary>A spot whose sightings form two groups of 2+ farther apart than <see cref="ObserverRules.SpotSplit"/>
    /// splits once; the larger group keeps the spot.</summary>
    private static void Split(List<MobSpot> list)
    {
        foreach (var sp in list.ToList())
        {
            if (sp.Sightings.Count < 4) continue;
            var far = sp.Sightings.OrderByDescending(s => Dist(s.At.X, s.At.Y, sp.X, sp.Y)).ThenBy(s => s.Time).First();
            var other = sp.Sightings.OrderByDescending(s => Dist(s.At.X, s.At.Y, far.At.X, far.At.Y)).ThenBy(s => s.Time).First();
            double ax = far.At.X, ay = far.At.Y, bx = other.At.X, by = other.At.Y;
            List<MobSighting> ga = new(), gb = new();
            for (var round = 0; round < 3; round++)
            {
                ga = sp.Sightings.Where(s => Dist(s.At.X, s.At.Y, ax, ay) <= Dist(s.At.X, s.At.Y, bx, by)).ToList();
                gb = sp.Sightings.Where(s => Dist(s.At.X, s.At.Y, ax, ay) > Dist(s.At.X, s.At.Y, bx, by)).ToList();
                if (ga.Count == 0 || gb.Count == 0) break;
                ax = WeightedQuantile(ga.Select(s => (s.At.X, s.Weight)), 0.5);
                ay = WeightedQuantile(ga.Select(s => (s.At.Y, s.Weight)), 0.5);
                bx = WeightedQuantile(gb.Select(s => (s.At.X, s.Weight)), 0.5);
                by = WeightedQuantile(gb.Select(s => (s.At.Y, s.Weight)), 0.5);
            }

            if (ga.Count < 2 || gb.Count < 2 || Dist(ax, ay, bx, by) <= ObserverRules.SpotSplit) continue;
            var firstInA = ga.Min(s => s.Time) <= gb.Min(s => s.Time);
            var (stay, leave) = ga.Count > gb.Count || (ga.Count == gb.Count && firstInA) ? (ga, gb) : (gb, ga);
            sp.Sightings.Clear();
            sp.Sightings.AddRange(stay);
            Recompute(sp);
            var split = new MobSpot { Landblock = sp.Landblock, Indoor = sp.Indoor };
            split.Sightings.AddRange(leave);
            Recompute(split);
            list.Add(split);
        }
    }

    /// <summary>Cell, quality, kind and visits.</summary>
    private static void Describe(MobSpot sp, Coverage coverage)
    {
        if (sp.Indoor)
        {
            var known = sp.Sightings.Where(s => !s.CellGuess).ToList();
            var from = known.Count > 0 ? known : sp.Sightings;
            sp.Cell = from.GroupBy(s => s.At.Landcell).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).First().Key;
        }
        else
        {
            sp.Cell = OutdoorCell(sp.Landblock, sp.X, sp.Y);
        }

        var real = sp.Sightings.Where(s => !s.Seed).ToList();
        var repeated = real.Count(s => Dist(s.At.X, s.At.Y, sp.X, sp.Y) <= ObserverRules.RepeatMeters) >= ObserverRules.FixedMinSightings;
        sp.Quality = real.Count == 0 ? "seed" : real.All(s => s.Still == false) && !repeated ? "moving" : "ok";

        var names = NameCounts(sp);
        var total = sp.Sightings.Count;
        if (total >= ObserverRules.FixedMinSightings && names[0].Count >= ObserverRules.FixedShare * total)
            sp.Kind = "fixed";
        else if (names.Count(n => n.Count >= ObserverRules.MixedShare * total) >= 2)
            sp.Kind = "mixed";
        else
            sp.Kind = "unknown";

        sp.Visits = coverage.Visits(sp);
    }

    public static uint OutdoorCell(ushort landblock, double x, double y)
    {
        var cx = (int)Math.Clamp(Math.Floor(x / 24), 0, 7);
        var cy = (int)Math.Clamp(Math.Floor(y / 24), 0, 7);
        return ((uint)landblock << 16) | (uint)(cx * 8 + cy + 1);
    }

    private static List<(string Name, int Count)> NameCounts(MobSpot sp) =>
        sp.Sightings.GroupBy(s => s.Name, StringComparer.Ordinal).Select(g => (g.Key, g.Count()))
            .OrderByDescending(n => n.Item2).ThenBy(n => n.Key, StringComparer.Ordinal).ToList();

    /// <summary>Keeps the id of the nearest anchor within <see cref="ObserverRules.SpotRadius"/>; new spots get the next
    /// number of their landblock, in the order they were first seen.</summary>
    private static void AssignIds(List<MobSpot> spots, IReadOnlyList<MobAnchor> anchors, MobResult result)
    {
        var pairs = new List<(double D, MobSpot Spot, MobAnchor Anchor)>();
        foreach (var sp in spots)
        foreach (var a in anchors)
        {
            if (a.Landblock != sp.Landblock || a.Indoor != sp.Indoor || !ZClose(sp.Indoor, a.Z, sp.Z)) continue;
            var d = Dist(a.X, a.Y, sp.X, sp.Y);
            if (d <= ObserverRules.SpotRadius) pairs.Add((d, sp, a));
        }

        var taken = new HashSet<string>(StringComparer.Ordinal);
        var done = new HashSet<MobSpot>();
        foreach (var (_, sp, a) in pairs.OrderBy(p => p.D).ThenBy(p => p.Anchor.N).ThenBy(p => p.Spot.First))
        {
            if (taken.Contains(a.Id) || done.Contains(sp)) continue;
            sp.Id = a.Id;
            sp.N = a.N;
            taken.Add(a.Id);
            done.Add(sp);
        }

        var next = anchors.GroupBy(a => a.Landblock).ToDictionary(g => g.Key, g => g.Max(a => a.N));
        foreach (var sp in spots.Where(s => !done.Contains(s)).OrderBy(s => s.First).ThenBy(s => s.Landblock).ThenBy(s => s.X).ThenBy(s => s.Y))
        {
            var n = (next.TryGetValue(sp.Landblock, out var m) ? m : 0) + 1;
            next[sp.Landblock] = n;
            sp.N = n;
            sp.Id = IdFor(sp.Landblock, n);
        }

        var all = anchors.ToDictionary(a => a.Id, StringComparer.Ordinal);
        foreach (var sp in spots)
            all[sp.Id] = new MobAnchor(sp.Id, sp.Landblock, sp.N, sp.Indoor, Math.Round(sp.X, 2), Math.Round(sp.Y, 2), Math.Round(sp.Z, 2));
        result.Anchors.AddRange(all.Values.OrderBy(a => a.Landblock).ThenBy(a => a.N));
    }

    private static void ReportMergesAndSplits(MobResult result, ISet<string> previousIds)
    {
        var now = result.Spots.ToDictionary(s => s.Id, StringComparer.Ordinal);
        foreach (var id in previousIds.Where(i => !now.ContainsKey(i)).OrderBy(i => i, StringComparer.Ordinal))
            result.Report.Add(new ReportItem("mobspot-merged", id, "spawn spot gone: merged into a nearby spot (or every sighting is ignored)"));
        foreach (var sp in result.Spots.Where(s => !previousIds.Contains(s.Id)))
        {
            var near = result.Spots.FirstOrDefault(o => o != sp && previousIds.Contains(o.Id) && o.Landblock == sp.Landblock
                                                       && o.Indoor == sp.Indoor && Dist(o.X, o.Y, sp.X, sp.Y) <= ObserverRules.SpotSplit * 1.5);
            if (near != null)
                result.Report.Add(new ReportItem("mobspot-split", sp.Id, $"new spawn spot {Dist(near.X, near.Y, sp.X, sp.Y):0.0} m from {near.Id} (a split, or a new spawn point next to it)"));
        }
    }

    /// <summary>Distinct spool files (sessions) whose player came near a spot (§4.5).</summary>
    private sealed class Coverage
    {
        private readonly Dictionary<(int, int), HashSet<string>> _squares = new();
        private readonly Dictionary<ushort, List<(string File, IReadOnlyList<uint> Cells)>> _indoor = new();

        public Coverage(IReadOnlyList<VisitInfo> visits, ISet<string> mobFiles)
        {
            foreach (var v in visits)
            {
                if (!mobFiles.Contains(v.File)) continue;
                if (v.Indoor)
                {
                    if (!_indoor.TryGetValue(v.Landblock, out var list)) _indoor[v.Landblock] = list = new();
                    list.Add((v.File, v.Cells));
                    continue;
                }

                foreach (var (gx, gy) in v.Grid)
                {
                    var key = (((v.Landblock >> 8) & 0xFF) * 8 + gx, (v.Landblock & 0xFF) * 8 + gy);
                    if (!_squares.TryGetValue(key, out var files)) _squares[key] = files = new(StringComparer.Ordinal);
                    files.Add(v.File);
                }
            }
        }

        public int Visits(MobSpot sp)
        {
            var files = new HashSet<string>(StringComparer.Ordinal);
            if (sp.Indoor)
            {
                if (!_indoor.TryGetValue(sp.Landblock, out var list)) return 0;
                var cells = sp.Sightings.Where(s => !s.CellGuess).Select(s => s.At.Landcell & 0xFFFF).Append(sp.Cell & 0xFFFF).Distinct().ToList();
                foreach (var (file, visited) in list)
                    if (visited.Any(c => cells.Any(sc => Math.Abs((int)(c & 0xFFFF) - (int)sc) <= ObserverRules.AbsentIndoorCellDistance)))
                        files.Add(file);
                return files.Count;
            }

            var gx = ((sp.Landblock >> 8) & 0xFF) * 192.0 + sp.X;
            var gy = (sp.Landblock & 0xFF) * 192.0 + sp.Y;
            var r = ObserverRules.SpotVisitMeters;
            for (var sx = (int)Math.Floor((gx - r) / 24); sx <= (int)Math.Floor((gx + r) / 24); sx++)
            for (var sy = (int)Math.Floor((gy - r) / 24); sy <= (int)Math.Floor((gy + r) / 24); sy++)
            {
                if (!_squares.TryGetValue((sx, sy), out var f)) continue;
                if (Dist((sx + 0.5) * 24, (sy + 0.5) * 24, gx, gy) <= r) files.UnionWith(f);
            }

            return files.Count;
        }
    }

    // -------------------------------------------------------------------------------------------- output

    public static int HourBucket(double hour) => Math.Clamp((int)Math.Floor(hour / 2), 0, ObserverRules.HourBuckets - 1);

    private static string Day(DateTime t) => t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>One spot as it goes in <c>spawns.observed.json</c> (MonsterRecorder.md §5).</summary>
    public static JsonObject SpotJson(MobSpot sp)
    {
        var nav = sp.Pos.ToNav();
        var total = sp.Sightings.Count;
        var names = new JsonArray();
        foreach (var g in sp.Sightings.GroupBy(s => s.Name, StringComparer.Ordinal)
                     .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal))
        {
            var n = new JsonObject
            {
                ["name"] = g.Key,
                ["wcid"] = new JsonArray(g.Where(s => s.Wcid != null).Select(s => s.Wcid!.Value).Distinct().Order().Select(w => (JsonNode)w).ToArray()),
            };
            var species = g.Where(s => s.Species != null).GroupBy(s => s.Species!, StringComparer.Ordinal)
                .OrderByDescending(x => x.Count()).ThenBy(x => x.Key, StringComparer.Ordinal).FirstOrDefault()?.Key;
            if (species != null) n["species"] = species;
            var levels = g.Where(s => s.Level is > 0).Select(s => s.Level!.Value).ToList();
            if (levels.Count > 0) n["level"] = new JsonArray(levels.Min(), levels.Max());
            n["count"] = g.Count();
            n["share"] = Math.Round((double)g.Count() / total, 2);
            n["lastSeen"] = Day(g.Max(s => s.Time));
            names.Add(n);
        }

        var real = sp.Sightings.Count(s => !s.Seed);
        var evidence = new JsonObject
        {
            ["sightings"] = total,
            ["days"] = sp.Sightings.Select(s => s.Date).Distinct().Count(),
            ["visits"] = sp.Visits,
        };
        if (sp.Visits > 0) evidence["rate"] = Math.Round((double)real / sp.Visits, 2);
        evidence["first"] = Day(sp.Sightings.Min(s => s.Time));
        evidence["last"] = Day(sp.Sightings.Max(s => s.Time));

        var hours = new int[ObserverRules.HourBuckets];
        foreach (var s in sp.Sightings)
            if (s.GameHour is { } h) hours[HourBucket(h)]++;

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
            ["hours"] = new JsonArray(hours.Select(h => (JsonNode)h).ToArray()),
        };
    }

    /// <summary>The whole file for the spots kept.</summary>
    public static JsonObject FileJson(IEnumerable<JsonObject> spots, DateTime? generated)
    {
        var array = new JsonArray();
        foreach (var s in spots.OrderBy(s => s["id"]!.GetValue<string>(), StringComparer.Ordinal))
            array.Add(s.DeepClone());
        return new JsonObject
        {
            ["schema"] = Schema,
            ["source"] = "observer",
            ["generated"] = generated?.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            ["spots"] = array,
        };
    }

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

    // -------------------------------------------------------------------------------------------- database

    /// <summary>Replaces <c>mob_spot</c>, <c>mob_spot_name</c> and <c>mob_spot_hours</c>.  A read-only connection is left alone.</summary>
    public static void Persist(SqliteConnection db, MobResult result)
    {
        try
        {
            using var tx = db.BeginTransaction();
            foreach (var t in new[] { "mob_spot", "mob_spot_name", "mob_spot_hours" })
                ObserverDb.Exec(db, $"DELETE FROM {t}", tx);
            long id = 1;
            foreach (var sp in result.Spots)
            {
                Exec(db, tx, "INSERT INTO mob_spot(id, stable_id, landblock, cell, x, y, z, spread, sightings, days, first_seen, last_seen, weight, kind, quality, visits) " +
                             "VALUES($i,$s,$lb,$c,$x,$y,$z,$sp,$n,$d,$f,$l,$w,$k,$q,$v)",
                    ("$i", id), ("$s", sp.Id), ("$lb", sp.Landblock.ToString("X4")), ("$c", sp.Indoor ? sp.Cell.ToString("X8") : null),
                    ("$x", sp.X), ("$y", sp.Y), ("$z", sp.Z), ("$sp", sp.Spread), ("$n", sp.Sightings.Count),
                    ("$d", sp.Sightings.Select(s => s.Date).Distinct().Count()), ("$f", sp.Sightings.Min(s => s.T)),
                    ("$l", sp.Sightings.Max(s => s.T)), ("$w", sp.Sightings.Sum(s => s.Weight)), ("$k", sp.Kind), ("$q", sp.Quality),
                    ("$v", sp.Visits));
                foreach (var g in sp.Sightings.GroupBy(s => s.Name, StringComparer.Ordinal))
                {
                    var levels = g.Where(s => s.Level is > 0).Select(s => s.Level!.Value).ToList();
                    Exec(db, tx, "INSERT INTO mob_spot_name(spot_id, name, wcids, sightings, first_seen, last_seen, level_min, level_max, species) " +
                                 "VALUES($i,$n,$w,$c,$f,$l,$lo,$hi,$sp)",
                        ("$i", id), ("$n", g.Key), ("$w", string.Join(",", g.Where(s => s.Wcid != null).Select(s => s.Wcid!.Value).Distinct().Order())),
                        ("$c", g.Count()), ("$f", g.Min(s => s.T)), ("$l", g.Max(s => s.T)),
                        ("$lo", levels.Count > 0 ? levels.Min() : null), ("$hi", levels.Count > 0 ? levels.Max() : null),
                        ("$sp", g.Select(s => s.Species).FirstOrDefault(s => s != null)));
                }

                foreach (var b in sp.Sightings.Where(s => s.GameHour != null).GroupBy(s => HourBucket(s.GameHour!.Value)))
                    Exec(db, tx, "INSERT INTO mob_spot_hours(spot_id, bucket, sightings) VALUES($i,$b,$n)", ("$i", id), ("$b", b.Key), ("$n", b.Count()));
                id++;
            }

            tx.Commit();
        }
        catch (SqliteException e) when (e.SqliteErrorCode == 8) // SQLITE_READONLY
        {
        }
    }

    private static void Exec(SqliteConnection db, SqliteTransaction tx, string sql, params (string, object?)[] ps)
    {
        using var c = db.CreateCommand();
        c.Transaction = tx;
        c.CommandText = sql;
        foreach (var (n, v) in ps) c.Parameters.AddWithValue(n, v ?? DBNull.Value);
        c.ExecuteNonQuery();
    }
}
