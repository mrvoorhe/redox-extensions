using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using RedoxExtensions.Nav;
using RedoxExtensions.Observer.Publishing;

namespace RedoxExtensions.Observer.Analysis;

/// <summary>Plan-WorldObserver.md §5: groups the sightings into entities, compares them with the atlas the Observer
/// did not write itself, applies the evidence thresholds and builds the <see cref="PublishPlan"/>.  A pure function of
/// the ingested data (plus the atlas and <c>nowUtc</c>, which only decides the "stuck for 14 days" report lines).</summary>
public static class Analyzer
{
    /// <summary>The plan for the data in <paramref name="db"/>, compared with the installed nav data (base, common and the
    /// hand-written server layer; never the <c>*.observed.json</c> files or the learned layer).  Replaces the
    /// <c>entity</c> and <c>verdict</c> tables when the connection can write.</summary>
    public static PublishPlan BuildPlan(ObserverOptions options, SqliteConnection db, DateTime nowUtc) =>
        BuildPlan(options, db, nowUtc, LoadAtlas(options));

    /// <summary>Same with an atlas given by the caller (tests use small hand-made ones).</summary>
    public static PublishPlan BuildPlan(ObserverOptions options, SqliteConnection db, DateTime nowUtc, NavAtlas atlas) =>
        Analyse(options, db, nowUtc, atlas, persist: true).Plan;

    /// <summary>The atlas to compare with: nav data as installed, without the Observer's own files.</summary>
    public static NavAtlas LoadAtlas(ObserverOptions options)
    {
        var loc = NavDataLocator.Resolve(
            new NavDataOptions { Server = options.Server, MonoRoot = options.MonoRoot, UseLearned = false },
            Environment.GetEnvironmentVariable, out _);
        if (loc.Dir == null || !Directory.Exists(loc.Dir) || loc.State == NavDataState.NotInstalled)
            throw new NavDataException($"nav data is not installed ({loc.StateName}); the analysis needs the base atlas");
        using var nav = NavData.Open(loc, new NavDataOpenOptions { LoadGraph = false, IncludeObserved = false });
        return nav.Atlas;
    }

    /// <summary>The whole analysis, with the evidence kept for <c>explain</c>.</summary>
    public static AnalysisResult Analyse(ObserverOptions options, SqliteConnection db, DateTime nowUtc, NavAtlas atlas, bool persist)
    {
        var pass = new AnalysisPass(options.Server ?? "ilt", atlas, nowUtc);
        pass.Load(db);
        pass.Run();
        AnalyseMonsters(options, db, pass.Result);
        if (persist)
        {
            Persist(db, pass.Result);
            if (pass.Result.Mobs != null)
                MobSpots.Persist(db, pass.Result.Mobs);
        }

        return pass.Result;
    }

    /// <summary>Where the spot ids already given out are kept (learned, not committed).</summary>
    public static string AnchorsPath(OverlayLayout layout) => Path.Combine(layout.LearnedDir, "mobspots.anchors.json");

    /// <summary>MonsterRecorder.md §4: the spawn spots, with ids kept from the anchors (or the published file) and the
    /// ignore list's monster name rules applied.  Fills <see cref="AnalysisResult.Mobs"/> and the plan's monsters.</summary>
    private static void AnalyseMonsters(ObserverOptions options, SqliteConnection db, AnalysisResult result)
    {
        var sightings = MobSpots.Load(db);
        if (sightings.Count == 0) return;

        List<MobAnchor> anchors = new();
        IgnoreList? ignore = null;
        HashSet<string>? previousNames = null, previousIds = null;
        if (!string.IsNullOrEmpty(options.MonoRoot))
        {
            var layout = new OverlayLayout(options.MonoRoot, options.Server ?? "ilt");
            var published = layout.FilePath(OverlayLayout.MonsterFile);
            anchors = MobSpots.LoadAnchors(AnchorsPath(layout), published);
            ignore = IgnoreList.Load(layout.IgnorePath);
            if (File.Exists(published))
            {
                previousNames = MobSpots.PublishedNames(published);
                previousIds = new HashSet<string>(MobSpots.LoadAnchors("", published).Select(a => a.Id), StringComparer.Ordinal);
            }
        }

        var mobs = MobSpots.Analyse(sightings, result.Visits, MobSpots.MobRecorderFiles(db), anchors,
            ignore == null ? null : ignore.DropsMonster, previousNames, previousIds);
        result.Mobs = mobs;
        result.MobSightings.AddRange(ignore == null ? sightings : sightings.Where(s => !ignore.DropsMonster(s.Name)));
        var plan = new MonsterPlan { Generated = mobs.Newest, Anchors = MobSpots.AnchorsJson(mobs.Anchors) };
        foreach (var sp in mobs.Spots)
            plan.Spots.Add((sp.Id, MobSpots.SpotJson(sp)));
        result.Plan.Monsters = plan;
        result.Plan.Report.AddRange(mobs.Report);
        if (mobs.IgnoredSightings > 0)
            result.Plan.Report.Add(new ReportItem("ignored", "monsters", $"{mobs.IgnoredSightings} monster sighting(s) left out by the ignore list's Monster name rules"));
    }

    /// <summary>Replaces the <c>entity</c> and <c>verdict</c> tables.  A read-only connection is left alone.</summary>
    public static void Persist(SqliteConnection db, AnalysisResult result)
    {
        try
        {
            using var tx = db.BeginTransaction();
            ObserverDb.Exec(db, "DELETE FROM verdict", tx);
            ObserverDb.Exec(db, "DELETE FROM entity", tx);
            var ids = new Dictionary<EntityInfo, long>();
            long next = 1;
            foreach (var e in result.Entities)
            {
                ids[e] = next;
                using var c = db.CreateCommand();
                c.Transaction = tx;
                c.CommandText = "INSERT INTO entity(id, stable_id, kind, name, wcid, landblock, cell, x, y, z, spread, sightings, days, first_seen, last_seen, roaming) " +
                                "VALUES($id,$s,$k,$n,$w,$lb,$c,$x,$y,$z,$sp,$ns,$d,$f,$l,$r)";
                c.Parameters.AddWithValue("$id", next++);
                c.Parameters.AddWithValue("$s", e.StableId);
                c.Parameters.AddWithValue("$k", e.Kind);
                c.Parameters.AddWithValue("$n", e.Name);
                c.Parameters.AddWithValue("$w", (object?)e.Wcid ?? DBNull.Value);
                c.Parameters.AddWithValue("$lb", ObserverRules.LandblockHex(e.Pos.Landcell));
                c.Parameters.AddWithValue("$c", e.Pos.Landcell.ToString("X8"));
                c.Parameters.AddWithValue("$x", e.Pos.X);
                c.Parameters.AddWithValue("$y", e.Pos.Y);
                c.Parameters.AddWithValue("$z", e.Pos.Z);
                c.Parameters.AddWithValue("$sp", e.Spread);
                c.Parameters.AddWithValue("$ns", e.Sightings.Count);
                c.Parameters.AddWithValue("$d", e.Days);
                c.Parameters.AddWithValue("$f", e.FirstDate);
                c.Parameters.AddWithValue("$l", e.LastDate);
                c.Parameters.AddWithValue("$r", e.Roaming ? 1 : 0);
                c.ExecuteNonQuery();
            }

            long vid = 1;
            foreach (var v in result.Verdicts)
            {
                using var c = db.CreateCommand();
                c.Transaction = tx;
                c.CommandText = "INSERT INTO verdict(id, entity_id, atlas_id, code, evidence, first_decided, last_decided, published_id) " +
                                "VALUES($id,$e,$a,$c,$ev,$f,$l,$p)";
                c.Parameters.AddWithValue("$id", vid++);
                c.Parameters.AddWithValue("$e", v.Entity != null ? ids[v.Entity] : DBNull.Value);
                c.Parameters.AddWithValue("$a", (object?)v.AtlasId ?? DBNull.Value);
                c.Parameters.AddWithValue("$c", v.Code);
                c.Parameters.AddWithValue("$ev", v.Evidence);
                c.Parameters.AddWithValue("$f", v.First);
                c.Parameters.AddWithValue("$l", v.Last);
                c.Parameters.AddWithValue("$p", (object?)v.PublishedId ?? DBNull.Value);
                c.ExecuteNonQuery();
            }

            tx.Commit();
        }
        catch (SqliteException e) when (e.SqliteErrorCode == 8) // SQLITE_READONLY
        {
        }
    }
}
