using System;
using System.Collections.Generic;
using System.Linq;

using NUnit.Framework;

using RedoxExtensions.AgentBridge;
using RynthNav.Routing;
using RedoxExtensions.Wrapper.AgentBridge;

namespace RedoxExtensions.Tests.AgentBridge;

[TestFixture]
public class TravelQueryTests
{
    private static TravelQuery Parse(string json) => TravelQuery.Parse((IDictionary<string, object>)MiniJson.Parse(json));

    private static TravelItem Gem(string name, bool? unlimited = null, int? uses = null, bool identified = true, int stack = 0) =>
        new() { Name = name, UnlimitedUses = unlimited, UsesRemaining = uses, HasIdData = identified, StackCount = stack };

    private static Dictionary<string, object> Apply(TravelQuery query, params TravelItem[] items) =>
        query.Apply(275, 2, false, false, _ => true, items);

    private static List<Dictionary<string, object>> Gems(Dictionary<string, object> result) =>
        ((List<object>)result["gems"]).Cast<Dictionary<string, object>>().ToList();

    [Test]
    public void ParsesSpellsAndGemsAndAllowsNeither()
    {
        var query = Parse("""{"spells":[2931,5175,2931],"gems":["Town Network Sending Gem",""]}""");

        Assert.That(query.Spells, Is.EqualTo(new[] { 2931, 5175 }));
        Assert.That(query.Gems, Is.EquivalentTo(new[] { "Town Network Sending Gem" }));
        Assert.That(Parse("{}").Spells, Is.Empty);
    }

    [TestCase("""{"spells":["2931"]}""")]
    [TestCase("""{"spells":[1.5]}""")]
    [TestCase("""{"spells":[-1]}""")]
    [TestCase("""{"spells":2931}""")]
    [TestCase("""{"gems":[7]}""")]
    public void RejectsBadRequests(string json)
    {
        Assert.That(() => Parse(json), Throws.ArgumentException);
    }

    [Test]
    public void ReportsOnlyTheRequestedSpellsThatAreKnown()
    {
        var query = Parse("""{"spells":[1,2,3]}""");

        var result = query.Apply(10, 0, null, true, id => id != 2, Array.Empty<TravelItem>());

        Assert.That(result["spells"], Is.EqualTo(new object[] { 1, 3 }));
        Assert.That(result["level"], Is.EqualTo(10));
        Assert.That(result["pkStatus"], Is.EqualTo(0));
        Assert.That(result["olthoi"], Is.Null);
        Assert.That(result["vitae"], Is.True);
    }

    [Test]
    public void KeepsAskedForItemsAndPortalGemsAndGroupsThemByName()
    {
        var query = Parse("""{"gems":["Asheron's Token"]}""");

        var result = Apply(query,
            Gem("Town Network Sending Gem", unlimited: true),
            Gem("asheron's token", stack: 3),
            Gem("Sword"),
            Gem("Halls Gem", uses: 4),
            Gem("Halls Gem", uses: 1));

        var gems = Gems(result);
        Assert.That(gems.Select(g => g["name"]), Is.EqualTo(new[] { "asheron's token", "Halls Gem", "Town Network Sending Gem" }));
        Assert.That(gems.Select(g => g["count"]), Is.EqualTo(new[] { 3, 2, 1 }));
        Assert.That(gems.Select(g => g["usedUp"]), Is.EqualTo(new object[] { null, true, false }));
    }

    [Test]
    public void UsedUpIsNullWhenItemsOfOneNameDisagree()
    {
        var result = Apply(Parse("{}"), Gem("A Gem", unlimited: true), Gem("A Gem", uses: 2));

        Assert.That(Gems(result).Single()["usedUp"], Is.Null);
    }

    [Test]
    public void AnIdentifiedItemSpeaksForUnidentifiedOnesOfItsName()
    {
        var result = Apply(Parse("{}"), Gem("A Gem", unlimited: true), Gem("A Gem", identified: false));

        Assert.That(Gems(result).Single()["usedUp"], Is.False);
    }

    [TestCase(true, null, 25, true)]
    [TestCase(false, null, 25, true)]
    [TestCase(true, true, 25, false)]
    [TestCase(true, null, 1, null)]
    public void AStackableItemIsUsedUp(bool identified, bool? unlimited, int stackMax, bool? expected)
    {
        var gem = Gem("A Gem", unlimited, identified: identified);
        gem.StackMax = stackMax;

        Assert.That(TravelQuery.UsedUp(gem), Is.EqualTo(expected));
    }

    [TestCase(true, true, null, false)]
    [TestCase(true, true, 3, false)]
    [TestCase(true, false, null, true)]
    [TestCase(true, null, 3, true)]
    [TestCase(true, null, null, null)]
    [TestCase(false, true, null, null)]
    [TestCase(false, null, 3, null)]
    public void UsedUpNeedsAnIdentifiedItemThatSays(bool identified, bool? unlimited, int? uses, bool? expected)
    {
        Assert.That(TravelQuery.UsedUp(Gem("A Gem", unlimited, uses, identified)), Is.EqualTo(expected));
    }

    [TestCase(4, null, 4)]
    [TestCase(2, 0x28, 2)]
    [TestCase(0, 0x8, 0x02)]
    [TestCase(0, 0x28, 0x04)]
    [TestCase(0, 0x200008, 0x20)]
    [TestCase(0, 0x2000008, 0x40)]
    [TestCase(0, 0x20, 0)]
    [TestCase(0, null, 0)]
    public void PkStatusPrefersThePropertyThenTheFlags(int property, int? behavior, int expected)
    {
        Assert.That(TravelQuery.PkStatus(property, behavior), Is.EqualTo(expected));
    }

    [Test]
    public void PkStatusFromFlagsMatchesTheVendoredPlanner()
    {
        foreach (var flags in new[] { 0x8u, 0x28u, 0x200008u, 0x2000008u, 0x2000028u, 0x20u })
            Assert.That(TravelQuery.PkStatus(0, (int)flags), Is.EqualTo((int)PortalRules.StatusFromBitfield(flags)), $"0x{flags:X}");
    }

    [TestCase("Olthoi", 0, true)]
    [TestCase("", 12, true)]
    [TestCase("", 13, true)]
    [TestCase("Aluvian", 0, false)]
    [TestCase("Gharu'ndim", 0, false)]
    [TestCase("", 3, false)]
    [TestCase("", 0, null)]
    [TestCase("Something", 0, null)]
    [TestCase(null, 0, null)]
    public void OlthoiNeedsARecognisedRaceOrHeritage(string race, int heritage, bool? expected)
    {
        Assert.That(TravelQuery.Olthoi(race, heritage), Is.EqualTo(expected));
    }

    [TestCase(0, false)]
    [TestCase(100, false)]
    [TestCase(5, true)]
    [TestCase(95, true)]
    public void VitaeIsAnythingBetweenNoneAndAll(int vitae, bool expected)
    {
        Assert.That(TravelQuery.Vitae(vitae), Is.EqualTo(expected));
    }
}
