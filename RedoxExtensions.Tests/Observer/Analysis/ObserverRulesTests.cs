#nullable enable
using NUnit.Framework;
using RedoxExtensions.Observer.Analysis;

namespace RedoxExtensions.Tests.Observer.Analysis;

[TestFixture]
[Category("Observer")]
public class ObserverRulesTests
{
    [Test]
    public void TheNumbersOfSection5()
    {
        Assert.That(ObserverRules.NpcMatchMeters, Is.EqualTo(3.0));
        Assert.That(ObserverRules.GroupingMeters, Is.EqualTo(1.0));
        Assert.That(ObserverRules.RoamingMeters, Is.EqualTo(2.0));
        Assert.That(ObserverRules.PortalMatchMeters, Is.EqualTo(5.0));
        Assert.That(ObserverRules.DestMismatchMeters, Is.EqualTo(20.0));
        Assert.That(ObserverRules.MovedReportMeters, Is.EqualTo(20.0));
        Assert.That(ObserverRules.LandingAgreementMeters, Is.EqualTo(10.0));
        Assert.That(ObserverRules.MinTeleports, Is.EqualTo(2));
        Assert.That(ObserverRules.SpawnGroupMeters, Is.EqualTo(500.0));
        Assert.That(ObserverRules.CoPresenceMinutes, Is.EqualTo(10.0));
        Assert.That(ObserverRules.AbsentMinVisits, Is.EqualTo(3));
        Assert.That(ObserverRules.AbsentMinDays, Is.EqualTo(2));
        Assert.That(ObserverRules.AbsentOutdoorMeters, Is.EqualTo(30.0));
        Assert.That(ObserverRules.AbsentIndoorCellDistance, Is.EqualTo(1));
        Assert.That(ObserverRules.AvoidRadius, Is.EqualTo(1.7));
        Assert.That(ObserverRules.AvoidUse, Is.EqualTo("steer"));
        Assert.That(ObserverRules.NpcMovedMaxMeters, Is.EqualTo(50.0));
        Assert.That(ObserverRules.StuckBelowThresholdDays, Is.EqualTo(14));
        Assert.That(ObserverRules.SpawnGroupTag, Is.EqualTo("spawn-spot"));
    }

    [TestCase("Overseer Oliver", "overseer-oliver")]
    [TestCase("  Adams' Beach  Portal ", "adams-beach-portal")]
    [TestCase("Recall Asmolum 1", "recall-asmolum-1")]
    [TestCase("Ünïcode Name", "n-code-name")]
    [TestCase("---", "x")]
    [TestCase("", "x")]
    public void SlugIsLowerCaseKebab(string name, string slug) => Assert.That(ObserverRules.Slug(name), Is.EqualTo(slug));

    [TestCase(0x70000001L, true)]
    [TestCase(0x701A36BDL, true)]
    [TestCase(1879048193L, true)]
    [TestCase(0x50000001L, false)]
    [TestCase(0x80000001L - 0x100000000L, false)] // a signed 32-bit id with the high bit set
    [TestCase(0L, false)]
    public void FixedObjectIdsHaveAHighNibbleOfSeven(long id, bool expected) =>
        Assert.That(ObserverRules.IsFixedObjectId(id), Is.EqualTo(expected));

    [TestCase("Portal Recall Gem", true)]
    [TestCase("Primary Portal Tie Gem", true)]
    [TestCase("Town Network Sending Gem", false)]
    public void TiedGemsAreRecognisedByName(string name, bool tied) => Assert.That(ObserverRules.IsTiedGem(name), Is.EqualTo(tied));

    [Test]
    public void LandblockHexIsLowerCaseFourDigits()
    {
        Assert.That(ObserverRules.LandblockHex(0xDA55001D), Is.EqualTo("da55"));
        Assert.That(ObserverRules.LandblockHex(0x00070145), Is.EqualTo("0007"));
    }
}
