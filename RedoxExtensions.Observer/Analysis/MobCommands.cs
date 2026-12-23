using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using RedoxExtensions.Nav;
using RedoxExtensions.Observer.Publishing;

namespace RedoxExtensions.Observer.Analysis;

/// <summary>
/// <c>observer mobs &lt;command&gt;</c> (MonsterRecorder.md §7.2): the queries of <see cref="MonsterSpawns"/> on the spots
/// in the database as the next pass would leave them, plus <c>explain &lt;spot-id&gt;</c> (every sighting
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

        using var file = ObserverDb.OpenRead(o.DbPath);
        if (ObserverDb.UserVersion(file) != ObserverDb.SchemaVersion)
        {
            error.WriteLine("error: the database has an older schema; it is rebuilt on the next run (or `rebuild`)");
            return ObserverCommands.Error;
        }

        var layout = string.IsNullOrEmpty(o.MonoRoot) ? null : new OverlayLayout(o.MonoRoot, o.Server ?? "ilt");
        var ignore = layout == null ? null : IgnoreList.Load(layout.IgnorePath);

        // This only reads, so what no pass has worked in yet is worked into a copy.
        using var copy = Ingestor.HasPendingMobWork(file) ? new SqliteConnection("Data Source=:memory:") : null;
        if (copy != null)
        {
            copy.Open();
            file.BackupDatabase(copy);
            new MobSpotStore(copy).Update(ignore == null ? null : ignore.DropsMonster,
                layout == null ? null : () => MobSpots.LoadAnchors(layout.AnchorsPath, MonsterPublisher.PublishedFiles(layout)));
        }

        var db = copy ?? file;
        var spots = MobSpotStore.LoadSpots(db);
        var command = query[0].ToLowerInvariant();
        if (command == "explain") return Explain(query, db, spots, output, error);
        if (command == "new") return New(query, db, spots, output, error, (nowUtc ?? (() => DateTime.UtcNow))());

        return MonsterSpawns.Run(query, output, error, getEnv, MobSpots.MergedJson(spots.Where(s => ignore?.SpotRule(s.Id) == null).ToList()));
    }

    private static int Explain(List<string> query, SqliteConnection db, List<MobSpotState> spots, TextWriter output, TextWriter error)
    {
        if (query.Count != 2)
        {
            error.WriteLine("usage: observer mobs explain <spot-id>");
            return ObserverCommands.Usage;
        }

        var spot = spots.FirstOrDefault(s => string.Equals(s.Id, query[1], StringComparison.OrdinalIgnoreCase));
        if (spot == null)
        {
            error.WriteLine($"no spawn spot {query[1]}");
            return ObserverCommands.Error;
        }

        var json = MobSpots.SpotJson(spot);
        json["command"] = "explain";
        json["sightingsList"] = new JsonArray(MobSpotStore.SightingsOf(db, spot).Select(s => (JsonNode)new JsonObject
        {
            ["t"] = s.T, ["file"] = s.File, ["objId"] = s.ObjId, ["name"] = s.Name, ["wcid"] = s.Wcid, ["level"] = s.Level,
            ["species"] = s.Species, ["at"] = s.At.Format(), ["distance"] = Math.Round(Math.Sqrt((s.At.X - spot.X) * (s.At.X - spot.X) + (s.At.Y - spot.Y) * (s.At.Y - spot.Y)), 2),
            ["still"] = s.Still, ["gameHour"] = s.GameHour, ["source"] = s.Source, ["weight"] = s.Weight,
        }).ToArray());
        output.WriteLine(json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return ObserverCommands.Ok;
    }

    private static int New(List<string> query, SqliteConnection db, List<MobSpotState> spots, TextWriter output, TextWriter error, DateTime now)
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
        var spotsOf = spots.SelectMany(s => s.Names.Keys.Select(n => (Name: n, s.Id))).GroupBy(x => x.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Id).Order(StringComparer.Ordinal).ToList(), StringComparer.Ordinal);
        var seen = new List<(string Name, DateTime First, long Count)>();
        using (var c = db.CreateCommand())
        {
            c.CommandText = "SELECT name, MIN(t), COUNT(*) FROM mob_sighting WHERE spot_id > 0 GROUP BY name";
            using var r = c.ExecuteReader();
            while (r.Read())
                seen.Add((r.GetString(0), DateTime.Parse(r.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal), r.GetInt64(2)));
        }

        var names = seen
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
