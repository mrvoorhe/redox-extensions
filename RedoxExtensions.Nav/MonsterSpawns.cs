using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RedoxExtensions.Nav;

/// <summary>
/// Queries on the monster spawn spots (the mono repo's docs/design/MonsterRecorder.md §7).  They are one file per
/// landblock, <c>navdata/overlay/&lt;server&gt;/monsters/spawns/&lt;4 hex&gt;.observed.json</c>; without that folder, the old
/// single file <c>monsters/spawns.observed.json</c>.  One set of semantics for <c>rectl mobs</c> and <c>observer mobs</c>; the
/// reference implementation is the mono repo's <c>meta-tools/mobspawns.py</c>, and both run the shared fixture cases in
/// <c>RedoxExtensions.Tests/Fixtures/MonsterSpawns</c>.
/// </summary>
public static class MonsterSpawns
{
    /// <summary>The folder of per-landblock files, under a server's overlay dir.</summary>
    public const string RelativeDir = "monsters/spawns";

    /// <summary>The old single file, read when <see cref="RelativeDir"/> holds no files.</summary>
    public const string RelativePath = "monsters/spawns.observed.json";

    public const double MetersPerNav = 240.0;

    /// <summary>Indoors a route segment passes a spot only within this height difference (another floor otherwise).</summary>
    public const double IndoorRouteZ = 6.0;

    public const string Usage = """
        mobs where <name-regex>                          every spot where a matching name was seen, most sightings first
        mobs density <name-regex> [--radius 100] [--top 10]  areas with the most matching sightings, with rate per visit
        mobs near <ew> <ns> [--radius 100]               every spot around a nav point (rectl: or near --char <Char>)
        mobs along <route.nav|Meta> [--width 40]         spots within --width m of a route: per name, count and segments
        mobs avoid <name-regex> <route.nav|Meta> [--width 30]  route segments passing within --width m of a matching spot
        mobs missed <name-regex> <route.nav|Meta> [--width 40] [--max 300]  matching spots off the route but within --max m
        mobs names [--regex <re>]                        every monster name: spots, sightings, levels, species
        mobs stats                                       totals
        options: --min-count N --since YYYY-MM-DD --hours night|day|<a>-<b> --include-moving --indoor|--outdoor
                 --landblock <hex> --file <file|folder> --mono-root <dir> --server <name>
        Game hours run 0-16 (an AC day has 16 hours); night = 12-4, day = 4-12.  Names match as a case-insensitive regex.
        """;

    // ------------------------------------------------------------------------------------------------ model

    public sealed record SpotName(string Name, int Count, double Share, string LastSeen, IReadOnlyList<long> Wcid, string? Species, int[]? Level);

    public sealed record Spot(string Id, string Cell, double X, double Y, double Z, double Ew, double Ns, double NavZ, bool Indoor,
                              double Spread, string Kind, string Quality, IReadOnlyList<SpotName> Names, int Sightings, int Visits,
                              string First, string Last, int[] Hours)
    {
        public string Landblock => Cell.Length >= 4 ? Cell[..4] : Cell;
    }

    public sealed record SpawnFile(string? Generated, IReadOnlyList<Spot> Spots);

    public static SpawnFile Parse(JsonObject doc)
    {
        var spots = new List<Spot>();
        if (doc["spots"] is JsonArray array)
            foreach (var s in array.OfType<JsonObject>())
            {
                var at = s["at"] as JsonObject;
                var nav = s["nav"] as JsonArray;
                var ev = s["evidence"] as JsonObject;
                var names = new List<SpotName>();
                if (s["names"] is JsonArray ns)
                    foreach (var n in ns.OfType<JsonObject>())
                        names.Add(new SpotName(Str(n["name"]) ?? "", Int(n["count"]), Num(n["share"]), Str(n["lastSeen"]) ?? "",
                            n["wcid"] is JsonArray w ? w.Select(x => x!.GetValue<long>()).ToList() : new List<long>(),
                            Str(n["species"]), n["level"] is JsonArray l && l.Count == 2 ? new[] { Int(l[0]), Int(l[1]) } : null));
                var hours = s["hours"] is JsonArray h ? h.Select(Int).ToArray() : new int[8];
                spots.Add(new Spot(Str(s["id"]) ?? "", Str(at?["cell"]) ?? "00000000", Num(at?["x"]), Num(at?["y"]), Num(at?["z"]),
                    Num(nav?[0]), Num(nav?[1]), Num(nav?[2]), s["indoor"]?.GetValue<bool>() ?? false, Num(s["spread"]),
                    Str(s["kind"]) ?? "unknown", Str(s["quality"]) ?? "ok", names, Int(ev?["sightings"]), Int(ev?["visits"]),
                    Str(ev?["first"]) ?? "", Str(ev?["last"]) ?? "", hours));
            }

        return new SpawnFile(Str(doc["generated"]), spots);
    }

    /// <summary>The per-landblock files of a folder, by file name; none if there is no such folder.</summary>
    public static IReadOnlyList<string> SpawnFiles(string dir) =>
        Directory.Exists(dir)
            ? Directory.GetFiles(dir, "*.observed.json").OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal).ToList()
            : new List<string>();

    /// <summary>One spawn file, or a folder of them merged: spots by id, <c>generated</c> the newest of the files.</summary>
    public static SpawnFile Load(string path)
    {
        if (!Directory.Exists(path)) return LoadFile(path);
        var files = SpawnFiles(path).Select(LoadFile).ToList();
        return new SpawnFile(files.Select(f => f.Generated).Max(StringComparer.Ordinal),
            files.SelectMany(f => f.Spots).OrderBy(s => s.Id, StringComparer.Ordinal).ToList());
    }

    private static SpawnFile LoadFile(string path)
    {
        try
        {
            return Parse(JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new NavDataException($"{path}: not a JSON object"));
        }
        catch (JsonException e)
        {
            throw new NavDataException($"{path}: {e.Message}");
        }
    }

    private static string? Str(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    /// <summary>A number from parsed JSON or from a node built in memory (which holds an int, long or double).</summary>
    private static double Num(JsonNode? n)
    {
        if (n is not JsonValue v || v.GetValueKind() != JsonValueKind.Number) return 0;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l)) return l;
        return double.TryParse(v.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out d) ? d : 0;
    }

    private static int Int(JsonNode? n) => (int)Math.Round(Num(n));

    // ------------------------------------------------------------------------------------------------ options

    public sealed class Options
    {
        public string Command = "";
        public List<string> Positionals { get; } = new();
        public int MinCount = 1;
        public string? Since;
        public HashSet<int>? Hours;
        public bool IncludeMoving;
        public bool? Indoor;
        public string? Landblock;
        public double? Radius;
        public int Top = 10;
        public double? Width;
        public double Max = 300;
        public string? Char;
        public string? File;
        public string? MonoRoot;
        public string? Server;
        public string? NameRegex;
    }

    private static readonly HashSet<string> ValueOptions = new(StringComparer.Ordinal)
    {
        "--min-count", "--since", "--hours", "--landblock", "--radius", "--top", "--width", "--max", "--char", "--file",
        "--mono-root", "--server", "--regex",
    };

    /// <summary>Parses the arguments after <c>mobs</c>.  Throws <see cref="ArgumentException"/> on a bad one.</summary>
    public static Options ParseArgs(IReadOnlyList<string> args)
    {
        var o = new Options();
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            string? inline = null;
            if (a.StartsWith("--", StringComparison.Ordinal) && a.IndexOf('=') is var eq and > 2)
            {
                inline = a[(eq + 1)..];
                a = a[..eq];
            }

            if (a is "--json" or "--include-moving" or "--indoor" or "--outdoor")
            {
                if (a == "--include-moving") o.IncludeMoving = true;
                else if (a == "--indoor") o.Indoor = true;
                else if (a == "--outdoor") o.Indoor = false;
                continue;
            }

            if (ValueOptions.Contains(a))
            {
                string v;
                if (inline != null) v = inline;
                else if (i + 1 < args.Count) v = args[++i];
                else throw new ArgumentException($"{a} needs a value");
                switch (a)
                {
                    case "--min-count": o.MinCount = (int)Number(a, v); break;
                    case "--since":
                        if (!DateTime.TryParseExact(v, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                            throw new ArgumentException("--since needs a date YYYY-MM-DD");
                        o.Since = v;
                        break;
                    case "--hours": o.Hours = HourBuckets(v); break;
                    case "--landblock": o.Landblock = v.Trim().ToUpperInvariant().PadLeft(4, '0'); break;
                    case "--radius": o.Radius = Number(a, v); break;
                    case "--top": o.Top = (int)Number(a, v); break;
                    case "--width": o.Width = Number(a, v); break;
                    case "--max": o.Max = Number(a, v); break;
                    case "--char": o.Char = v; break;
                    case "--file": o.File = v; break;
                    case "--mono-root": o.MonoRoot = v; break;
                    case "--server": o.Server = v; break;
                    case "--regex": o.NameRegex = v; break;
                }

                continue;
            }

            if (a.StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"unknown option {a}");
            if (o.Command.Length == 0) o.Command = a.ToLowerInvariant();
            else o.Positionals.Add(a);
        }

        if (o.Command.Length == 0) throw new ArgumentException("no mobs command");
        return o;
    }

    private static double Number(string option, string v) =>
        double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d >= 0
            ? d
            : throw new ArgumentException($"{option}: '{v}' is not a non-negative number");

    /// <summary>The 2-hour buckets (0-7) of <c>night</c>, <c>day</c> or <c>a-b</c> (game hours 0-16, may wrap).</summary>
    public static HashSet<int> HourBuckets(string spec)
    {
        switch (spec.Trim().ToLowerInvariant())
        {
            case "night": return new HashSet<int> { 0, 1, 6, 7 };
            case "day": return new HashSet<int> { 2, 3, 4, 5 };
        }

        var parts = spec.Split('-');
        if (parts.Length != 2
            || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var a)
            || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var b)
            || a < 0 || a > 16 || b < 0 || b > 16)
            throw new ArgumentException("--hours needs night, day or <a>-<b> (game hours 0-16)");
        var set = new HashSet<int>();
        for (var k = 0; k < 8; k++)
        {
            double lo = 2 * k, hi = 2 * k + 2;
            var hit = a < b ? lo < b && hi > a : a > b ? hi > a || lo < b : true;
            if (hit) set.Add(k);
        }

        return set;
    }

    // ------------------------------------------------------------------------------------------------ routes

    public sealed record RouteSegment(string Label, int Route, int Index, double Ew1, double Ns1, double Z1, double Ew2, double Ns2, double Z2);

    public sealed record Route(string Name, IReadOnlyList<(double Ew, double Ns, double Z)> Points, bool Closed);

    /// <summary>Node types that are a place the character goes: point, use, talk, checkpoint, jump.</summary>
    private static readonly HashSet<int> PositionalNodes = new() { 0, 6, 7, 8, 9 };

    private static readonly Dictionary<int, int> ExtraLines = new() { [0] = 0, [2] = 1, [3] = 1, [4] = 1, [5] = 2, [6] = 6, [7] = 6, [8] = 0, [9] = 3 };

    /// <summary>Reads a VT nav file ("uTank2 NAV 1.2").</summary>
    public static Route ReadNav(string path)
    {
        var lines = File.ReadAllText(path, System.Text.Encoding.Latin1).Replace("\r\n", "\n").Split('\n');
        if (lines.Length < 3 || lines[0] != "uTank2 NAV 1.2") throw new NavDataException($"{path}: not a VT nav file");
        var type = int.Parse(lines[1], CultureInfo.InvariantCulture);
        var count = int.Parse(lines[2], CultureInfo.InvariantCulture);
        var p = 3;
        var points = new List<(double, double, double)>();
        for (var i = 0; i < count; i++)
        {
            var t = int.Parse(lines[p], CultureInfo.InvariantCulture);
            if (!ExtraLines.TryGetValue(t, out var extra)) throw new NavDataException($"{path}: unknown node type {t} at line {p + 1}");
            if (PositionalNodes.Contains(t))
                points.Add((D(lines[p + 1]), D(lines[p + 2]), D(lines[p + 3])));
            p += 5 + extra;
        }

        return new Route(Path.GetFileNameWithoutExtension(path), points, type == 1);

        static double D(string s) => double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    /// <summary>A .nav file, or the navs a meta embeds: every .nav in <c>metas/builders/&lt;Meta&gt;/</c> plus navs its
    /// builder names that live in another builder's folder (as navedit.py finds them).</summary>
    public static List<string> ResolveRoute(string arg, string? monoRoot)
    {
        if (File.Exists(arg)) return new List<string> { Path.GetFullPath(arg) };
        if (string.IsNullOrEmpty(monoRoot)) throw new NavDataException($"no file {arg}, and no mono repo root to look for a meta of that name");
        var builders = Path.Combine(monoRoot, "metas", "builders");
        var dir = Path.Combine(builders, arg);
        if (!Directory.Exists(dir)) throw new NavDataException($"no file {arg} and no meta {arg} in metas/builders");
        var navs = Directory.GetFiles(dir, "*.nav").OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase).ToList();
        var local = new HashSet<string>(navs.Select(Path.GetFileNameWithoutExtension)!, StringComparer.Ordinal);
        var builder = Path.Combine(dir, arg + ".py");
        if (File.Exists(builder))
        {
            var named = Regex.Matches(File.ReadAllText(builder, System.Text.Encoding.Latin1), @"['""]([\w.-]+)\.nav['""]")
                .Select(m => m.Groups[1].Value).Distinct().Order(StringComparer.Ordinal);
            foreach (var name in named)
            {
                if (local.Contains(name)) continue;
                foreach (var other in Directory.GetDirectories(builders).OrderBy(d => Path.GetFileName(d), StringComparer.Ordinal))
                {
                    var f = Path.Combine(other, name + ".nav");
                    if (Path.GetFileName(other) != arg && File.Exists(f))
                    {
                        navs.Add(f);
                        break;
                    }
                }
            }
        }

        if (navs.Count == 0) throw new NavDataException($"meta {arg} has no .nav files");
        return navs;
    }

    public static List<RouteSegment> Segments(IReadOnlyList<Route> routes)
    {
        var segs = new List<RouteSegment>();
        for (var r = 0; r < routes.Count; r++)
        {
            var pts = routes[r].Points;
            var n = routes[r].Closed && pts.Count > 2 ? pts.Count : pts.Count - 1;
            for (var i = 0; i < n; i++)
            {
                var a = pts[i];
                var b = pts[(i + 1) % pts.Count];
                segs.Add(new RouteSegment($"{routes[r].Name}#{i}", r, i, a.Ew, a.Ns, a.Z, b.Ew, b.Ns, b.Z));
            }

            if (pts.Count == 1)
                segs.Add(new RouteSegment($"{routes[r].Name}#0", r, 0, pts[0].Ew, pts[0].Ns, pts[0].Z, pts[0].Ew, pts[0].Ns, pts[0].Z));
        }

        return segs;
    }

    /// <summary>Metres from a spot to a segment, or null when an indoor spot is on another floor than the segment there.</summary>
    public static double? SegmentDistance(Spot s, RouteSegment g)
    {
        double dx = g.Ew2 - g.Ew1, dy = g.Ns2 - g.Ns1;
        var len = dx * dx + dy * dy;
        var t = len == 0 ? 0 : Math.Clamp(((s.Ew - g.Ew1) * dx + (s.Ns - g.Ns1) * dy) / len, 0, 1);
        var px = g.Ew1 + t * dx;
        var py = g.Ns1 + t * dy;
        if (s.Indoor)
        {
            var z = (g.Z1 + t * (g.Z2 - g.Z1)) * MetersPerNav;
            if (Math.Abs(z - s.NavZ * MetersPerNav) > IndoorRouteZ) return null;
        }

        return Math.Sqrt((s.Ew - px) * (s.Ew - px) + (s.Ns - py) * (s.Ns - py)) * MetersPerNav;
    }

    // ------------------------------------------------------------------------------------------------ queries

    /// <summary>A spot that passes the spot-level filters.</summary>
    private static bool Keep(Spot s, Options o)
    {
        if (!o.IncludeMoving && s.Quality == "moving") return false;
        if (o.Indoor is { } indoor && s.Indoor != indoor) return false;
        if (o.Landblock != null && !string.Equals(s.Landblock, o.Landblock, StringComparison.OrdinalIgnoreCase)) return false;
        if (o.Hours != null && o.Hours.Sum(b => b < s.Hours.Length ? s.Hours[b] : 0) == 0) return false;
        return true;
    }

    private static Regex NameRx(string pattern)
    {
        try { return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)); }
        catch (ArgumentException) { throw new ArgumentException($"bad name regex: {pattern}"); }
    }

    /// <summary>The names of a spot that match (regex null = all) and are recent enough.</summary>
    private static List<SpotName> Matching(Spot s, Regex? rx, Options o) =>
        s.Names.Where(n => (rx == null || rx.IsMatch(n.Name)) && (o.Since == null || string.CompareOrdinal(n.LastSeen, o.Since) >= 0)).ToList();

    /// <summary>Spots with matching names, at least --min-count matching sightings, with those names.</summary>
    private static List<(Spot Spot, List<SpotName> Names, int Count)> Matches(SpawnFile f, Regex? rx, Options o)
    {
        var list = new List<(Spot, List<SpotName>, int)>();
        foreach (var s in f.Spots)
        {
            if (!Keep(s, o)) continue;
            var names = Matching(s, rx, o);
            var count = names.Sum(n => n.Count);
            if (names.Count == 0 || count < o.MinCount) continue;
            list.Add((s, names, count));
        }

        return list;
    }

    private static double R(double v, int d) => Math.Round(v, d, MidpointRounding.AwayFromZero);

    private static JsonArray Nav(Spot s) => new(R(s.Ew, 4), R(s.Ns, 4), R(s.NavZ, 4));

    private static JsonArray NameList(IEnumerable<SpotName> names, bool full) =>
        new(names.Select(n => (JsonNode)(full
            ? new JsonObject { ["name"] = n.Name, ["count"] = n.Count, ["share"] = n.Share, ["lastSeen"] = n.LastSeen }
            : new JsonObject { ["name"] = n.Name, ["count"] = n.Count })).ToArray());

    private static double Dist(Spot a, double ew, double ns) => Math.Sqrt((a.Ew - ew) * (a.Ew - ew) + (a.Ns - ns) * (a.Ns - ns)) * MetersPerNav;

    /// <summary>Runs one query.  <paramref name="charPosition"/> resolves <c>near --char</c> (null = not offered).</summary>
    public static JsonObject Query(SpawnFile f, Options o, Func<string, IReadOnlyList<string>> routeFiles,
                                   Func<string, (double Ew, double Ns)>? charPosition = null)
    {
        var p = o.Positionals;
        switch (o.Command)
        {
            case "where":
            {
                Need(p, 1, "where <name-regex>");
                var rx = NameRx(p[0]);
                var spots = Matches(f, rx, o).OrderByDescending(m => m.Count).ThenBy(m => m.Spot.Id, StringComparer.Ordinal).ToList();
                return new JsonObject
                {
                    ["command"] = "where", ["regex"] = p[0], ["count"] = spots.Sum(m => m.Count),
                    ["spots"] = new JsonArray(spots.Select(m => (JsonNode)new JsonObject
                    {
                        ["id"] = m.Spot.Id, ["nav"] = Nav(m.Spot), ["landblock"] = m.Spot.Landblock, ["indoor"] = m.Spot.Indoor,
                        ["cell"] = m.Spot.Cell, ["kind"] = m.Spot.Kind, ["quality"] = m.Spot.Quality, ["count"] = m.Count,
                        ["lastSeen"] = m.Names.Max(n => n.LastSeen), ["names"] = NameList(m.Names, true),
                    }).ToArray()),
                };
            }

            case "density":
            {
                Need(p, 1, "density <name-regex>");
                var radius = o.Radius ?? 100;
                var todo = Matches(f, NameRx(p[0]), o).OrderByDescending(m => m.Count).ThenBy(m => m.Spot.Id, StringComparer.Ordinal).ToList();
                var areas = new List<JsonObject>();
                var used = new HashSet<string>(StringComparer.Ordinal);
                foreach (var seed in todo)
                {
                    if (used.Contains(seed.Spot.Id)) continue;
                    var members = todo.Where(m => !used.Contains(m.Spot.Id) && m.Spot.Indoor == seed.Spot.Indoor
                                                  && (!seed.Spot.Indoor || m.Spot.Landblock == seed.Spot.Landblock)
                                                  && Dist(m.Spot, seed.Spot.Ew, seed.Spot.Ns) <= radius).ToList();
                    foreach (var m in members) used.Add(m.Spot.Id);
                    var count = members.Sum(m => m.Count);
                    var visited = members.Where(m => m.Spot.Visits > 0).ToList();
                    areas.Add(new JsonObject
                    {
                        ["nav"] = new JsonArray(R(members.Sum(m => m.Spot.Ew * m.Count) / count, 4), R(members.Sum(m => m.Spot.Ns * m.Count) / count, 4)),
                        ["landblock"] = seed.Spot.Landblock, ["indoor"] = seed.Spot.Indoor, ["count"] = count, ["spots"] = members.Count,
                        ["visits"] = members.Max(m => m.Spot.Visits),
                        ["rate"] = visited.Count == 0 ? null : R(visited.Sum(m => (double)m.Count / m.Spot.Visits), 2),
                        ["ids"] = new JsonArray(members.Select(m => (JsonNode)m.Spot.Id).ToArray()),
                    });
                }

                var top = areas.OrderByDescending(a => a["count"]!.GetValue<int>()).Take(o.Top).ToList();
                return new JsonObject
                {
                    ["command"] = "density", ["regex"] = p[0], ["radius"] = radius,
                    ["areas"] = new JsonArray(top.Select(a => (JsonNode)a).ToArray()),
                };
            }

            case "near":
            {
                double ew, ns;
                if (o.Char != null)
                {
                    if (charPosition == null) throw new ArgumentException("near --char needs a game client (use rectl mobs)");
                    (ew, ns) = charPosition(o.Char);
                }
                else
                {
                    Need(p, 2, "near <ew> <ns>");
                    ew = double.Parse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture);
                    ns = double.Parse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture);
                }

                var radius = o.Radius ?? 100;
                var spots = f.Spots.Where(s => Keep(s, o) && (o.Since == null || string.CompareOrdinal(s.Last, o.Since) >= 0)
                                                && s.Sightings >= o.MinCount && Dist(s, ew, ns) <= radius)
                    .OrderBy(s => Dist(s, ew, ns)).ThenBy(s => s.Id, StringComparer.Ordinal).ToList();
                return new JsonObject
                {
                    ["command"] = "near", ["at"] = new JsonArray(R(ew, 4), R(ns, 4)), ["radius"] = radius,
                    ["spots"] = new JsonArray(spots.Select(s => (JsonNode)new JsonObject
                    {
                        ["id"] = s.Id, ["nav"] = Nav(s), ["distance"] = R(Dist(s, ew, ns), 1), ["indoor"] = s.Indoor, ["kind"] = s.Kind,
                        ["quality"] = s.Quality, ["count"] = s.Sightings, ["names"] = NameList(s.Names, true),
                    }).ToArray()),
                };
            }

            case "along":
            {
                Need(p, 1, "along <route.nav|Meta>");
                var width = o.Width ?? 40;
                var (routes, segs) = LoadRoutes(p[0], routeFiles);
                var rx = o.NameRegex == null ? null : NameRx(o.NameRegex);
                var hits = new List<(Spot Spot, List<SpotName> Names, double D, RouteSegment Seg)>();
                foreach (var m in Matches(f, rx, o))
                    if (Nearest(m.Spot, segs) is { } near && near.D <= width)
                        hits.Add((m.Spot, m.Names, near.D, near.Seg));
                var names = hits.SelectMany(h => h.Names.Select(n => (n, h))).GroupBy(x => x.n.Name, StringComparer.Ordinal)
                    .Select(g => new
                    {
                        Name = g.Key, Count = g.Sum(x => x.n.Count), Spots = g.Count(),
                        Segs = g.Select(x => x.h.Seg).Distinct().OrderBy(s => s.Route).ThenBy(s => s.Index).Select(s => s.Label).ToList(),
                    })
                    .OrderByDescending(x => x.Count).ThenBy(x => x.Name, StringComparer.Ordinal).ToList();
                return new JsonObject
                {
                    ["command"] = "along", ["width"] = width, ["routes"] = new JsonArray(routes.Select(r => (JsonNode)r.Name).ToArray()),
                    ["segments"] = segs.Count,
                    ["names"] = new JsonArray(names.Select(n => (JsonNode)new JsonObject
                    {
                        ["name"] = n.Name, ["count"] = n.Count, ["spots"] = n.Spots,
                        ["segments"] = new JsonArray(n.Segs.Select(s => (JsonNode)s).ToArray()),
                    }).ToArray()),
                    ["spots"] = new JsonArray(hits.OrderBy(h => h.Seg.Route).ThenBy(h => h.Seg.Index).ThenBy(h => h.D)
                        .ThenBy(h => h.Spot.Id, StringComparer.Ordinal).Select(h => (JsonNode)new JsonObject
                        {
                            ["id"] = h.Spot.Id, ["distance"] = R(h.D, 1), ["segment"] = h.Seg.Label, ["nav"] = Nav(h.Spot),
                            ["names"] = NameList(h.Names, false),
                        }).ToArray()),
                };
            }

            case "avoid":
            {
                Need(p, 2, "avoid <name-regex> <route.nav|Meta>");
                var width = o.Width ?? 30;
                var (_, segs) = LoadRoutes(p[1], routeFiles);
                var matches = Matches(f, NameRx(p[0]), o);
                var result = new JsonArray();
                foreach (var g in segs)
                {
                    var close = matches.Select(m => (m, D: SegmentDistance(m.Spot, g))).Where(x => x.D is { } d && d <= width)
                        .OrderBy(x => x.D).ThenBy(x => x.m.Spot.Id, StringComparer.Ordinal).ToList();
                    if (close.Count == 0) continue;
                    result.Add(new JsonObject
                    {
                        ["segment"] = g.Label, ["from"] = new JsonArray(R(g.Ew1, 4), R(g.Ns1, 4)), ["to"] = new JsonArray(R(g.Ew2, 4), R(g.Ns2, 4)),
                        ["spots"] = new JsonArray(close.Select(x => (JsonNode)new JsonObject
                        {
                            ["id"] = x.m.Spot.Id, ["distance"] = R(x.D!.Value, 1), ["count"] = x.m.Count, ["names"] = NameList(x.m.Names, false),
                        }).ToArray()),
                    });
                }

                return new JsonObject { ["command"] = "avoid", ["regex"] = p[0], ["width"] = width, ["segments"] = result };
            }

            case "missed":
            {
                Need(p, 2, "missed <name-regex> <route.nav|Meta>");
                var width = o.Width ?? 40;
                var (_, segs) = LoadRoutes(p[1], routeFiles);
                var hits = new List<(Spot Spot, List<SpotName> Names, int Count, double D, RouteSegment Seg)>();
                foreach (var m in Matches(f, NameRx(p[0]), o))
                {
                    // On the route = within --width on the same floor.  The distance is flat: a spot right above or
                    // below the route on another floor is a short detour by the stairs.
                    if (Nearest(m.Spot, segs) is { } floor && floor.D <= width) continue;
                    if (NearestAny(m.Spot, segs) is not { } near || near.D > o.Max) continue;
                    hits.Add((m.Spot, m.Names, m.Count, near.D, near.Seg));
                }

                return new JsonObject
                {
                    ["command"] = "missed", ["regex"] = p[0], ["width"] = width, ["max"] = o.Max,
                    ["spots"] = new JsonArray(hits.OrderBy(h => h.D).ThenBy(h => h.Spot.Id, StringComparer.Ordinal).Select(h => (JsonNode)new JsonObject
                    {
                        ["id"] = h.Spot.Id, ["nav"] = Nav(h.Spot), ["distance"] = R(h.D, 1), ["segment"] = h.Seg.Label, ["count"] = h.Count,
                        ["names"] = NameList(h.Names, false),
                    }).ToArray()),
                };
            }

            case "names":
            {
                var rx = o.NameRegex == null ? null : NameRx(o.NameRegex);
                var rows = Matches(f, rx, o).SelectMany(m => m.Names.Select(n => (n, m.Spot))).GroupBy(x => x.n.Name, StringComparer.Ordinal)
                    .Select(g =>
                    {
                        var levels = g.Where(x => x.n.Level != null).SelectMany(x => x.n.Level!).ToList();
                        return new
                        {
                            Name = g.Key, Spots = g.Count(), Sightings = g.Sum(x => x.n.Count),
                            Level = levels.Count == 0 ? null : new JsonArray(levels.Min(), levels.Max()),
                            Species = g.Where(x => x.n.Species != null).Select(x => x.n.Species!).Distinct().Order(StringComparer.Ordinal).ToList(),
                        };
                    })
                    .OrderByDescending(x => x.Sightings).ThenBy(x => x.Name, StringComparer.Ordinal).ToList();
                return new JsonObject
                {
                    ["command"] = "names",
                    ["names"] = new JsonArray(rows.Select(x => (JsonNode)new JsonObject
                    {
                        ["name"] = x.Name, ["spots"] = x.Spots, ["sightings"] = x.Sightings, ["level"] = x.Level,
                        ["species"] = new JsonArray(x.Species.Select(s => (JsonNode)s).ToArray()),
                    }).ToArray()),
                };
            }

            case "stats":
                return new JsonObject
                {
                    ["command"] = "stats", ["spots"] = f.Spots.Count,
                    ["names"] = f.Spots.SelectMany(s => s.Names).Select(n => n.Name).Distinct(StringComparer.Ordinal).Count(),
                    ["sightings"] = f.Spots.Sum(s => s.Sightings), ["generated"] = f.Generated,
                    ["quality"] = new JsonObject
                    {
                        ["ok"] = f.Spots.Count(s => s.Quality == "ok"), ["moving"] = f.Spots.Count(s => s.Quality == "moving"),
                        ["seed"] = f.Spots.Count(s => s.Quality == "seed"),
                    },
                    ["indoor"] = f.Spots.Count(s => s.Indoor),
                };

            default:
                throw new ArgumentException($"unknown mobs command '{o.Command}'");
        }
    }

    private static void Need(List<string> p, int n, string usage)
    {
        if (p.Count != n) throw new ArgumentException($"usage: mobs {usage}");
    }

    private static (List<Route> Routes, List<RouteSegment> Segs) LoadRoutes(string arg, Func<string, IReadOnlyList<string>> routeFiles)
    {
        var routes = routeFiles(arg).Select(ReadNav).ToList();
        var segs = Segments(routes);
        if (segs.Count == 0) throw new NavDataException($"{arg}: no route points");
        return (routes, segs);
    }

    /// <summary>The nearest segment on the spot's floor.</summary>
    private static (double D, RouteSegment Seg)? Nearest(Spot s, List<RouteSegment> segs)
    {
        (double, RouteSegment)? best = null;
        foreach (var g in segs)
            if (SegmentDistance(s, g) is { } d && (best == null || d < best.Value.Item1))
                best = (d, g);
        return best;
    }

    /// <summary>The nearest segment ignoring floors (how far to detour).</summary>
    private static (double D, RouteSegment Seg)? NearestAny(Spot s, List<RouteSegment> segs)
    {
        (double, RouteSegment)? best = null;
        foreach (var g in segs)
        {
            var flat = s with { Indoor = false };
            if (SegmentDistance(flat, g) is { } d && (best == null || d < best.Value.Item1))
                best = (d, g);
        }

        return best;
    }

    /// <summary>Where a server's spots are: the folder <see cref="RelativeDir"/> if it holds any files, else the old
    /// file <see cref="RelativePath"/> (which may not exist).</summary>
    public static string SpawnsPath(string serverDir)
    {
        var dir = Path.Combine(serverDir, "monsters", "spawns");
        return SpawnFiles(dir).Count > 0 ? dir : Path.Combine(serverDir, "monsters", "spawns.observed.json");
    }

    /// <summary><see cref="SpawnsPath"/> of <c>&lt;mono&gt;/navdata/overlay/&lt;server&gt;</c>.</summary>
    public static string DefaultPath(string monoRoot, string server) =>
        SpawnsPath(Path.Combine(monoRoot, "navdata", "overlay", server));

    /// <summary>Parses, finds the file and the routes and runs one query; writes JSON to <paramref name="output"/>.
    /// <paramref name="file"/> overrides the file (observer mobs passes the one it builds from the database).
    /// Returns 0, 1 (failed) or 2 (usage).</summary>
    public static int Run(IReadOnlyList<string> args, TextWriter output, TextWriter error, Func<string, string?> getEnv,
                          JsonObject? file = null, Func<string, (double Ew, double Ns)>? charPosition = null)
    {
        Options o;
        try
        {
            o = ParseArgs(args);
        }
        catch (ArgumentException e)
        {
            error.WriteLine(e.Message);
            error.WriteLine(Usage);
            return 2;
        }

        var monoRoot = o.MonoRoot ?? NavDataLocator.FindMonoRoot(getEnv);
        try
        {
            SpawnFile spawns;
            if (file != null)
            {
                spawns = Parse(file);
            }
            else
            {
                var path = o.File;
                if (path == null)
                {
                    if (monoRoot == null) throw new NavDataException("no mono repo root found (give --file or --mono-root, or set REDOX_MONO_ROOT)");
                    var server = o.Server ?? getEnv("REDOX_NAV_SERVER") ?? "ilt";
                    path = DefaultPath(monoRoot, server);
                }

                if (!File.Exists(path) && SpawnFiles(path).Count == 0)
                    throw new NavDataException($"no spawn spots at {path} (the Observer writes them once monsters were recorded)");
                spawns = Load(path);
            }

            var json = Query(spawns, o, arg => ResolveRoute(arg, monoRoot), charPosition);
            output.WriteLine(json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }
        catch (ArgumentException e)
        {
            error.WriteLine(e.Message);
            return 2;
        }
        catch (Exception e) when (e is NavDataException or IOException or JsonException or FormatException)
        {
            error.WriteLine(e.Message);
            return 1;
        }
    }
}
