#nullable enable
using System;
using NUnit.Framework;
using RedoxExtensions.Observer.Publishing;

namespace RedoxExtensions.Tests.Observer.Publishing;

[TestFixture]
public class LogThrottleTests
{
    private DateTime _now = new(2026, 12, 8, 9, 0, 0, DateTimeKind.Utc);

    private DateTime Clock() => _now;

    [Test]
    public void RepeatFilter_SameReasonWithOtherTimestamp_IsSkippedUntilTheIntervalPasses()
    {
        var f = new RepeatFilter(TimeSpan.FromHours(1), Clock);
        Assert.That(f.ShouldLog("last observer commit 2026-12-08 03:01:51Z is under 24 h old"), Is.True);
        _now += TimeSpan.FromMinutes(10);
        Assert.That(f.ShouldLog("last observer commit 2026-12-08 04:11:00Z is under 24 h old"), Is.False);
        _now += TimeSpan.FromMinutes(51);
        Assert.That(f.ShouldLog("last observer commit 2026-12-08 03:01:51Z is under 24 h old"), Is.True);
    }

    [Test]
    public void RepeatFilter_ChangedReason_IsLoggedAtOnce()
    {
        var f = new RepeatFilter(TimeSpan.FromHours(1), Clock);
        Assert.That(f.ShouldLog("under 24 h old"), Is.True);
        Assert.That(f.ShouldLog("nothing changed"), Is.True);
        Assert.That(f.ShouldLog("under 24 h old"), Is.True);
    }

    [Test]
    public void IngestSummary_CountsPassesAndLogsOncePerInterval()
    {
        var s = new IngestSummary(TimeSpan.FromMinutes(10), Clock);
        Assert.That(s.Add(1, 0, 0), Is.Null);
        Assert.That(s.Add(0, 0, 0), Is.Null);
        _now += TimeSpan.FromMinutes(5);
        Assert.That(s.Add(2, 0, 0), Is.Null);
        _now += TimeSpan.FromMinutes(5);
        Assert.That(s.Add(3, 0, 0), Is.EqualTo("ingested 6 records in 3 passes (0 unknown, 0 malformed skipped)"));
        Assert.That(s.Flush(), Is.Null);
    }

    [Test]
    public void IngestSummary_UnknownOrMalformed_IsLoggedAtOnceWithThePending()
    {
        var s = new IngestSummary(TimeSpan.FromMinutes(10), Clock);
        Assert.That(s.Add(1, 0, 0), Is.Null);
        Assert.That(s.Add(1, 2, 1), Is.EqualTo("ingested 2 records in 2 passes (2 unknown, 1 malformed skipped)"));
    }

    [Test]
    public void IngestSummary_Flush_ReportsTheRestOnce()
    {
        var s = new IngestSummary(TimeSpan.FromMinutes(10), Clock);
        Assert.That(s.Flush(), Is.Null);
        s.Add(4, 0, 0);
        Assert.That(s.Flush(), Is.EqualTo("ingested 4 records in 1 pass (0 unknown, 0 malformed skipped)"));
        Assert.That(s.Flush(), Is.Null);
    }
}
