using System;
using System.Collections.Generic;

using NUnit.Framework;

using RedoxExtensions.WorldRecording;

namespace RedoxExtensions.Tests.WorldRecording;

[TestFixture]
public class PortalTrackerTests
{
    private static readonly DateTime T0 = new DateTime(2026, 12, 1, 18, 0, 0, DateTimeKind.Utc);
    private static readonly Pos From = new Pos(0xDA55001D, 83.2, 105.3, 20);

    private static Pos Land(double x, double y = 0, uint cell = 0x00070145) => new Pos(cell, x, y, 0.01);

    private static Dictionary<string, object> Use(DateTime t) => WorldRecordJson.Use(t, 1, 2, "Shoushi Portal", "Portal", From);

    private static double ToX(Dictionary<string, object> record) => (double)((Dictionary<string, object>)record["to"])["x"];

    private static DateTime S(double seconds) => T0.AddSeconds(seconds);

    [Test]
    public void ViaIsTheLastUseWithinTenSecondsBeforeEntering()
    {
        var t = new PortalTracker();
        t.NoteUse(T0, Use(T0));
        t.Enter(S(10), From);
        t.Sample(S(11), Land(70));
        t.Sample(S(11.5), Land(70));
        var record = t.Exit(S(12));

        var via = (Dictionary<string, object>)record["via"];
        Assert.That(via["type"], Is.EqualTo("use"));
        Assert.That(via.ContainsKey("v"), Is.False);
    }

    [Test]
    public void ViaIsNullWhenTheUseIsOlderThanTenSeconds()
    {
        var t = new PortalTracker();
        t.NoteUse(T0, Use(T0));
        t.Enter(S(10.5), From);
        t.Sample(S(11), Land(70));
        t.Sample(S(11.5), Land(70));

        Assert.That(t.Exit(S(12))["via"], Is.Null);
    }

    [Test]
    public void LandingIsTheFirstJumpedSampleAndSettlesWhenTheNextOneIsStill()
    {
        var t = new PortalTracker();
        t.Enter(S(0), From);

        Assert.That(t.Sample(S(0.5), From), Is.Null, "still at the old spot");
        Assert.That(t.Sample(S(1.0), Land(70.0)), Is.Null);
        Assert.That(t.Sample(S(1.3), Land(70.0)), Is.Null, "less than 0.5 s later");
        Assert.That(t.Sample(S(1.5), Land(70.1)), Is.Null, "decided, but the exit hasn't arrived");
        var record = t.Exit(S(4));

        Assert.That(record["settled"], Is.EqualTo(true));
        Assert.That(ToX(record), Is.EqualTo(70.0));
        Assert.That(((Dictionary<string, object>)record["from"])["cell"], Is.EqualTo("DA55001D"));
        Assert.That(record["enter"], Is.EqualTo(WorldRecordJson.Iso(S(0))));
        Assert.That(record["exit"], Is.EqualTo(WorldRecordJson.Iso(S(4))));
        Assert.That(record["t"], Is.EqualTo(WorldRecordJson.Iso(S(4))));
        Assert.That(t.Written, Is.EqualTo(1));
        Assert.That(t.Pending, Is.False);
    }

    [Test]
    public void CharacterWalkingAwayTwoSecondsAfterLandingBeforeTheExitEventStillSettlesAtTheLanding()
    {
        var t = new PortalTracker();
        t.Enter(S(0), From);
        t.Sample(S(1.0), Land(70, -80));
        t.Sample(S(1.5), Land(70, -80));
        t.Sample(S(2.0), Land(70, -80));
        t.Sample(S(3.5), Land(99.7, -67));
        t.Sample(S(4.0), Land(99.8, -54));

        var record = t.Exit(S(5));

        Assert.That(record["settled"], Is.EqualTo(true));
        Assert.That(ToX(record), Is.EqualTo(70.0));
    }

    [Test]
    public void CharacterWalkedOffAtOnceIsUnsettledButStillAtTheFirstJumpedSample()
    {
        var t = new PortalTracker();
        t.Enter(S(0), From);
        t.Sample(S(1.0), Land(70));
        t.Sample(S(1.5), Land(75));
        t.Sample(S(2.0), Land(85));
        var record = t.Exit(S(4));

        Assert.That(record["settled"], Is.EqualTo(false));
        Assert.That(ToX(record), Is.EqualTo(70.0));
    }

    [Test]
    public void ALandingStillMovingCanSettleOnTheNextSample()
    {
        var t = new PortalTracker();
        t.Enter(S(0), From);
        t.Sample(S(1.0), Land(70));
        t.Sample(S(1.5), Land(72));
        t.Sample(S(2.0), Land(72.05));
        var record = t.Exit(S(3));

        Assert.That(record["settled"], Is.EqualTo(true));
        Assert.That(ToX(record), Is.EqualTo(70.0));
    }

    [Test]
    public void AChangeOfLandblockIsAJumpEvenWhenClose()
    {
        var t = new PortalTracker();
        t.Enter(S(0), new Pos(0x01A30010, 191, 5, 0));
        t.Sample(S(1), new Pos(0x01A40010, 1, 5, 0));
        t.Sample(S(1.5), new Pos(0x01A40010, 1, 5, 0));

        Assert.That(t.Exit(S(2))["settled"], Is.EqualTo(true));
    }

    [Test]
    public void AChangeOfCellAtTheLandingIsNotSettled()
    {
        var t = new PortalTracker();
        t.Enter(S(0), From);
        t.Sample(S(1), Land(70, 0, 0x00070145));
        t.Sample(S(1.5), Land(70, 0, 0x00070146));
        t.Sample(S(2.0), Land(70, 0, 0x00070147));

        Assert.That(t.Exit(S(3))["settled"], Is.EqualTo(false));
    }

    [Test]
    public void NoJumpFallsBackToTheFirstSampleAfterExitThirtySecondsLaterUnsettled()
    {
        var t = new PortalTracker();
        t.Enter(S(0), From);
        t.Sample(S(1), new Pos(From.Cell, 85, 106, 20));
        Assert.That(t.Exit(S(3)), Is.Null);
        Assert.That(t.Sample(S(3.5), new Pos(From.Cell, 90, 106, 20)), Is.Null);
        for (var s = 4; s < 33; s++)
            Assert.That(t.Sample(S(s), new Pos(From.Cell, 90, 106 + (s % 2), 20)), Is.Null);

        var record = t.Sample(S(33), new Pos(From.Cell, 91, 106, 20));

        Assert.That(record["settled"], Is.EqualTo(false));
        Assert.That(ToX(record), Is.EqualTo(90.0));
        Assert.That(record["exit"], Is.EqualTo(WorldRecordJson.Iso(S(3))));
    }

    [Test]
    public void UnsettledWithNoSampleHasNoTo()
    {
        var t = new PortalTracker();
        t.Enter(S(0), From);
        t.Exit(S(2));

        var record = t.Sample(S(33), null);

        Assert.That(record["settled"], Is.EqualTo(false));
        Assert.That(record["to"], Is.Null);
    }

    [Test]
    public void EnteringAgainBeforeItIsDecidedWritesThePreviousOneUnsettledAtTheFirstJumpedSample()
    {
        var t = new PortalTracker();
        t.Enter(S(0), From);
        t.Exit(S(1));
        t.Sample(S(1.1), Land(70));

        var pending = t.Enter(S(1.3), Land(95));

        Assert.That(pending["settled"], Is.EqualTo(false));
        Assert.That(ToX(pending), Is.EqualTo(70.0));
        Assert.That(t.InPortalSpace, Is.True);
    }

    [Test]
    public void InPortalSpaceFollowsEnterAndExitAndStrayExitsAreIgnored()
    {
        var t = new PortalTracker();
        Assert.That(t.Exit(T0), Is.Null);
        Assert.That(t.Settling, Is.False);

        t.Enter(T0, From);
        Assert.That(t.InPortalSpace, Is.True);
        t.Exit(S(1));
        Assert.That(t.InPortalSpace, Is.False);
        Assert.That(t.Settling, Is.True);
    }

    [Test]
    public void AbandonedBeforeTheExitWritesNothing()
    {
        var t = new PortalTracker();
        t.Enter(T0, From);

        Assert.That(t.Abandon(S(5)), Is.Null);
        Assert.That(t.Pending, Is.False);
    }
}
