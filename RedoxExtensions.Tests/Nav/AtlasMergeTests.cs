using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using NUnit.Framework;

using RedoxExtensions.Nav;

namespace RedoxExtensions.Tests.Nav;

[TestFixture]
[Category("Nav")]
public class AtlasMergeTests
{
    private static readonly string[] AllLayers = { "common", "ilt", "learned" };

    private string _root = "";

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(TestContext.CurrentContext.WorkDirectory, "atlas-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TearDown]
    public void TearDown()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
    }

    private void Write(string relative, string json)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, json);
    }

    private NavAtlas Load(params string[] layers)
    {
        var loc = new NavDataLocation(_root, "test", null, null, NavDataState.Ok, "full", null, "ilt", _root,
            layers.Select(n => new OverlayLayer(n, Path.Combine(_root, n))).ToList(), Array.Empty<string>());
        return NavAtlas.Load(loc, NavOverlay.Load(loc));
    }

    private static string Ops(string kind, params string[] ops) =>
        $"{{\"schema\":\"redox-navoverlay/{kind}/1\",\"server\":\"x\",\"ops\":[{string.Join(",", ops)}]}}";

    private static string Pos(string cell, double x, double y) => $"{{\"cell\":\"{cell}\",\"x\":{x},\"y\":{y},\"z\":0}}";

    private const string Base = """
        {"locations": [{"name": "Gate", "type": "Portal", "cell": "00000001", "ns": -101.0, "ew": -101.0}],
         "recalls": [
           {"spell": 101, "name": "Recall One", "cell": "00000001", "place": "outdoor", "ns": -101.0, "ew": -101.0},
           {"spell": 102, "name": "Recall Two", "cell": "00000001", "place": "outdoor", "ns": -100.0, "ew": -100.0},
           {"spell": 103, "name": "Recall Three", "cell": "00000001", "place": "outdoor", "ns": -99.0, "ew": -99.0}]}
        """;

    /// <summary>A flag changed on a dungeon portal must not put it on the outdoor map (at 0, 0).</summary>
    [Test]
    public void AnOverrideWithoutAPositionLeavesADungeonPortalOffTheMap()
    {
        Write("locations.json", """
            {"locations": [{"name": "Glen", "type": "Portal", "wcid": 7, "cell": "8A0201EA", "place": "dungeon", "quest": true,
                            "dest": {"cell": "A0A40017", "place": "outdoor", "ns": 29.87, "ew": 26.34}}]}
            """);
        Write("ilt/atlas/portals.json", Ops("portals",
            "{\"op\":\"override\",\"id\":\"open\",\"match\":{\"type\":\"Portal\",\"name\":\"Glen\",\"wcid\":7},\"set\":{\"quest\":false}}"));

        var atlas = Load("ilt");

        Assert.That(atlas.Portals, Is.Empty);
        var record = atlas.PortalRecords.Single();
        Assert.That((record.Quest, record.OpId, record.DestCellId), Is.EqualTo((false, "open", "A0A40017")));
    }

    private const string Town = """
        {"arrivals": [{"id": "A1", "cell": "00070133", "x": 60.0, "y": -70.0, "z": 0.0}],
         "entries": [{"guid": "70010001", "wcid": 1, "name": "Portal to Hub", "cell": "00010001", "x": 10, "y": 10, "z": 0, "arrival": "A1"}],
         "exits": [
           {"guid": "70007000", "wcid": 2, "name": "East Portal", "label": "East", "cell": "0007010A", "x": 4.0, "y": -60.0, "z": 0.0},
           {"guid": "70007001", "wcid": 3, "name": "West Portal", "label": "West", "cell": "0007010B", "x": 20.0, "y": -60.0, "z": 0.0}],
         "npcs": [{"guid": "7000700E", "name": "Barkeep", "cell": "00070114", "x": 17.5, "y": -69.5, "z": 0.0}],
         "walks": [
           {"from": "A1", "to": "70007000", "exit": "East Portal", "length": 57.8, "points": [["00070133", 60, -70, 0], ["0007010A", 4, -60, 0]]},
           {"from": "A1", "to": "70007001", "exit": "West Portal", "length": 40.0, "points": [["00070133", 60, -70, 0], ["0007010B", 20, -60, 0]]}]}
        """;

    [Test]
    public void RecallOpsApplyRemoveOverrideAddPerLayerAndLaterLayersWin()
    {
        Write("locations.json", Base);
        Write("common/atlas/recalls.json", Ops("recalls",
            $"{{\"op\":\"add\",\"id\":\"c-four\",\"confidence\":\"wiki\",\"entry\":{{\"spell\":104,\"name\":\"Recall Four\",\"cell\":\"00000001\",\"x\":50,\"y\":50,\"z\":0}}}}",
            "{\"op\":\"override\",\"id\":\"c-two\",\"match\":{\"spell\":102},\"set\":{\"cell\":\"00000001\",\"x\":30,\"y\":30}}"));
        Write("ilt/atlas/recalls.json", Ops("recalls",
            "{\"op\":\"add\",\"id\":\"i-five\",\"confidence\":\"manual\",\"entry\":{\"spell\":105,\"name\":\"Recall Five\",\"cell\":\"00000001\",\"x\":70,\"y\":70,\"z\":0}}",
            "{\"op\":\"remove\",\"id\":\"i-one\",\"match\":{\"name\":\"recall one\"}}",
            "{\"op\":\"override\",\"id\":\"i-two\",\"match\":{\"spell\":102},\"set\":{\"x\":31}}",
            "{\"op\":\"override\",\"id\":\"i-many\",\"match\":{\"name~\":\"^Recall (Two|Three)$\"},\"set\":{\"in\":\"Somewhere\"}}",
            "{\"op\":\"remove\",\"id\":\"i-off\",\"disabled\":true,\"match\":{\"spell\":103}}",
            "{\"op\":\"remove\",\"id\":\"i-miss\",\"match\":{\"spell\":999}}"));
        Write("learned/atlas/recalls.json", Ops("recalls",
            $"{{\"op\":\"override\",\"id\":\"l-five\",\"match\":{{\"near\":{Pos("00000001", 70, 70)},\"radius\":3}},\"set\":{{\"y\":72}}}}"));

        var atlas = Load(AllLayers);
        var bySpell = atlas.Recalls.ToDictionary(r => r.Spell);

        Assert.That(bySpell.Keys, Is.EquivalentTo(new[] { 102, 103, 104, 105 }));
        Assert.That((bySpell[102].Layer, bySpell[102].OpId), Is.EqualTo(("ilt", "i-two")));
        Assert.That(bySpell[102].At!.Value.X, Is.EqualTo(31).Within(0.001));
        Assert.That(bySpell[102].At!.Value.Y, Is.EqualTo(30).Within(0.001));
        Assert.That((bySpell[103].Layer, bySpell[103].OpId), Is.EqualTo(("base", (string?)null)), "a disabled op does nothing");
        Assert.That((bySpell[104].Layer, bySpell[104].OpId), Is.EqualTo(("common", "c-four")));
        Assert.That((bySpell[105].Layer, bySpell[105].OpId), Is.EqualTo(("learned", "l-five")));
        Assert.That(bySpell[105].At!.Value.Y, Is.EqualTo(72).Within(0.001));
        Assert.That(atlas.Warnings, Has.Some.Contains("overlay-unmatched: i-miss"));
        Assert.That(atlas.Warnings, Has.Some.Contains("overlay-multiple-match: i-many"));
        Assert.That(atlas.Warnings, Has.None.Contains("i-off"));
        Assert.That(atlas.Portals.Select(p => p.Name), Is.EqualTo(new[] { "Gate" }), "recall ops leave the portals alone");
    }

    [Test]
    public void AnObservedRecallAddReplacesAWikiSeedAndAnAddMatchingABaseRecallIsADuplicate()
    {
        Write("locations.json", Base);
        Write("common/atlas/recalls.json", Ops("recalls",
            "{\"op\":\"add\",\"id\":\"c-seed\",\"confidence\":\"wiki\",\"entry\":{\"spell\":104,\"name\":\"Recall Four\",\"cell\":\"00000001\",\"x\":50,\"y\":50,\"z\":0}}"));
        Write("ilt/atlas/recalls.json", Ops("recalls",
            "{\"op\":\"add\",\"id\":\"i-seen\",\"confidence\":\"observed\",\"entry\":{\"spell\":104,\"name\":\"Recall Four\",\"cell\":\"00000001\",\"x\":51,\"y\":50,\"z\":0}}",
            "{\"op\":\"add\",\"id\":\"i-dup\",\"confidence\":\"manual\",\"entry\":{\"spell\":101,\"name\":\"Recall One\",\"ns\":-101.0,\"ew\":-101.0}}",
            "{\"op\":\"add\",\"id\":\"i-bad\"}"));

        var atlas = Load(AllLayers);

        Assert.That(atlas.Recalls.Single(r => r.Spell == 104).OpId, Is.EqualTo("i-seen"));
        Assert.That(atlas.Recalls.Count(r => r.Spell == 101), Is.EqualTo(1));
        Assert.That(atlas.Warnings, Has.Some.Contains("replaced wiki seed c-seed by i-seen"));
        Assert.That(atlas.Warnings, Has.Some.Contains("duplicate add skipped: i-dup"));
        Assert.That(atlas.Warnings, Has.Some.Contains("overlay-bad-op: add i-bad has no entry"));
    }

    [Test]
    public void TownNetOpsApplyPerSectionAndAMovedOrRemovedExitMakesItsWalksStale()
    {
        Write("townnet.json", Town);
        Write("common/atlas/townnet.json", """
            {"schema": "redox-navoverlay/townnet/1", "server": "x", "ops": {
              "exits": [{"op": "add", "id": "c-north", "confidence": "wiki", "entry": {"guid": "70007002", "name": "North Portal", "cell": "0007010C", "x": 30.0, "y": -50.0, "z": 0.0}}]}}
            """);
        Write("ilt/atlas/townnet.json", """
            {"schema": "redox-navoverlay/townnet/1", "server": "x", "ops": {
              "arrivals": [{"op": "add", "id": "i-gem", "confidence": "observed", "entry": {"id": "ILT-GEM", "cell": "00070145", "x": 70.0, "y": -80.0, "z": 0.005}}],
              "exits": [
                {"op": "override", "id": "i-east", "match": {"guid": "70007000"}, "set": {"x": 6.0}},
                {"op": "remove", "id": "i-west", "match": {"name": "West Portal"}},
                {"op": "override", "id": "i-label", "match": {"name": "North Portal"}, "set": {"label": "North"}},
                {"op": "add", "id": "i-dup", "confidence": "manual", "entry": {"guid": "70007000", "name": "East Portal Again", "cell": "0007010A", "x": 50, "y": -60, "z": 0}},
                {"op": "remove", "id": "i-off", "disabled": true, "match": {"guid": "70007002"}},
                {"op": "override", "id": "i-miss", "match": {"guid": "7000FFFF"}, "set": {"x": 1}}],
              "walks": [{"op": "add", "id": "i-walk", "confidence": "observed", "entry": {"from": "ILT-GEM", "to": "70007000", "exit": "East Portal", "length": 66.0, "points": []}}]}}
            """);
        Write("learned/atlas/townnet.json", """
            {"schema": "redox-navoverlay/townnet/1", "server": "x", "ops": {
              "arrivals": [{"op": "override", "id": "l-gem", "match": {"near": {"cell": "00070145", "x": 70.0, "y": -80.0, "z": 0}, "radius": 2}, "set": {"z": 0.01}}]}}
            """);

        var town = Load(AllLayers).TownNet;
        var atlas = Load(AllLayers);

        Assert.That(town.Arrivals.Select(a => (a.Key, a.Layer, a.OpId)),
            Is.EqualTo(new[] { ("A1", "base", (string?)null), ("ILT-GEM", "learned", "l-gem") }));
        Assert.That(town.Exits.Select(e => (e.Key, e.Layer, e.OpId)),
            Is.EquivalentTo(new[] { ("70007000", "ilt", (string?)"i-east"), ("70007002", "ilt", "i-label") }));
        Assert.That(town.Exits.Single(e => e.Key == "70007000").Cell!.Value.X, Is.EqualTo(6).Within(0.001));
        Assert.That(town.Entries.Single().Layer, Is.EqualTo("base"));
        Assert.That(town.Npcs.Single().Name, Is.EqualTo("Barkeep"));
        Assert.That(town.Walks.Select(w => (w.Key, w.Layer)), Is.EqualTo(new[] { ("ILT-GEM>70007000", "ilt") }), "base walks to the moved and removed exits are dropped");
        Assert.That(town.StaleWalks.Select(s => (s.Key, s.Dropped, s.Reason, s.OpId)),
            Is.EquivalentTo(new[] { ("70007000", 1, "moved", (string?)"i-east"), ("70007001", 1, "removed", "i-west") }));
        Assert.That(atlas.StaleWalks, Has.Count.EqualTo(2));
        Assert.That(atlas.Warnings, Has.Some.Contains("overlay-unmatched: i-miss"));
        Assert.That(atlas.Warnings, Has.Some.Contains("duplicate add skipped: i-dup"));
        Assert.That(atlas.Warnings, Has.None.Contains("i-off"));
    }

    [Test]
    public void TeleportsComeOnlyFromOverlaysAndMergeLikeTheOtherKinds()
    {
        Write("common/atlas/teleports.json", Ops("teleports",
            $"{{\"op\":\"add\",\"id\":\"c-gem\",\"confidence\":\"wiki\",\"entry\":{{\"kind\":\"gem\",\"trigger\":{{\"item\":\"Town Network Sending Gem\"}},\"from\":\"anywhere\",\"to\":{Pos("00070145", 70, -80)},\"seconds\":12}}}}",
            $"{{\"op\":\"add\",\"id\":\"c-enl\",\"confidence\":\"manual\",\"entry\":{{\"kind\":\"command\",\"trigger\":{{\"command\":\"/enl\"}},\"from\":\"anywhere\",\"to\":{Pos("00000001", 10, 10)}}}}}",
            $"{{\"op\":\"add\",\"id\":\"c-tie\",\"confidence\":\"manual\",\"entry\":{{\"kind\":\"portal-recall-gem\",\"trigger\":{{\"item\":\"Portal Recall Gem\"}},\"perCharacter\":true,\"to\":{Pos("00000001", 20, 20)}}}}}"));
        Write("ilt/atlas/teleports.json", Ops("teleports",
            $"{{\"op\":\"add\",\"id\":\"i-gem\",\"confidence\":\"observed\",\"entry\":{{\"kind\":\"gem\",\"trigger\":{{\"item\":\"Town Network Sending Gem\"}},\"from\":\"anywhere\",\"to\":{Pos("00070145", 70.5, -80)},\"seconds\":12}}}}",
            "{\"op\":\"remove\",\"id\":\"i-off\",\"disabled\":true,\"match\":{\"type\":\"command\"}}",
            "{\"op\":\"remove\",\"id\":\"i-miss\",\"match\":{\"type\":\"npc\"}}"));
        Write("learned/atlas/teleports.json", Ops("teleports",
            "{\"op\":\"override\",\"id\":\"l-slow\",\"match\":{\"name\":\"town network sending gem\"},\"set\":{\"seconds\":15}}",
            "{\"op\":\"remove\",\"id\":\"l-enl\",\"match\":{\"type\":\"command\"}}"));

        var atlas = Load(AllLayers);

        Assert.That(atlas.Teleports.Select(t => (t.Kind, t.Name, t.Layer, t.OpId)), Is.EquivalentTo(new[]
        {
            ("portal-recall-gem", "Portal Recall Gem", "common", (string?)"c-tie"),
            ("gem", "Town Network Sending Gem", "learned", "l-slow"),
        }));
        var gem = atlas.Teleports.Single(t => t.Kind == "gem");
        Assert.That(gem.Record["seconds"]!.GetValue<double>(), Is.EqualTo(15));
        Assert.That(gem.ToCell!.Value.Landcell, Is.EqualTo(0x00070145u));
        Assert.That(atlas.Teleports.Single(t => t.Kind == "portal-recall-gem").PerCharacter, Is.True);
        Assert.That(atlas.Warnings, Has.Some.Contains("replaced wiki seed c-gem by i-gem"));
        Assert.That(atlas.Warnings, Has.Some.Contains("overlay-unmatched: i-miss"));
        Assert.That(atlas.Warnings, Has.None.Contains("i-off"));
    }

    [Test]
    public void BaseOnlyRecallsTownNetAndLocationsCarryTheBaseLayer()
    {
        Write("locations.json", Base);
        Write("townnet.json", Town);

        var atlas = Load();

        Assert.That(atlas.Recalls.Select(r => r.Spell), Is.EqualTo(new[] { 101, 102, 103 }));
        Assert.That(atlas.Recalls.All(r => r.Layer == "base" && r.OpId == null && r.At != null), Is.True);
        Assert.That(atlas.Locations.Select(l => (l.Name, l.Type, l.Layer)), Is.EqualTo(new[] { ("Gate", "Portal", "base") }));
        Assert.That(atlas.TownNet.Exits, Has.Count.EqualTo(2));
        Assert.That(atlas.TownNet.Walks, Has.Count.EqualTo(2));
        Assert.That(atlas.Teleports, Is.Empty);
        Assert.That(atlas.Warnings, Is.Empty);
    }

    [Test]
    public void ATownNetFileWithAnOpsListInsteadOfSectionsIsAWarning()
    {
        Write("townnet.json", Town);
        Write("ilt/atlas/townnet.json", Ops("townnet", "{\"op\":\"remove\",\"id\":\"i-x\",\"match\":{\"guid\":\"70007000\"}}"));

        var loc = new NavDataLocation(_root, "test", null, null, NavDataState.Ok, "full", null, "ilt", _root,
            new[] { new OverlayLayer("ilt", Path.Combine(_root, "ilt")) }, Array.Empty<string>());
        var overlay = NavOverlay.Load(loc);

        Assert.That(NavAtlas.Load(loc, overlay).TownNet.Exits, Has.Count.EqualTo(2));
        Assert.That(overlay.Warnings, Has.Some.Contains("no ops object"));
    }
}
