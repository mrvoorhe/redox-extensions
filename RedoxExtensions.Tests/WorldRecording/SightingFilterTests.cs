using NUnit.Framework;

using RedoxExtensions.WorldRecording;

namespace RedoxExtensions.Tests.WorldRecording;

[TestFixture]
public class SightingFilterTests
{
    private WorldRecorderSettings _settings;
    private SightingFilter _filter;

    private static Pos At(double x, uint cell = 0x01A3027D) => new Pos(cell, x, 0, 0);

    [SetUp]
    public void SetUp()
    {
        this._settings = new WorldRecorderSettings();
        this._filter = new SightingFilter(() => this._settings, () => "Rexford");
    }

    [Test]
    public void WatchedClassesAreAcceptedOthersNot()
    {
        Assert.That(this._filter.Accept(1, "Wexley the Mage", "Npc", At(1)), Is.True);
        Assert.That(this._filter.Accept(2, "Bank", "Container", At(1)), Is.False);
        Assert.That(this._filter.Accept(3, "Drudge", "Monster", At(1)), Is.False);
        Assert.That(this._filter.Accept(4, "Door", "Door", At(1)), Is.True);
    }

    [Test]
    public void PlayerIsNeverAcceptedEvenIfListed()
    {
        this._settings.Classes.Add("Player");

        Assert.That(this._filter.Accept(1, "Valdor", "Player", At(1)), Is.False);
        Assert.That(this._filter.IsWatchedClass("Player"), Is.False);
    }

    [Test]
    public void MiscObjectsNeedAMatchingNameIgnoringCase()
    {
        Assert.That(this._filter.Accept(1, "Ancient bindstone", "Misc", At(1)), Is.True);
        Assert.That(this._filter.Accept(2, "Cobble's Buffer", "Misc", At(1)), Is.True);
        Assert.That(this._filter.Accept(3, "Lump of Coal", "Misc", At(1)), Is.False);
    }

    [Test]
    public void MiscIsIgnoredWhenThereAreNoMiscNames()
    {
        this._settings.MiscNames.Clear();

        Assert.That(this._filter.IsWatchedClass("Misc"), Is.False);
    }

    [Test]
    public void AnObjectNamedLikeTheCharacterIsDropped()
    {
        Assert.That(this._filter.Accept(1, "rexford", "Npc", At(1)), Is.False);
    }

    [Test]
    public void SameObjectIsWrittenOnceUntilItMovesMoreThanOneMeter()
    {
        Assert.That(this._filter.Accept(1, "Vendor Bob", "Vendor", At(10)), Is.True);
        Assert.That(this._filter.Accept(1, "Vendor Bob", "Vendor", At(10.5)), Is.False);
        Assert.That(this._filter.Accept(1, "Vendor Bob", "Vendor", At(11.0)), Is.False);
        Assert.That(this._filter.Accept(1, "Vendor Bob", "Vendor", At(11.2)), Is.True);
        // Measured from where it was last recorded.
        Assert.That(this._filter.Accept(1, "Vendor Bob", "Vendor", At(11.9)), Is.False);
    }

    [Test]
    public void SameIdInAnotherLandblockIsASecondSighting()
    {
        Assert.That(this._filter.Accept(1, "Vendor Bob", "Vendor", At(10)), Is.True);
        Assert.That(this._filter.Accept(1, "Vendor Bob", "Vendor", At(10, 0x02A3027D)), Is.True);
    }

    [Test]
    public void UnknownPositionOrNameIsNotRecorded()
    {
        Assert.That(this._filter.Accept(1, "Bob", "Npc", null), Is.False);
        Assert.That(this._filter.Accept(2, "", "Npc", At(1)), Is.False);
    }
}
