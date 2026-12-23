using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;
using RedoxExtensions.Observer.Publishing;

namespace RedoxExtensions.Observer;

/// <summary>What one <see cref="ObserverLoop.Step"/> asks its caller to do.</summary>
/// <param name="Wait">How long to sleep when nothing wakes the loop.</param>
/// <param name="Exit">No client has run for the idle time and everything is read: the final pass is done.</param>
public sealed record LoopStep(TimeSpan Wait, bool Exit);

/// <summary>The work of `run` without its named events, file watcher and sleeping, so tests can drive it with their own
/// clock on any system.  One step reads what the clients appended and runs a pass when one is due.  Steps must stay
/// cheap: with monster recording on, some client appends to the spool about every second.</summary>
public sealed class ObserverLoop
{
    /// <summary>Listing processes is slow next to everything else in a step, and only the idle exit needs it.</summary>
    public static readonly TimeSpan ClientCheckInterval = TimeSpan.FromSeconds(10);

    /// <summary>Files become archivable once a day.</summary>
    public static readonly TimeSpan ArchiveInterval = TimeSpan.FromMinutes(10);

    /// <summary>The debounce waits for a quiet moment, but with monsters recorded there may never be one.</summary>
    public static readonly TimeSpan MaxDebounce = TimeSpan.FromMinutes(1);

    public static readonly TimeSpan PerfInterval = TimeSpan.FromHours(1);

    private readonly ObserverOptions _o;
    private readonly ObserverServices _services;
    private readonly SqliteConnection _db;
    private readonly Ingestor _ingestor;
    private readonly Func<bool> _clientRunning;
    private readonly Func<DateTime> _now;
    private readonly TimeSpan _debounce, _minPassGap, _idle, _poll;
    private readonly IngestSummary _summary;
    private readonly RepeatFilter _errorRepeats;

    private DateTime? _lastPass; // the first pass is not held back
    private DateTime _lastClient, _lastChange, _dirtySince, _nextClientCheck, _nextArchive, _perfSince;
    private TimeSpan _perfCpu;
    private int _perfSteps, _perfPasses;
    private double _perfPassMs;
    private bool _clientAlive;
    private bool _worldDirty, _mobsDirty;
    private bool _first = true;

    public ObserverLoop(ObserverOptions o, ObserverServices services, SqliteConnection db, Func<bool> clientRunning)
    {
        _o = o;
        _services = services;
        _db = db;
        _ingestor = new Ingestor(db, o.SpoolDir!);
        _clientRunning = clientRunning;
        _now = services.NowUtc;
        _debounce = TimeSpan.FromMilliseconds(o.DebounceMs);
        _minPassGap = TimeSpan.FromSeconds(o.MinAnalysisSeconds);
        _idle = TimeSpan.FromMinutes(o.IdleMinutes);
        _poll = TimeSpan.FromSeconds(o.PollSeconds);
        _summary = new IngestSummary(TimeSpan.FromMinutes(10), _now);
        _errorRepeats = new RepeatFilter(TimeSpan.FromHours(1), _now);
        var now = _now();
        _lastClient = _lastChange = _dirtySince = _perfSince = now;
        _nextClientCheck = _nextArchive = DateTime.MinValue;
        _perfCpu = Environment.CpuUsage.TotalTime;
        _worldDirty = ObserverMeta.NeedsAnalysisFlag(db);
        _mobsDirty = Ingestor.HasPendingMobWork(db);
        if (_worldDirty || _mobsDirty) // an earlier run ingested lines it never got to analyse
            ObserverLog.Write("the previous run left data unanalysed: analysing after the debounce");
    }

    public Ingestor Ingestor => _ingestor;

    private bool Dirty => _worldDirty || _mobsDirty;

    /// <param name="refresh">A `refresh` waits for an answer: anything new is analysed now, whatever the debounce and the
    /// minimum gap say.</param>
    public LoopStep Step(bool refresh)
    {
        _perfSteps++;
        var result = _ingestor.IngestAll(false);
        foreach (var err in result.Errors)
            if (_errorRepeats.ShouldLog(err)) ObserverLog.Write($"ingest error: {err}");
        if (result.Records + result.SkippedUnknown + result.SkippedMalformed > 0)
        {
            _lastChange = _now();
            if (!Dirty) _dirtySince = _lastChange;
            if (result.MobRecords > 0) _mobsDirty = true;
            if (result.VisitRecords > 0) _mobsDirty = true; // a spot's visit count
            if (result.Records > result.MobRecords && !_worldDirty)
            {
                _worldDirty = true;
                ObserverMeta.SetNeedsAnalysis(_db, true);
            }

            var line = _summary.Add(result.Records, result.SkippedUnknown, result.SkippedMalformed);
            if (line != null) ObserverLog.Write(line);
        }

        if (result.FilesTouched > 0 || _first)
            WriteReadState();
        _first = false;

        var now = _now();
        if (now >= _nextArchive)
        {
            _nextArchive = now + ArchiveInterval;
            foreach (var name in Archiver.Run(_db, _o.SpoolDir!, _services.Today()))
                ObserverLog.Write($"archived {name}");
        }

        CheckClient(now, false);

        var passDue = _lastPass == null || now - _lastPass.Value >= _minPassGap;
        if (Dirty && (refresh || (UntilSettled(now) <= TimeSpan.Zero && passDue)))
        {
            if (refresh) ObserverLog.Write("refresh requested: analysing now");
            Pass(final: false);
            WriteReadState();
            _lastPass = now = _now();
        }

        if (now - _perfSince >= PerfInterval) LogPerf(now);

        if (!_clientAlive && now - _lastClient >= _idle && result.Failed == 0)
        {
            CheckClient(now, true); // the last answer may be some seconds old
            if (!_clientAlive)
            {
                FlushSummary();
                ObserverLog.Write("no client running and the spool is fully read: final pass, exiting");
                Pass(final: true);
                LogPerf(_now());
                return new LoopStep(TimeSpan.Zero, true);
            }
        }

        var wait = _poll;
        if (Dirty)
        {
            var untilPass = UntilSettled(now);
            if (_lastPass != null && _minPassGap - (now - _lastPass.Value) > untilPass)
                untilPass = _minPassGap - (now - _lastPass.Value);
            wait = Min(wait, untilPass);
        }

        if (!_clientAlive) wait = Min(wait, _idle - (now - _lastClient));
        if (wait < TimeSpan.FromMilliseconds(5)) wait = TimeSpan.FromMilliseconds(5);
        return new LoopStep(wait, false);
    }

    /// <summary>`stop`: logs what was only being counted.</summary>
    public void Stopped()
    {
        FlushSummary();
        LogPerf(_now());
    }

    /// <summary>Time left until the new data has been quiet for the debounce, or has waited <see cref="MaxDebounce"/>.</summary>
    private TimeSpan UntilSettled(DateTime now) => Min(_debounce - (now - _lastChange), MaxDebounce - (now - _dirtySince));

    private void FlushSummary()
    {
        if (_summary.Flush() is { } rest) ObserverLog.Write(rest);
    }

    private void CheckClient(DateTime now, bool force)
    {
        if (force || now >= _nextClientCheck)
        {
            _nextClientCheck = now + Min(ClientCheckInterval, _poll);
            _clientAlive = _clientRunning();
        }

        if (_clientAlive) _lastClient = now;
    }

    private void Pass(bool final)
    {
        var sw = Stopwatch.StartNew();
        var context = new ObserverContext(_o, _db, final, World: _worldDirty || final, Mobs: _mobsDirty || final);
        try
        {
            _services.Analysis.Run(context);
            _services.Publisher.Publish(context);
        }
        catch (Exception e)
        {
            ObserverLog.Write($"analysis/publish failed: {e.Message}");
        }

        _worldDirty = _mobsDirty = false;
        _perfPasses++;
        _perfPassMs += sw.Elapsed.TotalMilliseconds;
    }

    /// <summary>One log line an hour (and a <c>meta</c> row for `status`): what the Observer itself costs.</summary>
    private void LogPerf(DateTime now)
    {
        var wall = now - _perfSince;
        var cpu = Environment.CpuUsage.TotalTime;
        if (wall > TimeSpan.Zero)
        {
            var used = cpu - _perfCpu;
            var line = string.Create(CultureInfo.InvariantCulture,
                $"cost: {used.TotalSeconds:0.0} s of CPU in {wall.TotalMinutes:0} min ({100 * used.TotalSeconds / wall.TotalSeconds:0.00}% of a core), " +
                $"{_perfSteps} reads of the spool, {_perfPasses} passes taking {_perfPassMs:0} ms, {Environment.WorkingSet / 1048576} MB");
            ObserverLog.Write(line);
            ObserverMeta.Set(_db, ObserverMeta.LastCost, $"{now:yyyy-MM-ddTHH:mm:ssZ} {line}");
        }

        _perfSince = now;
        _perfCpu = cpu;
        _perfSteps = _perfPasses = 0;
        _perfPassMs = 0;
    }

    private void WriteReadState()
    {
        try { ReadState.Write(_o.SpoolDir!, _db, DateTime.UtcNow); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { ObserverLog.Write($"could not write {ReadState.FileName}: {e.Message}"); }
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
