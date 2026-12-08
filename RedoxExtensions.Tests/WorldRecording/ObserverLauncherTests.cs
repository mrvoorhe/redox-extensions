using System;
using System.Collections.Generic;

using NUnit.Framework;

using RedoxExtensions.WorldRecording;

namespace RedoxExtensions.Tests.WorldRecording;

[TestFixture]
public class ObserverLauncherTests
{
    private DateTime _now;
    private bool _mutex;
    private bool _exe;
    private readonly HashSet<int> _alive = new();
    private readonly List<string> _starts = new();
    private int _nextPid;
    private bool _startThrows;
    private ObserverLauncher _launcher;

    [SetUp]
    public void SetUp()
    {
        this._now = new DateTime(2026, 12, 1, 18, 0, 0, DateTimeKind.Utc);
        this._mutex = false;
        this._exe = true;
        this._nextPid = 100;
        this._starts.Clear();
        this._alive.Clear();
        this._startThrows = false;
        this._launcher = new ObserverLauncher(
            () => this._now,
            () => this._mutex,
            monoRoot =>
            {
                if (this._startThrows)
                    throw new InvalidOperationException("denied");
                this._starts.Add(monoRoot);
                this._alive.Add(++this._nextPid);
                return this._nextPid;
            },
            pid => this._alive.Contains(pid),
            () => this._exe);
    }

    private void Advance(TimeSpan by) => this._now += by;

    [Test]
    public void LaunchesWhenOnConfiguredAndNoObserverHoldsTheMutex()
    {
        Assert.That(this._launcher.Check(true, "X:\\mono"), Is.EqualTo(LaunchOutcome.Launched));
        Assert.That(this._starts, Is.EqualTo(new[] { "X:\\mono" }));
        Assert.That(this._launcher.LastPid, Is.EqualTo(101));
        Assert.That(this._launcher.LastStartedAt, Is.EqualTo(this._now));
    }

    [Test]
    public void DoesNothingWhenOffWithoutMonoRootOrWhenAnObserverRuns()
    {
        Assert.That(this._launcher.Check(false, "m"), Is.EqualTo(LaunchOutcome.NotEnabled));
        Assert.That(this._launcher.Check(true, null), Is.EqualTo(LaunchOutcome.NoMonoRoot));
        Assert.That(this._launcher.Check(true, "  "), Is.EqualTo(LaunchOutcome.NoMonoRoot));
        this._mutex = true;
        Assert.That(this._launcher.Check(true, "m"), Is.EqualTo(LaunchOutcome.AlreadyRunning));
        this._mutex = false;
        this._exe = false;
        Assert.That(this._launcher.Check(true, "m"), Is.EqualTo(LaunchOutcome.ExeMissing));
        Assert.That(this._starts, Is.Empty);
    }

    [Test]
    public void BackoffIsOneMinuteThenDoublesUpToThirty()
    {
        var expected = new[] { 1, 2, 4, 8, 16, 30, 30 };
        foreach (var minutes in expected)
        {
            Assert.That(this._launcher.Check(true, "m"), Is.EqualTo(LaunchOutcome.Launched));
            var pid = this._launcher.LastPid;
            this.Advance(TimeSpan.FromSeconds(10));
            this._alive.Remove(pid);
            this._launcher.Observe();

            Assert.That(this._launcher.Backoff, Is.EqualTo(TimeSpan.FromMinutes(minutes)));
            Assert.That(this._launcher.Check(true, "m"), Is.EqualTo(LaunchOutcome.BackingOff));
            this.Advance(TimeSpan.FromMinutes(minutes) - TimeSpan.FromSeconds(1));
            Assert.That(this._launcher.Check(true, "m"), Is.EqualTo(LaunchOutcome.BackingOff));
            this.Advance(TimeSpan.FromSeconds(1));
        }
    }

    [Test]
    public void ObserverThatLivesPastAMinuteAndExitsDoesNotBackOff()
    {
        this._launcher.Check(true, "m");
        this.Advance(TimeSpan.FromSeconds(61));
        this._alive.Clear();

        Assert.That(this._launcher.Check(true, "m"), Is.EqualTo(LaunchOutcome.Launched));
        Assert.That(this._launcher.Backoff, Is.EqualTo(TimeSpan.Zero));
    }

    [Test]
    public void BackoffResetsOnceAnObserverStaysUpTenMinutes()
    {
        this._launcher.Check(true, "m");
        this.Advance(TimeSpan.FromSeconds(5));
        this._alive.Clear();
        this._launcher.Observe();
        this.Advance(TimeSpan.FromMinutes(1));
        Assert.That(this._launcher.Check(true, "m"), Is.EqualTo(LaunchOutcome.Launched));
        this._alive.Clear();
        this._launcher.Observe();
        Assert.That(this._launcher.Backoff, Is.EqualTo(TimeSpan.FromMinutes(2)));
        this.Advance(TimeSpan.FromMinutes(2));
        Assert.That(this._launcher.Check(true, "m"), Is.EqualTo(LaunchOutcome.Launched));

        this._mutex = true;
        this.Advance(TimeSpan.FromMinutes(9));
        this._launcher.Observe();
        Assert.That(this._launcher.Backoff, Is.EqualTo(TimeSpan.FromMinutes(2)));
        this.Advance(TimeSpan.FromMinutes(1.1));
        this._launcher.Observe();

        Assert.That(this._launcher.Backoff, Is.EqualTo(TimeSpan.Zero));
        this._alive.Clear();
        this._mutex = false;
        Assert.That(this._launcher.Check(true, "m"), Is.EqualTo(LaunchOutcome.Launched));
        this._alive.Clear();
        this._launcher.Observe();
        Assert.That(this._launcher.Backoff, Is.EqualTo(TimeSpan.FromMinutes(1)));
    }

    [Test]
    public void AFailedStartCountsAsAQuickDeath()
    {
        this._startThrows = true;

        Assert.That(this._launcher.Check(true, "m"), Is.EqualTo(LaunchOutcome.Failed));
        Assert.That(this._launcher.LastError, Is.EqualTo("denied"));
        Assert.That(this._launcher.Backoff, Is.EqualTo(TimeSpan.FromMinutes(1)));
        Assert.That(this._launcher.Check(true, "m"), Is.EqualTo(LaunchOutcome.BackingOff));
        this._startThrows = false;
        this.Advance(TimeSpan.FromMinutes(1));
        Assert.That(this._launcher.Check(true, "m"), Is.EqualTo(LaunchOutcome.Launched));
        Assert.That(this._launcher.LastError, Is.Null);
    }

    [Test]
    public void ObserverStartedByAnotherClientIsLeftAlone()
    {
        this._mutex = true;
        this._launcher.Check(true, "m");
        this.Advance(TimeSpan.FromMinutes(5));

        Assert.That(this._launcher.Check(true, "m"), Is.EqualTo(LaunchOutcome.AlreadyRunning));
        Assert.That(this._launcher.Backoff, Is.EqualTo(TimeSpan.Zero));
        Assert.That(this._launcher.LastStartedAt, Is.Null);
    }

    [Test]
    public void ObserverArgumentsQuotePaths()
    {
        Assert.That(ObserverProcess.Arguments("C:\\a b\\spool", "X:\\mono\\"), Is.EqualTo("run --spool \"C:\\a b\\spool\" --mono-root \"X:\\mono\""));
    }
}
