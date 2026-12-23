using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace RedoxExtensions.Observer.Publishing;

public enum CommitMode
{
    /// <summary>Commit when <c>observerAutocommit</c> is on and the last Observer commit is 24 h or more old.</summary>
    Auto,
    /// <summary>Commit now whatever the timer says (<c>publish</c>).</summary>
    Now,
    /// <summary>Never commit (<c>publish --no-commit</c>).</summary>
    Never,
}

public sealed class PublishOutcome
{
    public List<string> Written { get; } = new();
    public List<string> Deleted { get; } = new();
    public List<string> Errors { get; } = new();
    public List<string> Notes { get; } = new();
    public List<IgnoreList.Hit> Ignored { get; } = new();
    /// <summary>Report lines about monster spots.</summary>
    public List<ReportItem> MobReport { get; } = new();
    public bool Committed { get; set; }
    public string? CommitMessage { get; set; }
    public string CommitNote { get; set; } = "";
    public bool LintFailed => Errors.Count > 0;
}

/// <summary>Publishing (Plan-WorldObserver.md §6): applies the ignore list to a <see cref="PublishPlan"/>, lints and
/// writes the Observer's overlay files, the learned files and the report, and commits at most once a day.</summary>
public sealed class OverlayPublisher : IPublisher
{
    private readonly ObserverServices _services;

    public OverlayPublisher(ObserverServices services) => _services = services;

    /// <summary>The hook <c>run</c> calls after the analysis pass: builds the plan, publishes, clears the
    /// needs-analysis flag.  Failures are logged and leave the flag set, so the next pass or start tries again.</summary>
    public void Publish(ObserverContext context)
    {
        var o = context.Options;
        if (string.IsNullOrEmpty(o.MonoRoot) || !o.MonoRootExplicit)
            return;
        PublishPlan plan;
        var world = context.World || _lastPlan == null;
        try
        {
            plan = world ? _services.BuildPlan(o, context.Db, _services.NowUtc()) : _lastPlan!;
        }
        catch (Exception e)
        {
            ObserverLog.Write($"analysis failed: {e.Message}");
            return;
        }

        _lastPlan = plan;
        var outcome = Apply(o, context.Db, plan, CommitMode.Auto, world);
        if (world) ObserverMeta.SetNeedsAnalysis(context.Db, false);
        LogOutcome(outcome, _noCommitRepeats, _lintRepeats);
    }

    // The last NPC/portal analysis: a pass with only new monsters commits (and counts) what it found.
    private PublishPlan? _lastPlan;
    private readonly MonsterPublisher _monsters = new();

    public MonsterPublisher Monsters => _monsters;

    /// <summary>Monster report lines of passes that didn't write the report.</summary>
    private readonly List<ReportItem> _mobReport = new();

    // The run loop publishes after every burst of data; the same reason or lint error need not be logged each time.
    private readonly RepeatFilter _noCommitRepeats = new(TimeSpan.FromHours(1));
    private readonly RepeatFilter _lintRepeats = new(TimeSpan.FromHours(1));

    /// <summary>Logs what a publish did.  With filters, a "no commit" reason or lint error set that is the same as the last
    /// one logged (timestamps ignored) is skipped for up to an hour; without, everything is logged.</summary>
    public static void LogOutcome(PublishOutcome outcome, RepeatFilter? noCommitRepeats = null, RepeatFilter? lintRepeats = null)
    {
        if (outcome.Written.Count + outcome.Deleted.Count > 0)
            ObserverLog.Write($"published: wrote {FileList(outcome.Written)}" +
                              (outcome.Deleted.Count > 0 ? $"; deleted {FileList(outcome.Deleted)}" : ""));
        if (outcome.Errors.Count > 0 && (lintRepeats == null || lintRepeats.ShouldLog(string.Join(";", outcome.Errors))))
            foreach (var e in outcome.Errors) ObserverLog.Write($"lint: {e}");
        if (outcome.Committed) ObserverLog.Write($"committed: {outcome.CommitMessage}");
        else if (outcome.CommitNote.Length > 0 && (noCommitRepeats == null || noCommitRepeats.ShouldLog(outcome.CommitNote)))
            ObserverLog.Write($"no commit: {outcome.CommitNote}");
    }

    /// <summary>The files by name, the monster files as a number (a pass can write hundreds).</summary>
    public static string FileList(IReadOnlyCollection<string> files)
    {
        var parts = files.Where(f => !f.StartsWith(OverlayLayout.MonsterDir + "/", StringComparison.Ordinal)).ToList();
        if (files.Count > parts.Count) parts.Add($"{files.Count - parts.Count} monster file(s)");
        return string.Join(", ", parts);
    }

    /// <param name="world">False when only monsters are new: <paramref name="plan"/> is what was published last, and its
    /// files, the learned files and the report are left alone.</param>
    public PublishOutcome Apply(ObserverOptions o, SqliteConnection? db, PublishPlan plan, CommitMode mode, bool world = true)
    {
        if (string.IsNullOrEmpty(o.MonoRoot)) throw new InvalidOperationException("no mono repo root: nothing to publish to");
        var server = string.IsNullOrEmpty(o.Server) ? plan.Server : o.Server;
        var layout = new OverlayLayout(o.MonoRoot, server);
        var outcome = new PublishOutcome();
        var now = _services.NowUtc();

        // Ignore list
        var ignore = IgnoreList.Load(layout.IgnorePath);
        outcome.Errors.AddRange(ignore.Errors);
        var nameSource = NameSource.Load(o.MonoRoot, _services.GetEnv, _services.ExeDir);
        outcome.Notes.AddRange(nameSource.Notes);

        // With a broken ignore list, everything it should have left out would come back.
        if (db != null && ignore.Errors.Count == 0)
            _monsters.Run(db, layout, ignore, nameSource.Names, outcome);
        _mobReport.AddRange(outcome.MobReport);
        if (_mobReport.Count > 500) _mobReport.RemoveRange(0, _mobReport.Count - 500);

        if (world) ApplyWorld(server, db, plan, layout, ignore, nameSource.Names, outcome);

        if (db != null && outcome.Written.Count + outcome.Deleted.Count > 0)
            ObserverMeta.Set(db, ObserverMeta.LastWrite, now.ToString("O"));

        if (outcome.LintFailed)
        {
            outcome.CommitNote = "lint failed: files with errors left as they were";
            return outcome;
        }

        TryCommit(o, layout, plan, db, mode, now, outcome);
        return outcome;
    }

    /// <summary>The NPC, portal, teleport and avoid files, the learned files and the report.</summary>
    private void ApplyWorld(string server, SqliteConnection? db, PublishPlan plan, OverlayLayout layout, IgnoreList ignore,
                            IReadOnlyList<string> names, PublishOutcome outcome)
    {
        var applied = ignore.Apply(plan.Items);
        outcome.Ignored.AddRange(applied.Dropped.OrderBy(h => h.ItemId, StringComparer.Ordinal));

        // Render
        var unknown = new List<string>();
        var rendered = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var group in applied.Kept.GroupBy(i => i.File, StringComparer.Ordinal))
        {
            if (Array.IndexOf(OverlayLayout.ObservedFiles, group.Key) < 0)
            {
                unknown.Add($"plan item for an unknown file {group.Key}");
                continue;
            }

            var array = new JsonArray();
            foreach (var item in group.OrderBy(i => i.Id, StringComparer.Ordinal))
                array.Add(item.Json.DeepClone());
            var kind = Path.GetFileName(group.Key).Split('.')[0];
            JsonObject doc = group.Key.StartsWith("geometry/", StringComparison.Ordinal)
                ? new JsonObject { ["schema"] = "redox-navoverlay/avoid/1", ["entries"] = array }
                : new JsonObject { ["schema"] = $"redox-navoverlay/{kind}/1", ["server"] = server, ["ops"] = array };
            rendered[group.Key] = PublishJson.Render(doc);
        }

        // Lint
        var handIds = ObservedLint.HandWrittenIds(layout);
        var lintErrors = ObservedLint.Lint(rendered, handIds, names);
        lintErrors.AddRange(unknown);
        outcome.Errors.AddRange(lintErrors);

        // Report and learned files are always written; the observed files only when lint passed.
        var conflicts = Conflicts.Find(applied.Kept, layout, handIds);
        WriteLearned(layout, plan, outcome, conflicts);
        if (db != null)
        {
            try { CoverageWriter.Write(layout, db); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or SqliteException) { outcome.Notes.Add($"coverage.json not written: {e.Message}"); }
        }

        if (lintErrors.Count + ignore.Errors.Count > 0) return;

        foreach (var rel in OverlayLayout.ObservedFiles)
        {
            var path = layout.FilePath(rel);
            if (rendered.TryGetValue(rel, out var content))
            {
                if (PublishJson.WriteIfChanged(path, content)) outcome.Written.Add(rel);
            }
            else if (File.Exists(path))
            {
                File.Delete(path);
                outcome.Deleted.Add(rel);
            }
        }
    }

    private void WriteLearned(OverlayLayout layout, PublishPlan plan, PublishOutcome outcome, List<ReportItem> conflicts)
    {
        var doors = plan.Doors.Select(PublishJson.RenderLine).OrderBy(s => s, StringComparer.Ordinal).ToList();
        PublishJson.WriteIfChanged(layout.DoorsPath, doors.Count == 0 ? "" : string.Join("\n", doors) + "\n");
        var pending = new JsonArray();
        foreach (var p in plan.Pending) pending.Add(p.DeepClone());
        PublishJson.WriteIfChanged(layout.PendingPath, PublishJson.Render(pending));
        PublishJson.WriteIfChanged(layout.ReportPath, ReportWriter.Render(layout.Server, plan, outcome, conflicts, _mobReport));
        _mobReport.Clear();
    }

    private void TryCommit(ObserverOptions o, OverlayLayout layout, PublishPlan plan, SqliteConnection? db, CommitMode mode,
                           DateTime now, PublishOutcome outcome)
    {
        if (mode == CommitMode.Never) { outcome.CommitNote = "commit not requested"; return; }
        if (mode == CommitMode.Auto && !o.AutoCommit) { outcome.CommitNote = "autocommit is off"; return; }

        var git = new GitRepo(layout.MonoRoot);
        if (!git.IsRepo()) { outcome.CommitNote = "not a git repository"; return; }

        var rels = OverlayLayout.ObservedFiles.Select(layout.RepoRelative).ToList();
        var paths = rels.Where(r => File.Exists(Path.Combine(layout.MonoRoot, r))).Union(git.Tracked(rels)).OrderBy(r => r, StringComparer.Ordinal).ToList();
        // The monster files go as their folder: hundreds of names would not fit on a Windows command line.
        var monsters = layout.RepoRelative("monsters");
        if (Directory.Exists(layout.FilePath("monsters")) || git.Tracked(new[] { monsters }).Count > 0) paths.Add(monsters);
        if (paths.Count == 0 || !git.Differs(paths)) { outcome.CommitNote = "observed files match HEAD"; return; }

        if (mode == CommitMode.Auto)
        {
            var last = git.LastCommitWith("observer:");
            if (last != null && now - last.Value < TimeSpan.FromHours(24))
            {
                outcome.CommitNote = $"last observer commit {last.Value:u} is under 24 h old";
                return;
            }
        }

        if (!git.HeadAttached()) { outcome.CommitNote = "HEAD is detached"; return; }
        if (git.OperationInProgress()) { outcome.CommitNote = "a rebase or merge is in progress"; return; }

        var message = CommitMessage(plan, NewSpotsSinceHead(git, layout, db));
        var result = git.CommitOnly(paths, message);
        if (result.Code != 0)
        {
            outcome.CommitNote = "git commit failed: " + (result.Err.Trim().Length > 0 ? result.Err.Trim() : result.Out.Trim());
            return;
        }

        outcome.Committed = true;
        outcome.CommitMessage = message;
        if (db != null) ObserverMeta.Set(db, ObserverMeta.LastCommit, now.ToString("O"));
    }

    /// <summary>Spawn spots the committed files don't have.</summary>
    private static int NewSpotsSinceHead(GitRepo git, OverlayLayout layout, SqliteConnection? db)
    {
        if (db == null) return 0;
        // One spot per line, or (the old single file) one property per line.
        var head = git.Run("grep", "-h", "-o", "-E", "\"id\": ?\"obs-mobspot-[0-9a-z-]+\"", "HEAD", "--", layout.RepoRelative("monsters"));
        var before = head.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r').Split('"')[^2]).ToHashSet(StringComparer.Ordinal);
        var added = 0;
        using var c = db.CreateCommand();
        c.CommandText = "SELECT stable_id FROM mob_spot";
        using var r = c.ExecuteReader();
        while (r.Read())
            if (!before.Contains(r.GetString(0))) added++;
        return added;
    }

    public static string CommitMessage(PublishPlan plan, int newSpawnSpots = 0)
    {
        int C(params string[] codes) => codes.Sum(c => plan.Counts.TryGetValue(c, out var n) ? n : 0);
        var parts = new List<string>();
        void Add(string sign, int n, string what) { if (n > 0) parts.Add($"{sign}{n} {what}"); }
        Add("+", C("npc-new"), "npcs");
        Add("+", C("lifestone-new"), "lifestones");
        Add("+", C("portal-missing", "portal-spots"), "portals");
        Add("+", C("teleport-new"), "teleports");
        Add("~", C("npc-moved", "dest-mismatch", "recall-mismatch"), "moved");
        Add("-", C("absent"), "absent");
        Add("+", newSpawnSpots, "spawn spots");
        return "observer: " + (parts.Count == 0 ? "update" : string.Join(", ", parts));
    }
}

internal static class ReportWriter
{
    public static string Render(string server, PublishPlan plan, PublishOutcome outcome, List<ReportItem> conflicts,
                                IReadOnlyCollection<ReportItem> mobReport)
    {
        var sb = new StringBuilder();
        sb.Append($"# Observer report: {server}\n\n");
        sb.Append("Verdicts: ").Append(plan.Counts.Count == 0 ? "none" : string.Join(", ", plan.Counts.Select(c => $"{c.Key} {c.Value}"))).Append("\n");

        if (outcome.Errors.Count > 0)
        {
            sb.Append("\n## Lint failures (nothing was written or committed)\n\n");
            foreach (var e in outcome.Errors) sb.Append("- ").Append(e).Append('\n');
        }

        var items = plan.Report.Concat(mobReport).OrderBy(r => r.Code, StringComparer.Ordinal).ThenBy(r => r.Id, StringComparer.Ordinal)
            .ThenBy(r => r.Text, StringComparer.Ordinal).ToList();
        sb.Append("\n## Worth a glance\n\n");
        if (items.Count == 0) sb.Append("Nothing.\n");
        foreach (var r in items) sb.Append($"- [{r.Code}] {r.Id}: {r.Text}\n");

        if (conflicts.Count > 0)
        {
            sb.Append("\n## Conflicts with hand-written entries (the observed op still goes out)\n\n");
            foreach (var c in conflicts) sb.Append($"- {c.Id}: {c.Text}\n");
        }

        if (outcome.Ignored.Count > 0)
        {
            sb.Append($"\n## Ignored ({outcome.Ignored.Count} items)\n\n");
            foreach (var h in outcome.Ignored)
                sb.Append($"- {h.ItemId}: {h.Rule.Describe()} ({h.Rule.Reason})\n");
        }

        if (outcome.Notes.Count > 0)
        {
            sb.Append("\n## Notes\n\n");
            foreach (var n in outcome.Notes) sb.Append("- ").Append(n).Append('\n');
        }

        return sb.ToString();
    }
}
