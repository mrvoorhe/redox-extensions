using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using RedoxExtensions.Nav;
using RedoxExtensions.Observer.Publishing;

namespace RedoxExtensions.Observer.Analysis;

/// <summary>
/// <c>observer mobs &lt;command&gt;</c> (MonsterRecorder.md §7.2): the queries of <see cref="MonsterSpawns"/> on the spots
/// built from the database as the next publish would write them, plus <c>explain &lt;spot-id&gt;</c> (every sighting
/// behind a spot) and <c>new [--days 7]</c> (names first seen lately).  Read-only; may run alongside <c>run</c>.
/// </summary>
public static class MobCommands
{
    public const string Usage = """
        usage: RedoxExtensions.Observer mobs <command> [options]
          the rectl mobs commands (where, density, near, along, avoid, missed, names, stats), from the database
          explain <spot-id>       every sighting behind a spot
          new [--days 7]          monster names first seen in the last N days
        observer options: --db <file> --mono-root <dir> --server <name> --spool <dir>
        """;

    private static readonly HashSet<string> ObserverValueOptions = new(StringComparer.Ordinal) { "--db", "--spool", "--mutex-name" };

    /// <summary>Splits the observer's own options from the query's (--mono-root and --server go to both).</summary>
    public static int Run(string[] args, Func<string, string?> getEnv, string exeDir, TextWriter output, TextWriter error,
                          Func<DateTime>? nowUtc = null)
    {
        var observerArgs = new List<string> { "mobs" };
        var query = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if ((ObserverValueOptions.Contains(a) || a is "--mono-root" or "--server") && i + 1 < args.Length)
            {
                observerArgs.Add(a);
                observerArgs.Add(args[i + 1]);
                if (a is "--mono-root" or "--server")
                {
                    query.Add(a);
                    query.Add(args[i + 1]);
                }

                i++;
                continue;
            }

            query.Add(a);
        }

        if (query.Count == 0 || query[0] is "help" or "-h" or "--help")
        {
            output.WriteLine(Usage);
            output.WriteLine(MonsterSpawns.Usage);
            return query.Count == 0 ? ObserverCommands.Usage : ObserverCommands.Ok;
        }

        ObserverOptions o;
        try
        {
            o = ObserverOptions.Parse(observerArgs.ToArray());
            o.Resolve(getEnv, exeDir);
        }
        catch (UsageException e)
        {
            error.WriteLine($"error: {e.Message}");
            return ObserverCommands.Usage;
        }

        if (string.IsNullOrEmpty(o.DbPath) || !File.Exists(o.DbPath))
        {
            error.WriteLine($"error: no database at {o.DbPath}: run the Observer first");
            return ObserverCommands.Error;
        }

        using var db = ObserverDb.OpenRead(o.DbPath);
        if (ObserverDb.UserVersion(db) != ObserverDb.SchemaVersion)
        {
            error.WriteLine("error: the database has an older schema; it is rebuilt on the next run (or `rebuild`)");
            return ObserverCommands.Error;
        }

        var (result, sightings, ignore) = Build(o, db);
        var command = query[0].ToLowerInvariant();
        if (command == "explain") return Explain(query, result, output, error);
        if (command == "new") return New(query, sightings, result, output, error, (nowUtc ?? (() => DateTime.UtcNow))());

        var spots = result.Spots.Where(s => ignore?.SpotRule(s.Id) == null).Select(MobSpots.SpotJson).ToList();
        var doc = MobSpots.FileJson(spots, result.Newest);
        return MonsterSpawns.Run(query, output, error, getEnv, doc);
    }

    /// <summary>The spots as the next publish would make them (anchors and the ignore list's name rules applied).</summary>
    public static (MobResult Result, List<MobSighting> Sightings, IgnoreList? Ignore) Build(ObserverOptions o, SqliteConnection db)
    {
        var all = MobSpots.Load(db);
        List<MobAnchor> anchors = new();
        IgnoreList? ignore = null;
        if (!string.IsNullOrEmpty(o.MonoRoot))
        {
            var layout = new OverlayLayout(o.MonoRoot, o.Server ?? "ilt");
            anchors = MobSpots.LoadAnchors(Analyzer.AnchorsPath(layout), layout.FilePath(OverlayLayout.MonsterFile));
            ignore = IgnoreList.Load(layout.IgnorePath);
        }

        var sightings = ignore == null ? all : all.Where(s => !ignore.DropsMonster(s.Name)).ToList();
        var result = MobSpots.Analyse(sightings, LoadVisits(db), MobSpots.MobRecorderFiles(db), anchors);
        return (result, sightings, ignore);
    }

    /// <summary>The visits (latest record of each), as the analysis reads them.</summary>
    public static List<VisitInfo> LoadVisits(SqliteConnection db)
    {
        var visits = new List<VisitInfo>();
        using var c = db.CreateCommand();
        c.CommandText = "SELECT p.name, v.lb, v.indoor, v.enter, v.cells, v.grid FROM visit v JOIN spool_progress p ON p.id = v.file_id ORDER BY v.enter, v.lb, p.name";
        using var r = c.ExecuteReader();
        while (r.Read())
        {
            if (!ushort.TryParse(r.GetString(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var lb)
                || !DateTime.TryParse(r.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var enter))
                continue;
            var cells = new List<uint>();
            var grid = new List<(int, int)>();
            try
            {
                if (!r.IsDBNull(4))
                    foreach (var e in JsonDocument.Parse(r.GetString(4)).RootElement.EnumerateArray())
                        if (uint.TryParse(e.GetString(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var cell))
                            cells.Add(cell);
                if (!r.IsDBNull(5))
                    foreach (var e in JsonDocument.Parse(r.GetString(5)).RootElement.EnumerateArray())
                        grid.Add((e[0].GetInt32(), e[1].GetInt32()));
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
            {
                continue;
            }

            visits.Add(new VisitInfo(r.GetString(0), lb, r.GetInt64(2) != 0, r.GetString(3), enter, cells, grid));
        }

        return visits;
    }

    private static int Explain(List<string> query, MobResult result, TextWriter output, TextWriter error)
    {
        if (query.Count != 2)
        {
            error.WriteLine("usage: observer mobs explain <spot-id>");
            return ObserverCommands.Usage;
        }

        var spot = result.Spots.FirstOrDefault(s => string.Equals(s.Id, query[1], StringComparison.OrdinalIgnoreCase));
        if (spot == null)
        {
            error.WriteLine($"no spawn spot {query[1]}");
            return ObserverCommands.Error;
        }

        var json = MobSpots.SpotJson(spot);
        json["command"] = "explain";
        json["sightingsList"] = new JsonArray(spot.Sightings.OrderBy(s => s.Time).Select(s => (JsonNode)new JsonObject
        {
            ["t"] = s.T, ["file"] = s.File, ["objId"] = s.ObjId, ["name"] = s.Name, ["wcid"] = s.Wcid, ["level"] = s.Level,
            ["species"] = s.Species, ["at"] = s.At.Format(), ["distance"] = Math.Round(Math.Sqrt((s.At.X - spot.X) * (s.At.X - spot.X) + (s.At.Y - spot.Y) * (s.At.Y - spot.Y)), 2),
            ["still"] = s.Still, ["gameHour"] = s.GameHour, ["source"] = s.Source, ["weight"] = s.Weight,
        }).ToArray());
        output.WriteLine(json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return ObserverCommands.Ok;
    }

    private static int New(List<string> query, List<MobSighting> sightings, MobResult result, TextWriter output, TextWriter error, DateTime now)
    {
        var days = 7.0;
        if (query.Count == 3 && query[1] == "--days" && double.TryParse(query[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d >= 0)
            days = d;
        else if (query.Count != 1)
        {
            error.WriteLine("usage: observer mobs new [--days 7]");
            return ObserverCommands.Usage;
        }

        var cutoff = now.AddDays(-days);
        var spotsOf = result.Spots.SelectMany(s => s.Sightings.Select(x => (x.Name, s.Id))).GroupBy(x => x.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Id).Distinct().Order(StringComparer.Ordinal).ToList(), StringComparer.Ordinal);
        var names = sightings.GroupBy(s => s.Name, StringComparer.Ordinal)
            .Select(g => new { Name = g.Key, First = g.Min(s => s.Time), Count = g.Count() })
            .Where(n => n.First >= cutoff).OrderByDescending(n => n.First).ThenBy(n => n.Name, StringComparer.Ordinal).ToList();
        var json = new JsonObject
        {
            ["command"] = "new", ["days"] = days,
            ["names"] = new JsonArray(names.Select(n => (JsonNode)new JsonObject
            {
                ["name"] = n.Name, ["first"] = n.First.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture), ["sightings"] = n.Count,
                ["spots"] = new JsonArray((spotsOf.TryGetValue(n.Name, out var ids) ? ids : new List<string>()).Select(i => (JsonNode)i).ToArray()),
            }).ToArray()),
        };
        output.WriteLine(json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return ObserverCommands.Ok;
    }
}
