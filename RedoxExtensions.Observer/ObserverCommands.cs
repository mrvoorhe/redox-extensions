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
        if (rebuilt) Log("schema changed: database rebuilt from the spool");
        var ingestor = new Ingestor(db, o.SpoolDir!);

        using var changed = new AutoResetEvent(true);
        using var watcher = new FileSystemWatcher(o.SpoolDir!) { IncludeSubdirectories = false, EnableRaisingEvents = false };
        watcher.Changed += (_, _) => changed.Set();
        watcher.Created += (_, _) => changed.Set();
        watcher.Renamed += (_, _) => changed.Set();
        try { watcher.EnableRaisingEvents = true; }
        catch (Exception e) when (e is IOException or ArgumentException) { Log($"watcher unavailable, polling only: {e.Message}"); }

        var debounce = TimeSpan.FromMilliseconds(o.DebounceMs);
        var minPassGap = TimeSpan.FromSeconds(o.MinAnalysisSeconds);
        DateTime? lastPass = null; // the first pass is not held back
        var idle = TimeSpan.FromMinutes(o.IdleMinutes);
        var poll = TimeSpan.FromSeconds(o.PollSeconds);
        var lastClient = DateTime.UtcNow;
        var lastChange = DateTime.UtcNow;
        var dirty = false;
        Log($"observer running: spool {o.SpoolDir}, db {o.DbPath}, " +
            (string.IsNullOrEmpty(o.MonoRoot) ? "no mono repo root: publishing is off" : $"publishing to {o.MonoRoot} (server {o.Server}, autocommit {(o.AutoCommit ? "on" : "off")})"));
        if (ObserverMeta.NeedsAnalysisFlag(db))
        {
            dirty = true; // an earlier run ingested lines it never got to analyse
            Log("the previous run left data unanalysed: analysing after the debounce");
        }

        var first = true;
        var summary = new IngestSummary(TimeSpan.FromMinutes(10));
        var errorRepeats = new RepeatFilter(TimeSpan.FromHours(1));
        var refreshing = false; // a request taken by the wait below, not yet answered
        while (true)
        {
            // Take the request before reading the spool, so the pass that answers it has everything sent before it.
            if (refreshRequest.WaitOne(0)) refreshing = true;
            var result = ingestor.IngestAll(false);
            foreach (var err in result.Errors)
                if (errorRepeats.ShouldLog(err)) Log($"ingest error: {err}");
            if (result.Records + result.SkippedUnknown + result.SkippedMalformed > 0)
            {
                dirty = true;
                lastChange = DateTime.UtcNow;
                ObserverMeta.SetNeedsAnalysis(db, true);
                var line = summary.Add(result.Records, result.SkippedUnknown, result.SkippedMalformed);
                if (line != null) Log(line);
            }

            if (result.FilesTouched > 0 || first)
                WriteReadState(o, db);
            first = false;

            foreach (var name in Archiver.Run(db, o.SpoolDir!, services.Today()))
                Log($"archived {name}");

            var clientAlive = ClientRunning(o.ClientProcess);
            var now = DateTime.UtcNow;
            if (clientAlive) lastClient = now;

            var passDue = lastPass == null || now - lastPass.Value >= minPassGap;
            if (dirty && (refreshing || (now - lastChange >= debounce && passDue)))
            {
                if (refreshing) Log("refresh requested: analysing now");
                CallHooks(services, new ObserverContext(o, db, false));
                WriteReadState(o, db);
                dirty = false;
                lastPass = DateTime.UtcNow;
            }

            if (refreshing)
            {
                // A request that came in during the pass needs a read and a pass of its own before anyone is answered.
                if (refreshRequest.WaitOne(0)) continue;
                refreshAnswer.Set();
                refreshing = false;
            }

            if (!clientAlive && now - lastClient >= idle && result.Failed == 0)
            {
                if (summary.Flush() is { } rest) Log(rest);
                Log("no client running and the spool is fully read: final pass, exiting");
                CallHooks(services, new ObserverContext(o, db, true));
                return Ok;
            }

            var wait = poll;
            if (dirty)
            {
                var untilPass = debounce - (now - lastChange);
                if (lastPass != null && minPassGap - (now - lastPass.Value) > untilPass)
                    untilPass = minPassGap - (now - lastPass.Value);
                wait = Min(wait, untilPass);
            }
            if (!clientAlive) wait = Min(wait, idle - (now - lastClient));
            if (wait < TimeSpan.FromMilliseconds(5)) wait = TimeSpan.FromMilliseconds(5);

            var woke = WaitHandle.WaitAny(new WaitHandle[] { stop, changed, refreshRequest }, wait);
            if (woke == 0)
            {
                if (summary.Flush() is { } rest) Log(rest);
                Log("stop requested, exiting");
                return Ok;
            }

            if (woke == 2) refreshing = true; // the wait took the (auto-reset) request
        }
    }

    private static void WriteReadState(ObserverOptions o, SqliteConnection db)
    {
        try { ReadState.Write(o.SpoolDir!, db, DateTime.UtcNow); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log($"could not write {ReadState.FileName}: {e.Message}"); }
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private static bool ClientRunning(string name)
    {
        var procs = Process.GetProcessesByName(name);
        try { return procs.Length > 0; }
        finally { foreach (var p in procs) p.Dispose(); }
    }

    private static void CallHooks(ObserverServices services, ObserverContext context)
    {
        try
        {
            services.Analysis.Run(context);
            services.Publisher.Publish(context);
        }
        catch (Exception e)
        {
            Log($"analysis/publish failed: {e.Message}");
        }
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
                : $"wrote {string.Join(", ", outcome.Written)}" + (outcome.Deleted.Count > 0 ? $"; deleted {string.Join(", ", outcome.Deleted)}" : ""));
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
