#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using RedoxExtensions.Observer;

namespace RedoxExtensions.Tests.Observer;

/// <summary>Single-instance, stop, idle exit and rebuild with real Observer processes.  The Observer uses named
/// kernel objects (a stop EventWaitHandle), which .NET supports on Windows only; it only runs there.</summary>
[TestFixture]
[Platform("Win")]
public class ProcessTests
{
    private const string NoSuchClient = "no-such-client-process-xyz";
    private ObserverSandbox _sb = null!;
    private string _mutex = "";
    private readonly List<ObserverProcess> _procs = new();

    [SetUp]
    public void SetUp()
    {
        _sb = new ObserverSandbox();
        _mutex = "Local\\RedoxObserverTest-" + Guid.NewGuid().ToString("N");
        Spool.Write(_sb.SpoolFile("2026-12-07.700.jsonl"), Spool.Session(700), Spool.Sight(1, "Rexford"));
    }

    [TearDown]
    public void TearDown()
    {
        foreach (var p in _procs) p.Dispose();
        _sb.Dispose();
    }

    private string[] Args(string command, params string[] extra)
    {
        var args = new List<string> { command, "--spool", _sb.Spool, "--db", _sb.DbPath, "--mutex-name", _mutex };
        args.AddRange(extra);
        return args.ToArray();
    }

    private ObserverProcess Start(string command, params string[] extra)
    {
        var p = new ObserverProcess(Args(command, extra));
        _procs.Add(p);
        return p;
    }

    private static bool MutexExists(string name)
    {
        if (!Mutex.TryOpenExisting(name, out var m)) return false;
        m.Dispose();
        return true;
    }

    private static bool WaitUntil(Func<bool> condition, TimeSpan timeout)
    {
        var end = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < end)
        {
            if (condition()) return true;
            Thread.Sleep(50);
        }

        return condition();
    }

    private ObserverProcess StartLongRunning()
    {
        var p = Start("run", "--idle-minutes", "600", "--client-process", NoSuchClient, "--poll-seconds", "1", "--debounce-ms", "50");
        Assert.That(WaitUntil(() => MutexExists(_mutex) || p.HasExited, TimeSpan.FromSeconds(30)), Is.True, p.Output);
        Assert.That(p.HasExited, Is.False, p.Output);
        return p;
    }

    [Test]
    public void ObserverProcessCanBeLaunchedAtAll()
    {
        Assert.That(File.Exists(ObserverProcess.DllPath), Is.True, ObserverProcess.DllPath);
        Assert.That(File.Exists(Path.ChangeExtension(ObserverProcess.DllPath, ".runtimeconfig.json")), Is.True);
        var (code, output) = ObserverProcess.Run(TimeSpan.FromSeconds(30), "analyse", "--dry-run", "--spool", _sb.Spool, "--db", Path.Combine(_sb.Root, "nodb.db"), "--mutex-name", _mutex);
        Assert.That(code, Is.EqualTo(1), output);
        Assert.That(output, Is.Not.Empty);
    }

    [Test]
    public void SecondRunExitsZeroAndTheFirstKeepsRunning()
    {
        var first = StartLongRunning();
        var second = Start("run", "--idle-minutes", "600", "--client-process", NoSuchClient);
        Assert.That(second.WaitForExit(TimeSpan.FromSeconds(30)), Is.EqualTo(0), second.Output);
        Assert.That(first.HasExited, Is.False, first.Output);
        Assert.That(MutexExists(_mutex), Is.True);
    }

    [Test]
    public void StopMakesTheRunningObserverExit()
    {
        var run = StartLongRunning();
        var (code, output) = ObserverProcess.Run(TimeSpan.FromSeconds(45), Args("stop"));
        Assert.That(code, Is.EqualTo(0), output);
        Assert.That(run.WaitForExit(TimeSpan.FromSeconds(10)), Is.EqualTo(0), run.Output);
        Assert.That(MutexExists(_mutex), Is.False);
    }

    [Test]
    public void StopWithNothingRunningExitsZero()
    {
        var (code, output) = ObserverProcess.Run(TimeSpan.FromSeconds(30), Args("stop"));
        Assert.That(code, Is.EqualTo(0), output);
    }

    [Test]
    public void IdleExitAfterTheSpoolIsRead()
    {
        var run = Start("run", "--idle-minutes", "0.02", "--client-process", NoSuchClient, "--poll-seconds", "0.2", "--debounce-ms", "50");
        Assert.That(run.WaitForExit(TimeSpan.FromSeconds(60)), Is.EqualTo(0), run.Output);

        using var db = ObserverDb.OpenRead(_sb.DbPath);
        Assert.That(ObserverDb.Count(db, "sighting"), Is.EqualTo(1), "the spool was read before it went idle");
    }

    [Test]
    public void RebuildExitsThreeWhileRunHoldsTheMutex()
    {
        var run = StartLongRunning();
        var (code, output) = ObserverProcess.Run(TimeSpan.FromSeconds(30), Args("rebuild"));
        Assert.That(code, Is.EqualTo(3), output);
        Assert.That(run.HasExited, Is.False);
    }

    [Test]
    public void RebuildAndStatusWorkWhenNothingRuns()
    {
        var (code, output) = ObserverProcess.Run(TimeSpan.FromSeconds(30), Args("rebuild"));
        Assert.That(code, Is.EqualTo(0), output);
        var (code2, status) = ObserverProcess.Run(TimeSpan.FromSeconds(30), Args("status"));
        Assert.That(code2, Is.EqualTo(0), status);
        Assert.That(status, Does.Contain("sighting: 1"));
        Assert.That(status, Does.Contain("running: no"));
    }

    [Test]
    public void StatusWorksWhileRunIsActive()
    {
        StartLongRunning();
        Assert.That(WaitUntil(() =>
        {
            var (_, s) = ObserverProcess.Run(TimeSpan.FromSeconds(30), Args("status"));
            return s.Contains("sighting: 1");
        }, TimeSpan.FromSeconds(30)), Is.True);
        var (code, status) = ObserverProcess.Run(TimeSpan.FromSeconds(30), Args("status"));
        Assert.That(code, Is.EqualTo(0));
        Assert.That(status, Does.Contain("running: yes"));
    }

    [Test]
    public void NewSpoolLinesAreIngestedWhileRunning()
    {
        StartLongRunning();
        Spool.Append(_sb.SpoolFile("2026-12-07.700.jsonl"), Spool.Sight(2, "Wexley") + "\n");
        Assert.That(WaitUntil(() =>
        {
            try
            {
                using var db = ObserverDb.OpenRead(_sb.DbPath);
                return ObserverDb.Count(db, "sighting") == 2;
            }
            catch (SqliteException)
            {
                return false;
            }
        }, TimeSpan.FromSeconds(30)), Is.True);
    }

    [Test]
    public void HooksRunAfterTheDebounceAndOnceMoreAtIdleExit()
    {
        var calls = new List<bool>();
        var services = new ObserverServices { Analysis = new Recorder(calls) };
        var o = ObserverOptions.Parse(Args("run", "--idle-minutes", "0.03", "--client-process", NoSuchClient,
            "--poll-seconds", "0.1", "--debounce-ms", "50"));
        Assert.That(ObserverCommands.Run(o, services), Is.EqualTo(0));
        Assert.That(calls, Is.EqualTo(new[] { false, true }), "one debounced pass, then the final pass");
    }

    [TestCase("0", new[] { false, false, true })]
    [TestCase("600", new[] { false, true })]
    public void DataAfterAPassWaitsForTheMinimumGap(string minSeconds, bool[] expected)
    {
        var calls = new List<bool>();
        var spool = _sb.SpoolFile("2026-12-07.700.jsonl");
        // The first pass appends a line, as a client recording on would: a second pass is due only after the gap.
        var services = new ObserverServices
        {
            Analysis = new Recorder(calls, () => { if (calls.Count == 1) Spool.Append(spool, Spool.Sight(2, "Wexley") + "\n"); }),
        };
        var o = ObserverOptions.Parse(Args("run", "--idle-minutes", "0.03", "--client-process", NoSuchClient,
            "--poll-seconds", "0.1", "--debounce-ms", "50", "--ingest-gap-ms", "50", "--min-analysis-seconds", minSeconds));
        Assert.That(ObserverCommands.Run(o, services), Is.EqualTo(0));
        Assert.That(calls, Is.EqualTo(expected));
    }

    [Test]
    public void RefreshRunsAPassInsideTheGapAndAnswersWhenDone()
    {
        var calls = new List<bool>();
        var services = new ObserverServices { Analysis = new Recorder(calls) };
        var o = ObserverOptions.Parse(Args("run", "--idle-minutes", "600", "--client-process", NoSuchClient,
            "--poll-seconds", "0.1", "--debounce-ms", "50", "--min-analysis-seconds", "600"));
        var code = -1;
        var run = new Thread(() => code = ObserverCommands.Run(o, services));
        run.Start();
        try
        {
            Assert.That(WaitUntil(() => { lock (calls) return calls.Count == 1; }, TimeSpan.FromSeconds(30)), Is.True, "the first pass");
            Spool.Append(_sb.SpoolFile("2026-12-07.700.jsonl"), Spool.Sight(2, "Wexley") + "\n");
            Thread.Sleep(500);
            lock (calls) Assert.That(calls.Count, Is.EqualTo(1), "new data waits for the gap");

            var outcome = RedoxExtensions.Nav.ObserverRefresh.Request(TimeSpan.FromSeconds(30), out _, _mutex);
            Assert.That(outcome, Is.EqualTo(RedoxExtensions.Nav.ObserverRefresh.Outcome.Refreshed));
            lock (calls) Assert.That(calls, Is.EqualTo(new[] { false, false }), "the refresh ran a pass before answering");

            // Nothing new: still answered, without a pass.
            outcome = RedoxExtensions.Nav.ObserverRefresh.Request(TimeSpan.FromSeconds(30), out _, _mutex);
            Assert.That(outcome, Is.EqualTo(RedoxExtensions.Nav.ObserverRefresh.Outcome.Refreshed));
            lock (calls) Assert.That(calls.Count, Is.EqualTo(2));
        }
        finally
        {
            ObserverCommands.Stop(o);
            run.Join(TimeSpan.FromSeconds(30));
        }

        Assert.That(code, Is.EqualTo(0));
    }

    [Test]
    public void RefreshWithNoObserverSaysSo()
    {
        var outcome = RedoxExtensions.Nav.ObserverRefresh.Request(TimeSpan.FromSeconds(5), out _, _mutex);
        Assert.That(outcome, Is.EqualTo(RedoxExtensions.Nav.ObserverRefresh.Outcome.NotRunning));
    }

    private sealed class Recorder : IAnalysisPass
    {
        private readonly List<bool> _calls;
        private readonly Action? _after;
        public Recorder(List<bool> calls, Action? after = null) { _calls = calls; _after = after; }

        public void Run(ObserverContext context)
        {
            lock (_calls) _calls.Add(context.Final);
            _after?.Invoke();
        }
    }
}
