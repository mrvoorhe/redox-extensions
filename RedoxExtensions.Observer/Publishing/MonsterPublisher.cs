using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;
using RedoxExtensions.Observer.Analysis;

namespace RedoxExtensions.Observer.Publishing;

/// <summary>Brings the monster spawn spots up to date and writes the files of the landblocks that changed
/// (MonsterRecorder.md §12).  A landblock stays marked until its file is written, so a failed write is tried again.</summary>
public sealed class MonsterPublisher
{
    private const string IgnoredIdsKey = "mob_ignored_ids";

    private bool _checkedAll;

    /// <summary>What the last <see cref="Run"/> did.</summary>
    public MobUpdate LastUpdate { get; private set; } = new();

    public void Run(SqliteConnection db, OverlayLayout layout, IgnoreList ignore, IReadOnlyList<string> names, PublishOutcome outcome)
    {
        var sw = Stopwatch.StartNew();
        var u = LastUpdate = new MobSpotStore(db).Update(ignore.DropsMonster, () => MobSpots.LoadAnchors(layout.AnchorsPath, PublishedFiles(layout)));
        outcome.MobReport.AddRange(u.Report);
        if (u.Ignored > 0)
            outcome.MobReport.Add(new ReportItem("ignored", "monsters", $"{u.Ignored} new monster sighting(s) left out by the ignore list's Monster name rules"));

        // The first run of a process checks every file (one may have been reverted or deleted), and so does a changed spot rule.
        var all = !_checkedAll;
        var ids = string.Join(",", ignore.Rules.Where(r => r.Id != null).Select(r => r.Id!.ToLowerInvariant()).Order(StringComparer.Ordinal));
        if (ids != (ObserverMeta.Get(db, IgnoredIdsKey) ?? ""))
        {
            all = true;
            ObserverMeta.Set(db, IgnoredIdsKey, ids);
        }

        if (all) ObserverDb.Exec(db, "INSERT OR IGNORE INTO mob_dirty(landblock) SELECT DISTINCT landblock FROM mob_spot");

        var dirty = new List<string>();
        using (var c = db.CreateCommand())
        {
            c.CommandText = "SELECT landblock FROM mob_dirty ORDER BY landblock";
            using var r = c.ExecuteReader();
            while (r.Read()) dirty.Add(r.GetString(0));
        }

        var failed = false;
        var done = new List<string>();
        foreach (var lb in dirty)
        {
            var rel = OverlayLayout.MonsterFile(lb);
            var kept = new List<MobSpotState>();
            foreach (var sp in MobSpotStore.LoadSpots(db, lb))
            {
                if (ignore.SpotRule(sp.Id) is { } rule) outcome.Ignored.Add(new IgnoreList.Hit(rule, sp.Id));
                else kept.Add(sp);
            }

            var path = layout.FilePath(rel);
            if (kept.Count == 0)
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                    outcome.Deleted.Add(rel);
                }

                done.Add(lb);
                continue;
            }

            var text = MobSpots.FileText(lb, kept);
            var errors = ObservedLint.LintMonsterFile(rel, text, names);
            if (errors.Count > 0)
            {
                outcome.Errors.AddRange(errors);
                failed = true;
                continue;
            }

            if (PublishJson.WriteIfChanged(path, text)) outcome.Written.Add(rel);
            done.Add(lb);
        }

        using (var tx = db.BeginTransaction())
        {
            foreach (var lb in done) ObserverDb.Exec(db, $"DELETE FROM mob_dirty WHERE landblock='{lb}'", tx);
            tx.Commit();
        }

        // The one big file from before 2026-12-23: replaced once every landblock has its own.
        var legacy = layout.FilePath(OverlayLayout.LegacyMonsterFile);
        if (all && !failed && done.Count > 0 && File.Exists(legacy))
        {
            File.Delete(legacy);
            outcome.Deleted.Add(OverlayLayout.LegacyMonsterFile);
        }

        if (all && !failed) _checkedAll = true;
        if ((u.NewSpots > 0 || all) && ObserverDb.Count(db, "mob_anchor") > 0)
            PublishJson.WriteIfChanged(layout.AnchorsPath, PublishJson.Render(MobSpots.AnchorsJson(MobSpotStore.LoadAnchors(db))));

        if (u.Sightings + u.Ignored + u.VisitsRecounted + u.Regrouped + dirty.Count == 0) return;
        var line = string.Create(CultureInfo.InvariantCulture,
            $"{u.Sightings} new sightings, {u.SpotsSaved} of {u.SpotsLoaded} spots changed in {u.Landblocks} landblocks ({u.NewSpots} new), " +
            $"{u.VisitsRecounted} visit counts, {dirty.Count} files checked, {sw.Elapsed.TotalMilliseconds:0} ms");
        ObserverMeta.Set(db, ObserverMeta.LastMobPass, line);
        ObserverLog.Write($"monsters: {line}");
    }

    /// <summary>The published files as they are now, the old single one included.</summary>
    public static List<string> PublishedFiles(OverlayLayout layout)
    {
        var files = new List<string>();
        var legacy = layout.FilePath(OverlayLayout.LegacyMonsterFile);
        if (File.Exists(legacy)) files.Add(legacy);
        var dir = layout.FilePath(OverlayLayout.MonsterDir);
        if (Directory.Exists(dir)) files.AddRange(Directory.GetFiles(dir, "*.observed.json").Order(StringComparer.Ordinal));
        return files;
    }
}
