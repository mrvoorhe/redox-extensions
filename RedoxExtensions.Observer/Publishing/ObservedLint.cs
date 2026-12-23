using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RedoxExtensions.Observer.Publishing;

/// <summary>The checks <c>navoverlay.py lint</c> applies to the Observer's files, in C#: schema, kebab ids unique
/// across the whole layer (hand-written files included), Pos format, location type, confidence, evidence,
/// spawnGroup, plus the character-name check.</summary>
public static class ObservedLint
{
    private static readonly string[] AvoidKinds = { "npc", "server-object", "blocked", "learned-stuck", "portal-avoid-off" };
    private static readonly string[] Confidence = { "observed", "manual", "nav", "wiki", "retail" };
    private static readonly string[] LocationTypes = { "Town", "Dungeon", "Lifestone", "Bindstone", "Portal", "NPC", "Vendor", "Landmark" };
    private static readonly string[] MatchFields = { "guid", "type", "name", "name~", "near", "radius", "spell", "wcid", "all" };

    private static readonly Regex CellRx = new(@"\A[0-9A-F]{8}\z", RegexOptions.CultureInvariant);
    private static readonly Regex KebabRx = new(@"\A[a-z0-9][a-z0-9-]*\z", RegexOptions.CultureInvariant);
    private static readonly Regex SpawnGroupRx = new(@"\A[A-Za-z0-9][A-Za-z0-9-]*\z", RegexOptions.CultureInvariant);
    private static readonly Regex SchemaRx = new(@"\Aredox-navoverlay/([a-z-]+)/(\d+)\z", RegexOptions.CultureInvariant);
    private static readonly Regex DateRx = new(@"\A(\d{4}-\d{2}-\d{2})([T ][0-9:.]+(Z|[+-]\d{2}:?\d{2})?)?\z", RegexOptions.CultureInvariant);

    /// <param name="files">Observed files by path relative to the layer, as text.</param>
    /// <param name="otherIds">Ids already used by hand-written files of the layer (id to file).</param>
    /// <param name="names">Character names; none means the name check is skipped.</param>
    public static List<string> Lint(IReadOnlyDictionary<string, string> files, IReadOnlyDictionary<string, string> otherIds,
                                    IReadOnlyList<string> names)
    {
        var errs = new List<string>();
        var ids = new Dictionary<string, string>(otherIds, StringComparer.Ordinal);
        foreach (var (rel, text) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
            LintFile(rel, text, names, ids, errs);
        return errs;
    }

    /// <summary>One landblock's monster file.  Its spot ids carry the landblock, so they can't clash with another file's.</summary>
    public static List<string> LintMonsterFile(string rel, string text, IReadOnlyList<string> names)
    {
        var errs = new List<string>();
        LintFile(rel, text, names, new Dictionary<string, string>(StringComparer.Ordinal), errs);
        return errs;
    }

    public static string? NameHit(string text, IReadOnlyList<string> names) =>
        names.FirstOrDefault(n => text.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0);

    private static void LintFile(string rel, string text, IReadOnlyList<string> names, Dictionary<string, string> ids, List<string> errs)
    {
        var hit = NameHit(text, names);
        if (hit != null) errs.Add($"{rel}: contains a character name ({hit})");
        JsonNode? node;
        try { node = JsonNode.Parse(text); }
        catch (JsonException e)
        {
            errs.Add($"{rel}: not valid JSON ({e.Message})");
            return;
        }

        if (node is not JsonObject data)
        {
            errs.Add($"{rel}: top level must be an object");
            return;
        }

        if (rel.StartsWith("monsters/", StringComparison.Ordinal))
        {
            LintMonsters(rel, data, ids, errs);
            return;
        }

        var m = SchemaRx.Match(Str(data["schema"]) ?? "");
        var fileKind = rel.Contains("avoid") ? "avoid" : Path.GetFileName(rel).Split('.')[0];
        if (!m.Success || m.Groups[1].Value != fileKind)
        {
            errs.Add($"{rel}: schema must be redox-navoverlay/{fileKind}/1");
            return;
        }

        if (m.Groups[2].Value != "1")
        {
            errs.Add($"{rel}: schema major {m.Groups[2].Value} is not understood");
            return;
        }

        var key = fileKind == "avoid" ? "entries" : "ops";
        if (data[key] is not JsonArray items)
        {
            errs.Add($"{rel}: needs a {key} list");
            return;
        }

        for (var i = 0; i < items.Count; i++)
        {
            var where = $"{rel}[{i}]";
            if (items[i] is not JsonObject e)
            {
                errs.Add($"{where}: must be an object");
                continue;
            }

            var id = Str(e["id"]);
            if (id == null || !KebabRx.IsMatch(id))
                errs.Add($"{where}: id must be kebab-case");
            else if (ids.TryGetValue(id, out var other))
                errs.Add($"{where}: duplicate id {id} (also in {other})");
            else
                ids[id] = rel;

            CheckObservedFields(e, where, errs);
            if (fileKind == "avoid") CheckAvoid(e, where, errs);
            else CheckOp(e, fileKind, where, errs);
        }
    }

    private static readonly string[] SpotKinds = { "fixed", "mixed", "unknown" };
    private static readonly string[] SpotQualities = { "ok", "moving", "seed" };

    /// <summary><c>monsters/spawns/&lt;landblock&gt;.observed.json</c> (MonsterRecorder.md §5): schema, unique kebab ids, Pos, nav, names
    /// with counts, evidence, 8 hour buckets.</summary>
    private static void LintMonsters(string rel, JsonObject data, Dictionary<string, string> ids, List<string> errs)
    {
        if (Str(data["schema"]) != "redox-navoverlay/monster-spawns/1")
        {
            errs.Add($"{rel}: schema must be redox-navoverlay/monster-spawns/1");
            return;
        }

        if (data["spots"] is not JsonArray spots)
        {
            errs.Add($"{rel}: needs a spots list");
            return;
        }

        var landblock = Path.GetFileName(rel).Split('.')[0];
        if (Str(data["landblock"]) != landblock)
            errs.Add($"{rel}: landblock must be {landblock}, as the file name");
        for (var i = 0; i < spots.Count; i++)
        {
            var where = $"{rel}[{i}]";
            if (spots[i] is not JsonObject s)
            {
                errs.Add($"{where}: must be an object");
                continue;
            }

            var id = Str(s["id"]);
            if (id == null || !KebabRx.IsMatch(id) || !id.StartsWith($"obs-mobspot-{landblock}-", StringComparison.Ordinal))
                errs.Add($"{where}: id must be kebab-case obs-mobspot-<landblock>-<n>");
            else if (ids.TryGetValue(id, out var other))
                errs.Add($"{where}: duplicate id {id} (also in {other})");
            else
                ids[id] = rel;

            CheckPos(s["at"], where + ".at", errs);
            if (!(s["nav"] is JsonArray nav && nav.Count == 3 && nav.All(IsNum)))
                errs.Add($"{where}: nav must be [ew, ns, z]");
            if (Str(s["kind"]) is not { } kind || !SpotKinds.Contains(kind))
                errs.Add($"{where}: kind must be fixed, mixed or unknown");
            if (Str(s["quality"]) is not { } quality || !SpotQualities.Contains(quality))
                errs.Add($"{where}: quality must be ok, moving or seed");
            if (!(s["hours"] is JsonArray h && h.Count == 8 && h.All(IsNum)))
                errs.Add($"{where}: hours must be 8 numbers");
            if (s["names"] is not JsonArray names || names.Count == 0)
            {
                errs.Add($"{where}: needs a names list");
            }
            else
            {
                foreach (var n in names)
                    if (!(n is JsonObject no && Str(no["name"]) is { Length: > 0 } && IsNum(no["count"])))
                        errs.Add($"{where}: each name needs a name and a count");
            }

            CheckObservedFields(s, where, errs);
        }
    }

    private static string? Str(JsonNode? n) =>
        n is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    private static bool IsNum(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.Number;

    private static double Num(JsonNode? n) => n!.GetValue<double>();

    private static bool IsDate(JsonNode? n)
    {
        var s = Str(n);
        var m = s == null ? null : DateRx.Match(s);
        return m is { Success: true } && DateOnly.TryParseExact(m.Groups[1].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
    }

    public static bool IsOutdoor(string cell) => (Convert.ToUInt32(cell, 16) & 0xFFFF) < 0x100;

    private static bool CheckPos(JsonNode? p, string where, List<string> errs)
    {
        if (p is not JsonObject o)
        {
            errs.Add($"{where}: Pos must be an object");
            return false;
        }

        var cell = Str(o["cell"]);
        if (cell == null || !CellRx.IsMatch(cell))
        {
            errs.Add($"{where}: cell must be 8 upper-case hex digits");
            return false;
        }

        foreach (var k in new[] { "x", "y", "z" })
            if (!IsNum(o[k]))
            {
                errs.Add($"{where}: {k} must be a number");
                return false;
            }

        if (IsOutdoor(cell))
        {
            var x = Num(o["x"]);
            var y = Num(o["y"]);
            if (!(x >= 0 && x <= 192 && y >= 0 && y <= 192))
                errs.Add($"{where}: outdoor x/y must be in 0..192");
        }

        return true;
    }

    private static void CheckObservedFields(JsonObject e, string where, List<string> errs)
    {
        var ev = e["evidence"];
        if (ev != null)
        {
            if (ev is not JsonObject eo) errs.Add($"{where}: evidence must be an object");
            else
            {
                foreach (var k in new[] { "sightings", "days" })
                    if (eo[k] != null && !(IsNum(eo[k]) && Num(eo[k]) >= 0 && Num(eo[k]) == Math.Floor(Num(eo[k]))))
                        errs.Add($"{where}: evidence.{k} must be a non-negative integer");
                foreach (var k in new[] { "first", "last" })
                    if (eo[k] != null && !IsDate(eo[k]))
                        errs.Add($"{where}: evidence.{k} must be a date (YYYY-MM-DD)");
            }
        }

        if (e["added"] != null && !IsDate(e["added"])) errs.Add($"{where}: added must be a date (YYYY-MM-DD)");
        if (e["source"] != null && Str(e["source"]) == null) errs.Add($"{where}: source must be a string");
        var holders = new List<JsonObject> { e };
        foreach (var k in new[] { "entry", "set" })
            if (e[k] is JsonObject h) holders.Add(h);
        foreach (var h in holders)
        {
            if (h["spawnGroup"] != null && !(Str(h["spawnGroup"]) is { } g && SpawnGroupRx.IsMatch(g)))
                errs.Add($"{where}: spawnGroup must be an id like obs-portalgroup-da55-gate");
            if (h["tags"] != null && !(h["tags"] is JsonArray t && t.All(x => Str(x) is { Length: > 0 })))
                errs.Add($"{where}: tags must be a list of strings");
        }
    }

    private static void CheckAvoid(JsonObject e, string where, List<string> errs)
    {
        var kind = Str(e["kind"]);
        if (kind == null || !AvoidKinds.Contains(kind)) errs.Add($"{where}: unknown kind '{kind}'");
        var use = e["use"] == null ? "both" : Str(e["use"]);
        if (use is not ("filter" or "steer" or "both")) errs.Add($"{where}: use must be filter, steer or both");
        if (e["zRange"] != null)
        {
            var z = e["zRange"] as JsonArray;
            if (!(z is { Count: 2 } && IsNum(z[0]) && IsNum(z[1]) && Num(z[0]) <= Num(z[1])))
                errs.Add($"{where}: zRange must be [low, high]");
        }

        var shape = Str(e["shape"]);
        if (shape == "circle")
        {
            CheckPos(e["at"], where + ".at", errs);
            if (!(IsNum(e["radius"]) && Num(e["radius"]) > 0)) errs.Add($"{where}: radius must be a positive number");
        }
        else if (shape == "polygon")
        {
            var lb = Str(e["lb"]);
            if (lb == null || !Regex.IsMatch(lb, @"\A[0-9A-F]{4}\z")) errs.Add($"{where}: polygon needs lb as 4 hex digits");
            var ok = e["points"] is JsonArray pts && pts.Count is >= 3 and <= 32 &&
                     pts.All(p => p is JsonArray a && a.Count == 2 && IsNum(a[0]) && IsNum(a[1]));
            if (!ok) errs.Add($"{where}: polygon needs 3 to 32 [x, y] points");
        }
        else
        {
            errs.Add($"{where}: shape must be circle or polygon");
        }
    }

    private static void CheckMatch(JsonNode? mn, string where, List<string> errs)
    {
        if (mn is not JsonObject m || m.Count == 0)
        {
            errs.Add($"{where}: match must be a non-empty object");
            return;
        }

        foreach (var (k, _) in m)
            if (!MatchFields.Contains(k)) errs.Add($"{where}: unknown match field {k}");
        if (m["name~"] != null)
        {
            try { _ = new Regex(Str(m["name~"]) ?? "", RegexOptions.None, TimeSpan.FromSeconds(1)); }
            catch (ArgumentException) { errs.Add($"{where}: bad regex in name~"); }
        }

        if (m["near"] != null) CheckPos(m["near"], where + ".near", errs);
    }

    private static void CheckOp(JsonObject op, string kind, string where, List<string> errs)
    {
        var o = Str(op["op"]);
        if (o is not ("add" or "remove" or "override"))
        {
            errs.Add($"{where}: op must be add, remove or override");
            return;
        }

        if (o == "add")
        {
            if (op["entry"] is not JsonObject e)
            {
                errs.Add($"{where}: add needs an entry object");
            }
            else if (kind == "locations")
            {
                if (string.IsNullOrEmpty(Str(e["name"]))) errs.Add($"{where}: entry needs a name");
                var type = Str(e["type"]);
                if (type == null || !LocationTypes.Contains(type)) errs.Add($"{where}: entry type '{type}' is not valid");
                if (Str(e["cell"]) is { } cell)
                {
                    var p = new JsonObject
                    {
                        ["cell"] = cell,
                        ["x"] = e["x"]?.DeepClone() ?? 0,
                        ["y"] = e["y"]?.DeepClone() ?? 0,
                        ["z"] = e["z"]?.DeepClone() ?? 0,
                    };
                    CheckPos(p, where + ".entry", errs);
                }
                else errs.Add($"{where}: entry needs a cell");
            }

            var conf = Str(op["confidence"]);
            if (conf == null || !Confidence.Contains(conf))
                errs.Add($"{where}: confidence must be one of {string.Join("|", Confidence)}");
        }
        else
        {
            CheckMatch(op["match"], where + ".match", errs);
            if (o == "override" && op["set"] is not JsonObject) errs.Add($"{where}: override needs a set object");
        }
    }

    /// <summary>Ids of the layer's hand-written op and entry files (every json under common and the server layer
    /// except the Observer's own), for the duplicate-id check.</summary>
    public static Dictionary<string, string> HandWrittenIds(OverlayLayout layout)
    {
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (rel, root) in HandWrittenFiles(layout))
            foreach (var e in Entries(root))
                if (Str(e["id"]) is { } id && Str(e["op"]) != "disable")
                    ids.TryAdd(id, rel);
        return ids;
    }

    /// <summary>Parsed hand-written overlay files of the server and common layers, by path relative to navdata/overlay.</summary>
    public static IEnumerable<(string Rel, JsonObject Root)> HandWrittenFiles(OverlayLayout layout)
    {
        var observed = new HashSet<string>(OverlayLayout.ObservedFiles.Select(layout.FilePath), StringComparer.OrdinalIgnoreCase);
        var monsters = layout.FilePath("monsters") + Path.DirectorySeparatorChar; // the Observer's own, and big
        foreach (var (dir, name) in new[] { (layout.CommonDir, "common"), (layout.OverlayDir, layout.Server) })
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var f in Directory.EnumerateFiles(dir, "*.json", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.Ordinal))
            {
                if (observed.Contains(f) || f.StartsWith(monsters, StringComparison.OrdinalIgnoreCase)) continue;
                JsonObject? root;
                try { root = JsonNode.Parse(File.ReadAllText(f), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject; }
                catch (Exception e) when (e is JsonException or IOException) { continue; }
                if (root != null) yield return ($"{name}/{Path.GetRelativePath(dir, f).Replace('\\', '/')}", root);
            }
        }
    }

    public static IEnumerable<JsonObject> Entries(JsonObject root)
    {
        foreach (var key in new[] { "ops", "entries" })
        {
            if (root[key] is JsonArray a)
                foreach (var n in a)
                    if (n is JsonObject o) yield return o;
            if (root[key] is JsonObject sections)
                foreach (var (_, sec) in sections)
                    if (sec is JsonArray sa)
                        foreach (var n in sa)
                            if (n is JsonObject o) yield return o;
        }
    }
}
