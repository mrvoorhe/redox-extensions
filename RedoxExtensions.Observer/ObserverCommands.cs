using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using RedoxExtensions.Nav;
using RedoxExtensions.Observer.Publishing;

namespace RedoxExtensions.Observer;

public static class ObserverCommands
{
    public const int Ok = 0, Error = 1, Usage = 2, Busy = 3;

    private static void Log(string message) => ObserverLog.Write(message);

    /// <summary>Commands that write need a mono root given by --mono-root or REDOX_MONO_ROOT, never one found by
    /// walking up from the exe folder (a build or test output folder inside a repo would publish into that repo).</summary>
    private static bool WriteRootOk(ObserverOptions o)
    {
        if (string.IsNullOrEmpty(o.MonoRoot) || o.MonoRootExplicit) return true;
        Console.Error.WriteLine($"error: {o.Command} writes, so the mono repo root must be given with --mono-root or REDOX_MONO_ROOT " +
                                $"(the folder found by walking up, {o.MonoRoot}, is only used for reading)");
        return false;
    }

    private static string? LogFile(ObserverOptions o) =>
        string.IsNullOrEmpty(o.MonoRoot) || !o.MonoRootExplicit ? null : new OverlayLayout(o.MonoRoot, o.Server ?? "ilt").LogPath;

    /// <summary>Tries to take the single-instance mutex without waiting.  An abandoned mutex counts as owned.</summary>
    public static Mutex? TryAcquire(string name)
    {
        var mutex = new Mutex(true, name, out var created);
        if (created) return mutex;
        try
        {
            if (mutex.WaitOne(0)) return mutex;
        }
        catch (AbandonedMutexException)
        {
            return mutex;
        }

        mutex.Dispose();
        return null;
    }

    private static void Release(Mutex mutex)
    {
        try { mutex.ReleaseMutex(); } catch (ApplicationException) { }
        mutex.Dispose();
    }

    private static bool NeedPaths(ObserverOptions o)
    {
        if (string.IsNullOrEmpty(o.SpoolDir) || string.IsNullOrEmpty(o.DbPath))
        {
            Console.Error.WriteLine("error: no spool or db path (give --spool and --db, or --mono-root)");
            return false;
        }

        return true;
    }

    // ---------------------------------------------------------------- run

    public static int Run(ObserverOptions o, ObserverServices services)
    {
        var mutex = TryAcquire(o.MutexName);
        if (mutex == null)
            return Ok; // another Observer runs: exit before touching the DB or the spool
        try
        {
            if (!NeedPaths(o) || !WriteRootOk(o)) return Error;
            var previous = ObserverLog.Configure(LogFile(o));
            try { return RunOwned(o, services); }
            finally { ObserverLog.Configure(previous); }
        }
        finally
        {
            Release(mutex);
        }
    }

    private static int RunOwned(ObserverOptions o, ObserverServices services)
    {
        Directory.CreateDirectory(o.SpoolDir!);
        using var stop = new EventWaitHandle(false, EventResetMode.ManualReset, o.StopEventName);
        stop.Reset(); // a signal left over from an earlier run must not end this one
        // Refresh requests (ObserverRefresh): a pass now, whatever the debounce and the minimum gap say.
        using var refreshRequest = new EventWaitHandle(false, EventResetMode.AutoReset, ObserverRefresh.RequestEventName(o.MutexName));
        using var refreshAnswer = new EventWaitHandle(false, EventResetMode.ManualReset, ObserverRefresh.AnswerEventName(o.MutexName));
        refreshRequest.Reset();

        using var db = ObserverDb.OpenWrite(o.DbPath!, out var rebuilt);
        LowerPriority();
        var loop = new ObserverLoop(o, services, db, () => ClientRunning(o.ClientProcess));
        if (rebuilt)
        {
            // Everything has to come back, so the archives are read too (the loop only reads live files).
            var all = loop.Ingestor.IngestAll(true);
            Log($"schema changed: database rebuilt from the spool and its archives ({all.Records} records)");
        }

        // Only spool files count: this process writes observer.json into the same folder.
        using var changed = new AutoResetEvent(true);
        using var watcher = new FileSystemWatcher(o.SpoolDir!, "*.jsonl") { IncludeSubdirectories = false, EnableRaisingEvents = false };
        watcher.Changed += (_, _) => changed.Set();
        watcher.Created += (_, _) => changed.Set();
        watcher.Renamed += (_, _) => changed.Set();
        try { watcher.EnableRaisingEvents = true; }
        catch (Exception e) when (e is IOException or ArgumentException) { Log($"watcher unavailable, polling only: {e.Message}"); }

        Log($"observer running: spool {o.SpoolDir}, db {o.DbPath}, " +
            (string.IsNullOrEmpty(o.MonoRoot) ? "no mono repo root: publishing is off" : $"publishing to {o.MonoRoot} (server {o.Server}, autocommit {(o.AutoCommit ? "on" : "off")})"));

        var gap = TimeSpan.FromMilliseconds(o.IngestGapMs);
        var refreshing = false; // a request taken by the wait below, not yet answered
        while (true)
        {
            // Take the request before reading the spool, so the pass that answers it has everything sent before it.
            if (refreshRequest.WaitOne(0)) refreshing = true;
            var started = Stopwatch.GetTimestamp();
            var step = loop.Step(refreshing);
            if (refreshing)
            {
                // A request that came in during the pass needs a read and a pass of its own before anyone is answered.
                if (!step.Exit && refreshRequest.WaitOne(0)) continue;
                refreshAnswer.Set();
                refreshing = false;
            }

            if (step.Exit) return Ok;

            var woke = WaitHandle.WaitAny(new WaitHandle[] { stop, refreshRequest, changed }, step.Wait);
            if (woke == 2)
            {
                // Clients append all the time: read what gathered in the gap in one go.
                var rest = gap - Stopwatch.GetElapsedTime(started);
                if (rest > TimeSpan.Zero) woke = WaitHandle.WaitAny(new WaitHandle[] { stop, refreshRequest }, rest);
            }

            if (woke == 0)
            {
                loop.Stopped();
                Log("stop requested, exiting");
                return Ok;
            }

            if (woke == 1) refreshing = true; // the wait took the (auto-reset) request
        }
    }

    /// <summary>The games come first.</summary>
    private static void LowerPriority()
    {
        try
        {
            using var me = Process.GetCurrentProcess();
            me.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
        {
            Log($"could not lower the process priority: {e.Message}");
        }
    }

    private static bool ClientRunning(string name)
    {
        var procs = Process.GetProcessesByName(name);
        try { return procs.Length > 0; }
        finally { foreach (var p in procs) p.Dispose(); }
    }

    // ---------------------------------------------------------------- stop

    public static int Stop(ObserverOptions o)
    {
        if (!Mutex.TryOpenExisting(o.MutexName, out var running))
        {
            Console.Out.WriteLine("no Observer running");
            return Ok;
        }

        running.Dispose();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        var signalled = false;
        while (DateTime.UtcNow < deadline)
        {
            if (!signalled && EventWaitHandle.TryOpenExisting(o.StopEventName, out var ev))
            {
                using (ev) ev.Set();
                signalled = true;
            }

            if (MutexFree(o.MutexName))
            {
                Console.Out.WriteLine("Observer stopped");
                return Ok;
            }

            Thread.Sleep(100);
        }

        Console.Error.WriteLine("error: the Observer did not exit within 30 s");
        return Error;
    }

    // ---------------------------------------------------------------- refresh

    /// <summary>`refresh [--timeout s]`: asks the running Observer for a pass now and waits until it is done.</summary>
    public static int Refresh(ObserverOptions o)
    {
        var outcome = ObserverRefresh.Request(TimeSpan.FromSeconds(o.TimeoutSeconds), out var waited, o.MutexName);
        var line = ObserverRefresh.Describe(outcome, waited);
        if (outcome == ObserverRefresh.Outcome.Refreshed)
        {
            Console.Out.WriteLine(line);
            return Ok;
        }

        Console.Error.WriteLine("error: " + line);
        return Error;
    }

    private static bool MutexFree(string name)
    {
        if (!Mutex.TryOpenExisting(name, out var m)) return true;
        using (m)
        {
            try
            {
                if (!m.WaitOne(50)) return false;
            }
            catch (AbandonedMutexException) { }

            m.ReleaseMutex();
            return true;
        }
    }

    // ---------------------------------------------------------------- rebuild

    public static int Rebuild(ObserverOptions o)
    {
        var mutex = TryAcquire(o.MutexName);
        if (mutex == null)
        {
            Console.Error.WriteLine("another Observer is running (stop it first); rebuild needs the mutex");
            return Busy;
        }

        try
        {
            if (!NeedPaths(o) || !WriteRootOk(o)) return Error;
            using var db = ObserverDb.OpenWrite(o.DbPath!, out _);
            ObserverDb.Reset(db);
            var result = new Ingestor(db, o.SpoolDir!).IngestAll(true);
            foreach (var err in result.Errors) Console.Error.WriteLine($"ingest error: {err}");
            Console.Out.WriteLine($"rebuilt: {result.Records} records from {result.FilesTouched} files " +
                                  $"({result.SkippedUnknown} unknown, {result.SkippedMalformed} malformed skipped)");
            return result.Failed == 0 ? Ok : Error;
        }
        finally
        {
            Release(mutex);
        }
    }

    // ---------------------------------------------------------------- analyse, publish, explain

    /// <summary>`analyse`: one analysis pass.  A dry run only reads, so it needs no mutex; a real pass writes the
    /// database, so it does.</summary>
    public static int Analyse(ObserverOptions o, ObserverServices services)
    {
        if (!NeedPaths(o)) return Error;
        if (o.DryRun) return services.Analyse(o, Console.Out, true);
        if (!WriteRootOk(o)) return Error;
        var mutex = TryAcquire(o.MutexName);
        if (mutex == null)
        {
            Console.Error.WriteLine("another Observer is running; analyse needs the mutex (use --dry-run to look)");
            return Busy;
        }

        try { return services.Analyse(o, Console.Out, false); }
        finally { Release(mutex); }
    }

    public static int Explain(ObserverOptions o, ObserverServices services)
    {
        if (!NeedPaths(o)) return Error;
        if (o.Positionals.Count != 1) throw new UsageException("explain <id|name>");
        return services.Explain(o, o.Positionals[0], Console.Out);
    }

    /// <summary>`publish [--no-commit]`: analyse, write the files and commit now, whatever the daily timer says.</summary>
    public static int Publish(ObserverOptions o, ObserverServices services)
    {
        var mutex = TryAcquire(o.MutexName);
        if (mutex == null)
        {
            Console.Error.WriteLine("another Observer is running (stop it first); publish needs the mutex");
            return Busy;
        }

        var previous = ObserverLog.Configure(LogFile(o));
        try
        {
            if (!NeedPaths(o) || !WriteRootOk(o)) return Error;
            if (string.IsNullOrEmpty(o.MonoRoot))
            {
                Console.Error.WriteLine("error: no mono repo root (give --mono-root or set REDOX_MONO_ROOT)");
                return Error;
            }

            using var db = ObserverDb.OpenWrite(o.DbPath!, out _);
            var plan = services.BuildPlan(o, db, services.NowUtc());
            var publisher = services.Publisher as OverlayPublisher ?? new OverlayPublisher(services);
            var outcome = publisher.Apply(o, db, plan, o.NoCommit ? CommitMode.Never : CommitMode.Now);
            if (!outcome.LintFailed) ObserverMeta.SetNeedsAnalysis(db, false);
            OverlayPublisher.LogOutcome(outcome);
            Console.Out.WriteLine(outcome.Written.Count + outcome.Deleted.Count == 0
                ? "no observed file changed"
                : $"wrote {OverlayPublisher.FileList(outcome.Written)}" + (outcome.Deleted.Count > 0 ? $"; deleted {OverlayPublisher.FileList(outcome.Deleted)}" : ""));
            if (outcome.Ignored.Count > 0) Console.Out.WriteLine($"ignored {outcome.Ignored.Count} items");
            foreach (var e in outcome.Errors) Console.Error.WriteLine($"lint: {e}");
            Console.Out.WriteLine(outcome.Committed ? $"committed: {outcome.CommitMessage}" : $"not committed: {outcome.CommitNote}");
            return outcome.LintFailed ? Error : Ok;
        }
        finally
        {
            ObserverLog.Configure(previous);
            Release(mutex);
        }
    }

    // ---------------------------------------------------------------- status

    internal static string LagText(DateTime? oldestPending, DateTime? newestWrite, DateTime nowUtc, bool running)
    {
        if (oldestPending is { } pending)
        {
            var behind = Math.Max(0, (nowUtc - pending).TotalSeconds);
            return $"lag: behind, unread lines written {behind:0} s ago{(running ? "" : " (no Observer running)")}";
        }

        return newestWrite is { } w
            ? $"lag: caught up (newest spool write {w:yyyy-MM-ddTHH:mm:ssZ})"
            : "lag: caught up (no live spool files)";
    }

    public static int Status(ObserverOptions o, TextWriter output)
    {
        if (string.IsNullOrEmpty(o.SpoolDir) || string.IsNullOrEmpty(o.DbPath))
        {
            Console.Error.WriteLine("error: no spool or db path (give --spool and --db, or --mono-root)");
            return Error;
        }

        var running = Mutex.TryOpenExisting(o.MutexName, out var m);
        m?.Dispose();
        output.WriteLine($"running: {(running ? "yes" : "no")}");
        output.WriteLine($"spool: {o.SpoolDir}");
        output.WriteLine($"db: {o.DbPath}");

        var progress = new Dictionary<string, (long Offset, long Lines, long SkU, long SkM, bool Archived)>();
        SqliteConnection? db = null;
        try
        {
            if (!File.Exists(o.DbPath))
            {
                output.WriteLine("database: none yet");
            }
            else
            {
                db = ObserverDb.OpenRead(o.DbPath);
                var version = ObserverDb.UserVersion(db);
                if (version != ObserverDb.SchemaVersion)
                {
                    output.WriteLine($"database: schema {version}, this build needs {ObserverDb.SchemaVersion} (run or rebuild will recreate it)");
                    db.Dispose();
                    db = null;
                }
            }

            if (db != null)
            {
                using var c = db.CreateCommand();
                c.CommandText = "SELECT name, byte_offset, lines, skipped_unknown, skipped_malformed, archived FROM spool_progress";
                using var r = c.ExecuteReader();
                while (r.Read())
                    progress[r.GetString(0)] = (r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5) != 0);
            }

            var files = Ingestor.Enumerate(o.SpoolDir, true);
            output.WriteLine($"spool files: {files.Count(f => !f.Gz)} live, {files.Count(f => f.Gz)} archived");
            DateTime? newestWrite = null, oldestPending = null;
            foreach (var f in files)
            {
                long size;
                DateTime written = default;
                try
                {
                    size = f.Gz ? -1 : new FileInfo(f.Path).Length;
                    if (!f.Gz)
                        written = File.GetLastWriteTimeUtc(f.Path);
                }
                catch (IOException) { size = -1; }
                progress.TryGetValue(f.Key, out var p);
                var known = progress.ContainsKey(f.Key);
                var pending = !f.Gz && size > 0 && (!known || p.Offset < size);
                if (!f.Gz && size >= 0 && (newestWrite == null || written > newestWrite))
                    newestWrite = written;
                if (pending && (oldestPending == null || written < oldestPending))
                    oldestPending = written;
                var state = f.Gz ? "archived" : !known ? "new" : p.Offset >= size ? "read" : $"pending {size - p.Offset} bytes";
                output.WriteLine($"  {f.Key}: {state}" + (known ? $", offset {p.Offset}, {p.Lines} records, skipped {p.SkU} unknown {p.SkM} malformed" : ""));
            }

            // Plan §7.2: tells a stalled Observer from an NPC that isn't there.  Behind = a live spool file has lines the
            // database hasn't read; the age is counted from that file's last write.
            output.WriteLine(LagText(oldestPending, newestWrite, DateTime.UtcNow, running));

            if (db == null) return Ok;

            foreach (var t in new[] { "session", "sighting", "visit", "teleport", "use_event", "use_item", "cast_event", "entity", "verdict", "mob_sighting", "mob_spot" })
                output.WriteLine($"{t}: {ObserverDb.Count(db, t)}");
            output.WriteLine($"skipped unknown: {progress.Values.Sum(p => p.SkU)}");
            output.WriteLine($"skipped malformed: {progress.Values.Sum(p => p.SkM)}");
            output.WriteLine($"last ingest: {ObserverDb.Scalar(db, "SELECT value FROM meta WHERE key='last_ingest'") ?? "never"}");
            output.WriteLine($"last file write: {ObserverMeta.Get(db, ObserverMeta.LastWrite) ?? "never"}");
            output.WriteLine($"needs analysis: {(ObserverMeta.NeedsAnalysisFlag(db) ? "yes" : "no")}");
            output.WriteLine($"last commit: {LastCommitText(o, db)}");
            output.WriteLine($"last hour: {ObserverMeta.Get(db, ObserverMeta.LastCost) ?? "not measured yet"}");
            if (ObserverMeta.Get(db, ObserverMeta.LastMobPass) is { } mobPass) output.WriteLine($"last monster pass: {mobPass}");
            using (var vc = db.CreateCommand())
            {
                vc.CommandText = "SELECT code, COUNT(*) FROM verdict GROUP BY code ORDER BY code";
                using var vr = vc.ExecuteReader();
                var parts = new List<string>();
                while (vr.Read()) parts.Add($"{vr.GetString(0)} {vr.GetInt64(1)}");
                output.WriteLine($"verdicts: {(parts.Count == 0 ? "none" : string.Join(", ", parts))}");
            }
            return Ok;
        }
        finally
        {
            db?.Dispose();
        }
    }

    private static string LastCommitText(ObserverOptions o, SqliteConnection db)
    {
        if (!string.IsNullOrEmpty(o.MonoRoot))
        {
            var git = new GitRepo(o.MonoRoot);
            if (git.IsRepo())
            {
                var t = git.LastCommitWith("observer:");
                return t == null ? "never" : t.Value.ToString("u");
            }
        }

        return ObserverMeta.Get(db, ObserverMeta.LastCommit) ?? "never";
    }

    // ---------------------------------------------------------------- set-monoroot (deploy helper)

    /// <summary>Writes observer.monoRoot into a Global.json, keeping every other key.</summary>
    public static int SetMonoRoot(string file, string dir)
    {
        JsonObject root;
        try
        {
            root = File.Exists(file) ? (JsonNode.Parse(File.ReadAllText(file)) as JsonObject ?? new JsonObject()) : new JsonObject();
        }
        catch (JsonException e)
        {
            Console.Error.WriteLine($"error: {file} is not valid JSON: {e.Message}");
            return Error;
        }

        if (root["observer"] is not JsonObject observer)
        {
            observer = new JsonObject();
            root["observer"] = observer;
        }

        observer["monoRoot"] = dir;
        var parent = Path.GetDirectoryName(Path.GetFullPath(file));
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        var tmp = file + ".tmp";
        File.WriteAllText(tmp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        File.Move(tmp, file, true);
        Console.Out.WriteLine($"observer.monoRoot = {dir}");
        return Ok;
    }
}
