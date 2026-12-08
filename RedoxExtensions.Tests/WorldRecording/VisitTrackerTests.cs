using System;
using System.Collections.Generic;
using System.Linq;

using NUnit.Framework;

using RedoxExtensions.WorldRecording;

namespace RedoxExtensions.Tests.WorldRecording;

[TestFixture]
public class VisitTrackerTests
{
    private static readonly DateTime T0 = new DateTime(2026, 12, 1, 18, 0, 0, DateTimeKind.Utc);

    private static Pos Out(double x, double y, uint lb = 0xDA55) => new Pos((lb << 16) | 0x001D, x, y, 0);

    private static Pos In(uint cellLow, uint lb = 0x01A3) => new Pos((lb << 16) | cellLow, 0, 0, 0);

    [Test]
    public void FirstSampleStartsAVisitAndWritesNothing()
    {
        var t = new VisitTracker();

        Assert.That(t.Sample(T0, Out(1, 1)), Is.Empty);
        Assert.That(t.IsOpen, Is.True);
        Assert.That(t.Started, Is.EqualTo(1));
    }

    [Test]
    public void LandblockChangeEndsTheVisitWithLeaveAndStartsAnother()
    {
        var t = new VisitTracker();
        t.Sample(T0, Out(30, 50));

        var records = t.Sample(T0.AddSeconds(10), Out(5, 5, 0xDA56));

        Assert.That(records, Has.Count.EqualTo(1));
        Assert.That(records[0]["lb"], Is.EqualTo("DA55"));
        Assert.That(records[0]["leave"], Is.EqualTo(WorldRecordJson.Iso(T0.AddSeconds(10))));
        Assert.That(records[0]["enter"], Is.EqualTo(WorldRecordJson.Iso(T0)));
        Assert.That(((List<int[]>)records[0]["grid"]).Single(), Is.EqualTo(new[] { 1, 2 }));
        Assert.That(t.Started, Is.EqualTo(2));
    }

    [Test]
    public void MovingBetweenOutdoorsAndIndoorsInOneLandblockIsANewVisit()
    {
        var t = new VisitTracker();
        t.Sample(T0, Out(1, 1, 0x01A3));

        var records = t.Sample(T0.AddSeconds(5), In(0x0100));
        Assert.That(records, Has.Count.EqualTo(1));
        Assert.That(records[0]["indoor"], Is.False);

        records = t.Sample(T0.AddSeconds(8), Out(1, 1, 0x01A3));
        Assert.That(records, Has.Count.EqualTo(1));
        Assert.That(records[0]["indoor"], Is.True);
        Assert.That((List<string>)records[0]["cells"], Is.EqualTo(new[] { "01A30100" }));
        Assert.That(((List<int[]>)records[0]["grid"]), Is.Empty);
    }

    [Test]
    public void CellLowWord0x00FFIsOutdoorAnd0x0100IsIndoor()
    {
        Assert.That(In(0x00FF).Indoor, Is.False);
        Assert.That(In(0x0100).Indoor, Is.True);
    }

    [Test]
    public void CellsAndGridAreSortedAndDeduplicated()
    {
        var t = new VisitTracker();
        t.Sample(T0, In(0x027D));
        t.Sample(T0.AddSeconds(1), In(0x022B));
        t.Sample(T0.AddSeconds(2), In(0x027D));
        var end = t.End(T0.AddSeconds(3));
        Assert.That((List<string>)end["cells"], Is.EqualTo(new[] { "01A3022B", "01A3027D" }));

        var u = new VisitTracker();
        u.Sample(T0, Out(80, 100));
        u.Sample(T0.AddSeconds(1), Out(5, 130));
        u.Sample(T0.AddSeconds(2), Out(5, 100));
        u.Sample(T0.AddSeconds(3), Out(6, 101));
        var grid = (List<int[]>)u.End(T0.AddSeconds(4))["grid"];
        Assert.That(grid.Select(g => g[0] + "," + g[1]), Is.EqualTo(new[] { "0,4", "0,5", "3,4" }));
    }

    [Test]
    public void CumulativeRecordsComeEverySixtySecondsAndCarryTheWholeVisit()
    {
        // Moving within the first square only: nothing new to write, so the 60 s rule alone applies.
        var t = new VisitTracker();
        t.Sample(T0, Out(1, 1));
        Assert.That(t.Sample(T0.AddSeconds(5), Out(1, 1)), Has.Count.EqualTo(1), "the landing square");
        Assert.That(t.Sample(T0.AddSeconds(64), Out(20, 1)), Is.Empty);

        var first = t.Sample(T0.AddSeconds(65), Out(2, 2)).Single();
        Assert.That(first["leave"], Is.Null);
        Assert.That(((List<int[]>)first["grid"]).Count, Is.EqualTo(1));
        Assert.That(t.Sample(T0.AddSeconds(100), Out(3, 3)), Is.Empty);

        var second = t.Sample(T0.AddSeconds(125), Out(4, 4)).Single();
        Assert.That(second["leave"], Is.Null);
        Assert.That(second["enter"], Is.EqualTo(first["enter"]));
    }

    [Test]
    public void ANewSquareOrCellIsWrittenWithinFiveSeconds()
    {
        var t = new VisitTracker();
        t.Sample(T0, Out(1, 1));

        // The landing square itself is written 5 s after arriving.
        Assert.That(t.Sample(T0.AddSeconds(4), Out(2, 2)), Is.Empty);
        var landing = t.Sample(T0.AddSeconds(5), Out(2, 2)).Single();
        Assert.That(((List<int[]>)landing["grid"]).Count, Is.EqualTo(1));

        // A new square: written at most every 5 s, with the whole visit so far.
        Assert.That(t.Sample(T0.AddSeconds(7), Out(30, 1)), Is.Empty);
        var walked = t.Sample(T0.AddSeconds(10), Out(54, 1)).Single();
        Assert.That(((List<int[]>)walked["grid"]).Count, Is.EqualTo(3));
        Assert.That(t.Sample(T0.AddSeconds(30), Out(54, 2)), Is.Empty, "same square: nothing new");

        var indoor = new VisitTracker();
        indoor.Sample(T0, In(0x022B));
        Assert.That(indoor.Sample(T0.AddSeconds(5), In(0x022B)), Has.Count.EqualTo(1));
        Assert.That(indoor.Sample(T0.AddSeconds(10), In(0x022B)), Is.Empty);
        Assert.That(indoor.Sample(T0.AddSeconds(11), In(0x027D)), Has.Count.EqualTo(1));
    }

    [Test]
    public void PeriodicRecordsContinueWithoutAPosition()
    {
        var t = new VisitTracker();
        t.Sample(T0, Out(1, 1));

        Assert.That(t.Sample(T0.AddSeconds(61), null), Has.Count.EqualTo(1));
    }

    [Test]
    public void EndClosesTheVisitOnceAndTheNextSampleStartsANewOne()
    {
        var t = new VisitTracker();
        t.Sample(T0, Out(1, 1));

        var end = t.End(T0.AddSeconds(7));
        Assert.That(end["leave"], Is.EqualTo(WorldRecordJson.Iso(T0.AddSeconds(7))));
        Assert.That(t.End(T0.AddSeconds(8)), Is.Null);
        Assert.That(t.IsOpen, Is.False);

        t.Sample(T0.AddSeconds(20), Out(1, 1));
        Assert.That(t.Started, Is.EqualTo(2));
    }

    [Test]
    public void CellZeroIsIgnored()
    {
        var t = new VisitTracker();

        Assert.That(t.Sample(T0, new Pos(0, 0, 0, 0)), Is.Empty);
        Assert.That(t.IsOpen, Is.False);
    }
}
