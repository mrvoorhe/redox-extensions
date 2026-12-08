using System;

namespace RedoxExtensions.WorldRecording;

public enum LaunchOutcome
{
    NotEnabled,
    NoMonoRoot,
    ExeMissing,
    AlreadyRunning,
    BackingOff,
    Launched,
    Failed,
}

/// <summary>
/// Decides when this client starts the World Observer: recording on, <c>observer.monoRoot</c> set and no Observer
/// holding the single-instance mutex.  When an Observer this client started is gone within
/// <see cref="QuickDeath"/> the next try waits <see cref="FirstBackoff"/>, doubling up to <see cref="MaxBackoff"/>;
/// the wait resets once an Observer has stayed up <see cref="StableAfter"/>.  The clock, the mutex probe and the
/// process starter are injected.  Not thread-safe.
/// </summary>
public sealed class ObserverLauncher
{
    public static readonly TimeSpan QuickDeath = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan FirstBackoff = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan StableAfter = TimeSpan.FromMinutes(10);

    private readonly Func<DateTime> _clock;
    private readonly Func<bool> _observerRunning;
    private readonly Func<string, int> _start;
    private readonly Func<int, bool> _processAlive;
    private readonly Func<bool> _exeExists;

    private int _pid;
    private DateTime _startedAt;
    private bool _watching;
    private DateTime? _nextTryAt;

    /// <param name="observerRunning">True when the Observer's mutex can be opened.</param>
    /// <param name="start">Starts the Observer with the monoRoot and returns its process id; throws when it can't.</param>
    /// <param name="processAlive">True while the process with that id still runs.</param>
    /// <param name="exeExists">True when the Observer build is installed.</param>
    public ObserverLauncher(Func<DateTime> clock, Func<bool> observerRunning, Func<string, int> start, Func<int, bool> processAlive, Func<bool> exeExists)
    {
        this._clock = clock;
        this._observerRunning = observerRunning;
        this._start = start;
        this._processAlive = processAlive;
        this._exeExists = exeExists;
    }

    /// <summary>The wait before the next launch after quick deaths; zero when there is none.</summary>
    public TimeSpan Backoff { get; private set; }

    public DateTime? LastStartedAt { get; private set; }
    public int LastPid { get; private set; }
    public string LastError { get; private set; }
    public DateTime? NextTryAt => this._nextTryAt;

    /// <summary>Watches an Observer this client started.  Call it every few seconds.</summary>
    public void Observe()
    {
        if (!this._watching)
            return;

        var now = this._clock();
        if (this._processAlive(this._pid))
        {
            if (now - this._startedAt >= StableAfter)
            {
                this.Backoff = TimeSpan.Zero;
                this._nextTryAt = null;
                this._watching = false;
            }

            return;
        }

        // Gone.  Seen now, so "within 60 s" is judged to the second we noticed.
        this._watching = false;
        var lived = now - this._startedAt;
        if (lived >= StableAfter)
        {
            this.Backoff = TimeSpan.Zero;
            this._nextTryAt = null;
        }
        else if (lived < QuickDeath)
        {
            this.GrowBackoff(now);
        }
    }

    /// <summary>Starts the Observer if it should be running and isn't.  Never throws.</summary>
    public LaunchOutcome Check(bool recordingOn, string monoRoot)
    {
        this.Observe();
        if (!recordingOn)
            return LaunchOutcome.NotEnabled;
        if (WorldRecorderSettings.IsBlank(monoRoot))
            return LaunchOutcome.NoMonoRoot;
        if (this._observerRunning())
            return LaunchOutcome.AlreadyRunning;
        if (!this._exeExists())
            return LaunchOutcome.ExeMissing;

        var now = this._clock();
        if (this._nextTryAt.HasValue && now < this._nextTryAt.Value)
            return LaunchOutcome.BackingOff;

        try
        {
            this._pid = this._start(monoRoot);
        }
        catch (Exception e)
        {
            this.LastError = e.Message;
            this.GrowBackoff(now);
            return LaunchOutcome.Failed;
        }

        this.LastError = null;
        this.LastStartedAt = now;
        this.LastPid = this._pid;
        this._startedAt = now;
        this._watching = true;
        return LaunchOutcome.Launched;
    }

    private void GrowBackoff(DateTime now)
    {
        var next = this.Backoff == TimeSpan.Zero ? FirstBackoff : TimeSpan.FromTicks(this.Backoff.Ticks * 2);
        this.Backoff = next > MaxBackoff ? MaxBackoff : next;
        this._nextTryAt = now + this.Backoff;
    }
}
