#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using NUnit.Framework;
using RedoxExtensions.Nav;
using RedoxExtensions.Observer;
using RedoxExtensions.Observer.Analysis;
using static RedoxExtensions.Tests.Observer.Analysis.TestAtlas;

namespace RedoxExtensions.Tests.Observer.Analysis;

[TestFixture]
[Category("Observer")]
public class AnalyzerTests
{
    private AnalysisSandbox _sb = null!;

    [SetUp]
    public void SetUp() => _sb = new AnalysisSandbox();

    [TearDown]
    public void TearDown() => _sb.Dispose();

    private static PlannedItem[] InFile(PublishPlan plan, string suffix) =>
        plan.Items.Where(i => i.File.EndsWith(suffix, StringComparison.Ordinal)).ToArray();

    private static PlannedItem Item(PublishPlan plan, string id) => plan.Items.Single(i => i.Id == id);

    private static int Count(PublishPlan plan, string code) => plan.Counts.GetValueOrDefault(code);

    private static double Num(JsonNode? n) => n!.GetValue<double>();

    // ------------------------------------------------------------------------------------------------------ portals

    [Test]
    public void OnePortalAtThreeSpotsInTurnIsOneSpawnGroup()
    {
        var s = new SpoolScript(100);
        const string cell = "DA55001D";
        var spots = new[] { (20.0, 30.0), (60.0, 40.0), (100.0, 90.0) };
        for (var i = 0; i < 3; i++)
        {
            // 20 minutes apart: never up together.
            var minute = i * 20;
            var t = s.T(18, minute);
            s.Sight(t, 5000 + i, 777, "Wandering Portal", "Portal", cell, spots[i].Item1, spots[i].Item2);
            s.Teleport(s.T(18, minute, 30), SpoolScript.Pos(cell, spots[i].Item1, spots[i].Item2),
                SpoolScript.Pos("00070145", 70.0 + i, -80.0),
                SpoolScript.ViaUse(s.T(18, minute, 20), 5000 + i, 777, "Wandering Portal", "Portal", SpoolScript.Pos(cell, spots[i].Item1, spots[i].Item2)));
        }

        var plan = _sb.Plan(null, null, s);

        var portals = InFile(plan, "portals.observed.json");
        Assert.That(portals.Select(p => p.Id), Is.EqualTo(new[]
        {
            "obs-portal-da55-wandering-portal", "obs-portal-da55-wandering-portal-2", "obs-portal-da55-wandering-portal-3",
        }));
        Assert.That(Count(plan, "portal-spots"), Is.EqualTo(3));
        Assert.That(Count(plan, "portal-missing"), Is.EqualTo(0));
        foreach (var p in portals)
        {
            var entry = p.Json["entry"]!.AsObject();
            Assert.That((string?)entry["spawnGroup"], Is.EqualTo("obs-portalgroup-da55-wandering-portal"));
            Assert.That(entry["tags"]!.AsArray().Select(t => (string?)t), Is.EqualTo(new[] { "spawn-spot" }));
            Assert.That((string?)entry["dst"]!["cell"], Is.EqualTo("00070145"), "every spot gets the group's destination");
            Assert.That(p.EntityKey, Is.EqualTo("obs-portalgroup-da55-wandering-portal"));
            Assert.That((string?)p.Json["source"], Is.EqualTo("observer"));
            Assert.That((string?)p.Json["confidence"], Is.EqualTo("observed"));
            Assert.That((string?)p.Json["added"], Is.EqualTo("2026-12-01"));
        }
    }

    [Test]
    public void TwoSameNamePortalsUpAtOnceAreSeparate()
    {
        var s = new SpoolScript(100);
        s.Sight(s.T(18, 0), 5001, 777, "Twin Portal", "Portal", "DA55001D", 20, 30);
        s.Sight(s.T(18, 2), 5002, 777, "Twin Portal", "Portal", "DA55001D", 60, 40);

        var plan = _sb.Plan(null, null, s);

        var portals = InFile(plan, "portals.observed.json");
        Assert.That(portals, Has.Length.EqualTo(2));
        Assert.That(Count(plan, "portal-missing"), Is.EqualTo(2));
        Assert.That(Count(plan, "portal-spots"), Is.EqualTo(0));
        foreach (var p in portals)
        {
            Assert.That(p.Json["entry"]!.AsObject().ContainsKey("spawnGroup"), Is.False);
            Assert.That(p.Json["entry"]!.AsObject().ContainsKey("tags"), Is.False);
        }
    }

    [Test]
    public void PortalsFarApartBeyondTheGroupDistanceAreNotGrouped()
    {
        var s = new SpoolScript(100);
        s.Sight(s.T(18, 0), 5001, 777, "Far Portal", "Portal", "DA55001D", 20, 30);
        s.Sight(s.T(19, 0), 5002, 777, "Far Portal", "Portal", "DE55001D", 20, 30); // 4 landblocks away

        var plan = _sb.Plan(null, null, s);

        Assert.That(Count(plan, "portal-missing"), Is.EqualTo(2));
        Assert.That(Count(plan, "portal-spots"), Is.EqualTo(0));
    }

    [Test]
    public void PortalNearAnAtlasPortalOrATownNetworkExitIsConfirmed()
    {
        var atlas = NavAtlas.Create(
            portals: new[] { Portal("Known Gate", "DA55001D", 20, 30) },
            townNet: TownNet(TnItem("exits", "Annex Portal", "0007010A", 4, -60)));
        var s = new SpoolScript(100);
        s.Sight(s.T(18, 0), 5001, 1, "Known Gate", "Portal", "DA55001D", 22, 32); // 2.8 m
        s.Sight(s.T(18, 1), 5002, 2, "Annex Portal", "Portal", "0007010A", 4.2, -60.1);
        s.Sight(s.T(18, 2), 5003, 3, "Unknown Gate", "Portal", "DA55001D", 90, 90);

        var plan = _sb.Plan(atlas, null, s);

        Assert.That(Count(plan, "confirmed"), Is.EqualTo(2));
        Assert.That(Count(plan, "portal-missing"), Is.EqualTo(1));
        Assert.That(plan.Items.Select(i => i.Name), Is.EqualTo(new[] { "Unknown Gate" }));
    }

    [Test]
    public void TwoAgreeingLandingsFillTheDestinationOneDoesNot()
    {
        var s = new SpoolScript(100);
        var at = SpoolScript.Pos("DA55001D", 20, 30);
        s.Sight(s.T(18, 0), 5001, 1, "Fresh Gate", "Portal", "DA55001D", 20, 30);
        s.Sight(s.T(18, 1), 5002, 2, "Half Gate", "Portal", "DA55001D", 100, 100);
        var halfAt = SpoolScript.Pos("DA55001D", 100, 100);
        s.Teleport(s.T(18, 5), at, SpoolScript.Pos("00070145", 70, -80), SpoolScript.ViaUse(s.T(18, 4), 5001, 1, "Fresh Gate", "Portal", at));
        s.Teleport(s.T(18, 8), at, SpoolScript.Pos("00070145", 75, -78), SpoolScript.ViaUse(s.T(18, 7), 5001, 1, "Fresh Gate", "Portal", at)); // 5.4 m away
        s.Teleport(s.T(18, 9), halfAt, SpoolScript.Pos("00070145", 70, -80), SpoolScript.ViaUse(s.T(18, 9), 5002, 2, "Half Gate", "Portal", halfAt));

        var plan = _sb.Plan(null, null, s);

        var fresh = plan.Items.Single(i => i.Name == "Fresh Gate").Json["entry"]!.AsObject();
        Assert.That(fresh["dst"], Is.Not.Null);
        Assert.That(Num(fresh["dst"]!["x"]), Is.EqualTo(72.5).Within(0.01), "median of the agreeing landings");
        Assert.That(plan.Items.Single(i => i.Name == "Half Gate").Json["entry"]!.AsObject().ContainsKey("dst"), Is.False);
        Assert.That(plan.Pending.Any(p => (string?)p["kind"] == "portal-dst" && (string?)p["name"] == "Half Gate"), Is.True);
    }

    [Test]
    public void DisagreeingLandingsGiveNoDestination()
    {
        var s = new SpoolScript(100);
        var at = SpoolScript.Pos("DA55001D", 20, 30);
        s.Sight(s.T(18, 0), 5001, 1, "Fickle Gate", "Portal", "DA55001D", 20, 30);
        s.Teleport(s.T(18, 5), at, SpoolScript.Pos("00070145", 70, -80), SpoolScript.ViaUse(s.T(18, 4), 5001, 1, "Fickle Gate", "Portal", at));
        s.Teleport(s.T(18, 8), at, SpoolScript.Pos("00070145", 70, -20), SpoolScript.ViaUse(s.T(18, 7), 5001, 1, "Fickle Gate", "Portal", at));

        var plan = _sb.Plan(null, null, s);

        Assert.That(plan.Items.Single().Json["entry"]!.AsObject().ContainsKey("dst"), Is.False);
    }

    [Test]
    public void LandingsFarFromTheAtlasDestinationAreADestMismatch()
    {
        var atlas = NavAtlas.Create(portals: new[]
        {
            Portal("Old Gate", "DA55001D", 20, 30, "DA55001D", 150, 150),
            Portal("Good Gate", "DA55001D", 100, 30, "00070145", 70, -80),
        });
        var s = new SpoolScript(100);
        var a = SpoolScript.Pos("DA55001D", 20, 30);
        var b = SpoolScript.Pos("DA55001D", 100, 30);
        s.Sight(s.T(18, 0), 5001, 1, "Old Gate", "Portal", "DA55001D", 20, 30);
        s.Sight(s.T(18, 0, 5), 5002, 2, "Good Gate", "Portal", "DA55001D", 100, 30);
        foreach (var m in new[] { 5, 8 })
        {
            s.Teleport(s.T(18, m), a, SpoolScript.Pos("00070145", 70, -80), SpoolScript.ViaUse(s.T(18, m - 1), 5001, 1, "Old Gate", "Portal", a));
            s.Teleport(s.T(18, m, 30), b, SpoolScript.Pos("00070145", 75, -80), SpoolScript.ViaUse(s.T(18, m - 1, 30), 5002, 2, "Good Gate", "Portal", b)); // 5 m from the atlas destination
        }

        var plan = _sb.Plan(atlas, null, s);

        Assert.That(Count(plan, "dest-mismatch"), Is.EqualTo(1));
        Assert.That(Count(plan, "confirmed"), Is.EqualTo(1));
        var op = plan.Items.Single().Json;
        Assert.That((string?)op["op"], Is.EqualTo("override"));
        Assert.That((string?)op["match"]!["name"], Is.EqualTo("Old Gate"));
        Assert.That((string?)op["match"]!["type"], Is.EqualTo("Portal"));
        Assert.That((string?)op["set"]!["dest"]!["cell"], Is.EqualTo("00070145"));
    }

    // ------------------------------------------------------------------------------------------------------ NPCs

    [Test]
    public void TheShoushiHubBufferAndOverseerAreNewWithCirclesWithinOneMeter()
    {
        var s = new SpoolScript(100);
        s.Sight(s.T(18, 0), 1879048200, 40002, "Infinite Leaftide Buffer", "Npc", "DA55001D", 83.8, 106.3, 20);
        s.Sight(s.T(18, 0, 1), 1879048201, 40003, "Overseer Oliver", "Npc", "DA55001D", 82.2, 105.8, 20);

        var plan = _sb.Plan(NavAtlas.Create(), null, s);

        Assert.That(Count(plan, "npc-new"), Is.EqualTo(2));
        var locs = InFile(plan, "locations.observed.json");
        Assert.That(locs.Select(l => l.Id), Is.EqualTo(new[] { "obs-npc-da55-infinite-leaftide-buffer", "obs-npc-da55-overseer-oliver" }));
        var entry = locs[0].Json["entry"]!.AsObject();
        Assert.That((string?)entry["type"], Is.EqualTo("NPC"));
        Assert.That((string?)entry["cell"], Is.EqualTo("DA55001D"));
        Assert.That(Num(entry["x"]), Is.EqualTo(83.8).Within(0.001));
        Assert.That((string?)locs[0].Json["added"], Is.EqualTo("2026-12-01"));
        Assert.That(locs[0].Json["evidence"]!["sightings"]!.GetValue<int>(), Is.EqualTo(1));
        Assert.That((string?)locs[0].Json["evidence"]!["first"], Is.EqualTo("2026-12-01"));

        var circles = InFile(plan, "avoid.observed.json");
        Assert.That(circles.Select(c => c.Id), Is.EqualTo(new[] { "obs-avoid-da55-infinite-leaftide-buffer", "obs-avoid-da55-overseer-oliver" }));
        var expected = new[] { (83.8, 106.3), (82.2, 105.8) };
        for (var i = 0; i < 2; i++)
        {
            var c = circles[i].Json;
            Assert.That((string?)c["kind"], Is.EqualTo("npc"));
            Assert.That((string?)c["shape"], Is.EqualTo("circle"));
            Assert.That(Num(c["radius"]), Is.EqualTo(1.7));
            Assert.That((string?)c["use"], Is.EqualTo("steer"));
            Assert.That(c["names"]!.AsArray().Select(n => (string?)n), Is.EqualTo(new[] { i == 0 ? "Infinite Leaftide Buffer" : "Overseer Oliver" }));
            var dx = Num(c["at"]!["x"]) - expected[i].Item1;
            var dy = Num(c["at"]!["y"]) - expected[i].Item2;
            Assert.That(Math.Sqrt(dx * dx + dy * dy), Is.LessThan(1.0));
            Assert.That(c["zRange"], Is.Not.Null);
            Assert.That(circles[i].EntityKey, Is.EqualTo(locs[i].EntityKey));
        }
    }

    [Test]
    public void ARoamingNpcIsWithdrawnButKept()
    {
        var s = new SpoolScript(100);
        // Fixed object id (high nibble 7) seen at spots 4 m apart.
        for (var i = 0; i < 4; i++)
            s.Sight(s.T(18, i), 1879048300, 600, "Wandering Merchant", "Vendor", "DA55001D", 20 + i * 1.5, 30);

        var plan = _sb.Plan(NavAtlas.Create(), null, s);

        Assert.That(plan.Items, Is.Empty);
        Assert.That(plan.Pending.Single()["reason"]!.ToString(), Is.EqualTo("roaming"));
        using var db = _sb.Sandbox.OpenDb();
        Assert.That(ObserverDb.Scalar(db, "SELECT roaming FROM entity"), Is.EqualTo(1));
    }

    [Test]
    public void GeneratorSpawnsWithNewIdsGroupByPositionWithinOneMeter()
    {
        var s = new SpoolScript(100);
        // Same NPC re-spawned with new ids at the same spot over three days is one entity; 5 m away is another.
        var d2 = new SpoolScript(101, "2026-12-02");
        s.Sight(s.T(18, 0), 100, 600, "Quiet Smith", "Npc", "DA55001D", 30, 30);
        d2.Sight(d2.T(18, 0), 101, 600, "Quiet Smith", "Npc", "DA55001D", 30.4, 30.4);
        d2.Sight(d2.T(18, 1), 102, 600, "Quiet Smith", "Npc", "DA55001D", 35, 30);

        var plan = _sb.Plan(NavAtlas.Create(), null, s, d2);

        var locs = InFile(plan, "locations.observed.json");
        Assert.That(locs.Select(l => l.Id), Is.EqualTo(new[] { "obs-npc-da55-quiet-smith", "obs-npc-da55-quiet-smith-2" }));
        var first = locs[0].Json;
        Assert.That(first["evidence"]!["sightings"]!.GetValue<int>(), Is.EqualTo(2));
        Assert.That(first["evidence"]!["days"]!.GetValue<int>(), Is.EqualTo(2));
        Assert.That((string?)first["evidence"]!["last"], Is.EqualTo("2026-12-02"));
        Assert.That((string?)first["added"], Is.EqualTo("2026-12-01"));
    }

    [Test]
    public void NpcWithinThreeMetersIsConfirmedNpcBetweenThreeAndFiftyMovedBeyondIsNew()
    {
        var atlas = NavAtlas.Create(locations: new[]
        {
            Loc("Anna Smith", "NPC", "DA55001D", 30, 30),
            Loc("Bert Fisher", "Vendor", "DA55001D", 30, 60),
            Loc("Cora Miller", "NPC", "DA55001D", 30, 90),
            Loc("Dave Baker", "NPC", "DA55001D", 30, 120, "ilt", "ilt-dave"),
        });
        var s = new SpoolScript(100);
        s.Sight(s.T(18, 0), 1, 1, "Anna Smith", "Npc", "DA55001D", 32.5, 30);       // 2.5 m: confirmed
        s.Sight(s.T(18, 0, 1), 2, 2, "Bert Fisher", "Vendor", "DA55001D", 33.5, 60); // 3.5 m: moved
        s.Sight(s.T(18, 0, 2), 3, 3, "Cora Miller", "Npc", "DA55001D", 30, 139);    // 49 m: moved
        s.Sight(s.T(18, 0, 3), 4, 4, "Dave Baker", "Npc", "DA55001D", 30, 185);      // 65 m: new
        s.Sight(s.T(18, 0, 4), 5, 5, "Dave Baker", "Npc", "DA550009", 30, 20);       // 100 m from the record: new

        var plan = _sb.Plan(atlas, null, s);

        Assert.That(Count(plan, "confirmed"), Is.EqualTo(1));
        Assert.That(Count(plan, "npc-moved"), Is.EqualTo(2));
        Assert.That(Count(plan, "npc-new"), Is.EqualTo(2));

        var bert = Item(plan, "obs-npc-da55-bert-fisher").Json;
        Assert.That((string?)bert["op"], Is.EqualTo("override"));
        Assert.That((string?)bert["match"]!["name"], Is.EqualTo("Bert Fisher"));
        Assert.That((string?)bert["match"]!["type"], Is.EqualTo("Vendor"));
        Assert.That(Num(bert["match"]!["near"]!["y"]), Is.EqualTo(60).Within(0.01));
        Assert.That(Num(bert["set"]!["x"]), Is.EqualTo(33.5).Within(0.001));
        Assert.That(plan.Items.Any(i => i.Id == "obs-avoid-da55-bert-fisher"), Is.True, "an avoid circle at the new spot");
        // A confirmed NPC gets an avoid circle too (field test: routes stuck on known NPCs), and its base record (map
        // spot only) gets the exact cell position.
        var anna = plan.Items.Single(i => i.Id == "obs-avoid-da55-anna-smith");
        Assert.That(anna.Code, Is.EqualTo("npc-confirmed"));
        var refine = plan.Items.Single(i => i.Id == "obs-npc-da55-anna-smith");
        Assert.That(refine.Code, Is.EqualTo("npc-refined"));
        Assert.That((string?)refine.Json["op"], Is.EqualTo("override"));
        Assert.That((string?)refine.Json["match"]!["name"], Is.EqualTo("Anna Smith"));
        Assert.That((string?)refine.Json["set"]!["cell"], Is.EqualTo("DA55000A"), "the outdoor cell the spot is in");
        Assert.That(Num(refine.Json["set"]!["x"]), Is.EqualTo(32.5).Within(0.001));

        Assert.That(plan.Report.Any(r => r.Code == "moved-far" && r.Text.Contains("Cora Miller")), Is.True, "moved 50 m");
        Assert.That(plan.Report.Any(r => r.Code == "moved-far" && r.Text.Contains("Bert Fisher")), Is.False, "moved 3.5 m");
        // The record that was already in the ilt layer is touched only by a new entry, so no conflict is reported for it.
        Assert.That(plan.Report.Any(r => r.Code == "conflict"), Is.False);
    }

    [Test]
    public void AFixedNpcCarriesItsObjectIdAndAMovingIdDoesNot()
    {
        var s = new SpoolScript(100);
        s.Sight(s.T(18, 0), 0x701A36BD, 7, "Oi-Tong Ye ", "Npc", "DA550177", 131.44, 102.9);
        s.Sight(s.T(18, 0, 1), 0x5000_0001, 8, "Gina Rowe", "Npc", "DA55001D", 50, 50);

        var plan = _sb.Plan(NavAtlas.Empty, null, s);

        var oi = plan.Items.Single(i => i.Id == "obs-npc-da55-oi-tong-ye").Json;
        Assert.That((long?)oi["entry"]!["guid"], Is.EqualTo(0x701A36BD));
        Assert.That((string?)oi["entry"]!["name"], Is.EqualTo("Oi-Tong Ye "), "the exact game name is kept");
        var gina = plan.Items.Single(i => i.Id == "obs-npc-da55-gina-rowe").Json;
        Assert.That(gina["entry"]!["guid"], Is.Null);
    }

    [Test]
    public void MovingAHandWrittenNpcIsListedAsAConflict()
    {
        var atlas = NavAtlas.Create(locations: new[] { Loc("Eve Cook", "NPC", "DA55001D", 30, 30, "ilt", "ilt-eve") });
        var s = new SpoolScript(100);
        s.Sight(s.T(18, 0), 1, 1, "Eve Cook", "Npc", "DA55001D", 30, 40);

        var plan = _sb.Plan(atlas, null, s);

        Assert.That(plan.Report.Any(r => r.Code == "conflict" && r.Text.Contains("ilt-eve")), Is.True);
        Assert.That(Count(plan, "npc-moved"), Is.EqualTo(1));
    }

    [Test]
    public void LifestonesAreAddedWhenUnknownAndDoorsGoToTheDoorList()
    {
        var atlas = NavAtlas.Create(locations: new[] { Loc("Life Stone", "Lifestone", "DA55001D", 50, 50) });
        var s = new SpoolScript(100);
        s.Sight(s.T(18, 0), 1, 509, "Life Stone", "Lifestone", "DA55001D", 51, 50);
        s.Sight(s.T(18, 0, 1), 2, 509, "Life Stone", "Lifestone", "DA56001D", 51, 50);
        s.Sight(s.T(18, 0, 2), 3, 77, "Oak Door", "Door", "DA55001D", 90, 90);

        var plan = _sb.Plan(atlas, null, s);

        Assert.That(Count(plan, "confirmed"), Is.EqualTo(1));
        Assert.That(Count(plan, "lifestone-new"), Is.EqualTo(1));
        Assert.That(Count(plan, "door"), Is.EqualTo(1));
        Assert.That(plan.Items.Single().Id, Is.EqualTo("obs-lifestone-da56-life-stone"));
        Assert.That((string?)plan.Items.Single().Json["entry"]!["type"], Is.EqualTo("Lifestone"));
        Assert.That(plan.Doors.Single()["name"]!.ToString(), Is.EqualTo("Oak Door"));
        Assert.That(plan.Items.Any(i => i.File.EndsWith("avoid.observed.json", StringComparison.Ordinal)), Is.False);
    }

    // ------------------------------------------------------------------------------------------------------ recalls, gems, NPC teleports

    [Test]
    public void RecallLandingsFarFromTheAtlasAreAMismatchNearOnesConfirmedOneLandingNothing()
    {
        var atlas = NavAtlas.Create(recalls: new[]
        {
            Recall(2020, "Recall Far Camp", "DA55001D", 30, 30),
            Recall(2023, "Recall Near Camp", "DA55001D", 30, 100),
            Recall(2024, "Recall Once Camp", "DA55001D", 30, 160),
        });
        var s = new SpoolScript(100);
        var from = SpoolScript.Pos("00070145", 70, -80);
        foreach (var m in new[] { 1, 5 })
        {
            s.Teleport(s.T(18, m), from, SpoolScript.Pos("DA55001D", 130 + m, 130), SpoolScript.ViaCast(s.T(18, m), 2020, "Recall Far Camp"));
            s.Teleport(s.T(18, m, 30), from, SpoolScript.Pos("DA55001D", 40 + m, 100), SpoolScript.ViaCast(s.T(18, m, 30), 2023, "Recall Near Camp"));
        }

        s.Teleport(s.T(18, 9), from, SpoolScript.Pos("DA55001D", 130, 130), SpoolScript.ViaCast(s.T(18, 9), 2024, "Recall Once Camp"));
        s.Teleport(s.T(18, 10), from, SpoolScript.Pos("DA55001D", 1, 1), SpoolScript.ViaCast(s.T(18, 10), 1635, "Lifestone Recall")); // tied: not in the atlas

        var plan = _sb.Plan(atlas, null, s);

        Assert.That(Count(plan, "recall-mismatch"), Is.EqualTo(1));
        Assert.That(Count(plan, "confirmed"), Is.EqualTo(1));
        var op = plan.Items.Single();
        Assert.That(op.File, Is.EqualTo("atlas/recalls.observed.json"));
        Assert.That(op.Id, Is.EqualTo("obs-recall-da55-recall-far-camp"));
        Assert.That(op.Json["match"]!["spell"]!.GetValue<long>(), Is.EqualTo(2020L));
        Assert.That(Num(op.Json["set"]!["x"]), Is.EqualTo(133).Within(0.01));
        Assert.That(plan.Pending.Any(p => (string?)p["kind"] == "recall" && (string?)p["name"] == "Recall Once Camp"), Is.True);
    }

    [Test]
    public void GemAndNpcTeleportsLandingTogetherAreNewTeleportsTiedGemsAreNot()
    {
        var s = new SpoolScript(100);
        var from = SpoolScript.Pos("DA55001D", 30, 30);
        var npcAt = SpoolScript.Pos("DA55001D", 40, 40);
        foreach (var m in new[] { 1, 5 })
        {
            s.Teleport(s.T(18, m), from, SpoolScript.Pos("00070145", 70, -80), SpoolScript.ViaItem(s.T(18, m), "Test Sending Gem"));
            s.Teleport(s.T(18, m, 20), from, SpoolScript.Pos("DA66001D", 10, 10), SpoolScript.ViaItem(s.T(18, m, 20), "Portal Recall Gem"));
            s.Teleport(s.T(18, m, 40), from, SpoolScript.Pos("01A30101", 5, 5),
                SpoolScript.ViaUse(s.T(18, m, 40), 1879048999, 55, "Ferry Captain", "Npc", npcAt));
        }

        s.Teleport(s.T(18, 20), from, SpoolScript.Pos("00070145", 70, -80), SpoolScript.ViaItem(s.T(18, 20), "Lonely Gem")); // one landing

        var plan = _sb.Plan(NavAtlas.Create(), null, s);

        Assert.That(Count(plan, "teleport-new"), Is.EqualTo(2));
        var gem = plan.Items.Single(i => i.Name == "Test Sending Gem");
        Assert.That(gem.File, Is.EqualTo("atlas/teleports.observed.json"));
        Assert.That(gem.Id, Is.EqualTo("obs-teleport-0007-test-sending-gem"));
        var entry = gem.Json["entry"]!.AsObject();
        Assert.That((string?)entry["kind"], Is.EqualTo("gem"));
        Assert.That((string?)entry["trigger"]!["item"], Is.EqualTo("Test Sending Gem"));
        Assert.That((string?)entry["to"]!["cell"], Is.EqualTo("00070145"));
        Assert.That(entry["perCharacter"]!.GetValue<bool>(), Is.False);
        var npc = plan.Items.Single(i => i.Name == "Ferry Captain").Json["entry"]!.AsObject();
        Assert.That((string?)npc["kind"], Is.EqualTo("npc"));
        Assert.That((string?)npc["trigger"]!["npc"], Is.EqualTo("Ferry Captain"));
        Assert.That(plan.Items.Any(i => i.Name == "Portal Recall Gem"), Is.False, "a tied gem is never published");
        Assert.That(plan.Items.Any(i => i.Name == "Lonely Gem"), Is.False);
        Assert.That(plan.Pending.Any(p => (string?)p["name"] == "Lonely Gem"), Is.True);
    }

    [Test]
    public void AKnownTeleportWithTheSameLandingIsConfirmed()
    {
        var known = new MapTeleport("gem", "Test Sending Gem", WorldPoint.FromCell(0x00070145, 71, -80, 0), new CellPos(0x00070145, 71, -80, 0),
            false, "ilt", "ilt-tn-gem", new JsonObject());
        var s = new SpoolScript(100);
        var from = SpoolScript.Pos("DA55001D", 30, 30);
        foreach (var m in new[] { 1, 5 })
            s.Teleport(s.T(18, m), from, SpoolScript.Pos("00070145", 70, -80), SpoolScript.ViaItem(s.T(18, m), "Test Sending Gem"));

        var plan = _sb.Plan(NavAtlas.Create(teleports: new[] { known }), null, s);

        Assert.That(plan.Items, Is.Empty);
        Assert.That(Count(plan, "confirmed"), Is.EqualTo(1));
    }

    // ------------------------------------------------------------------------------------------------------ absent

    private static SpoolScript Visits(int pid, string day, int count, string lb = "DA55", int[][]? grid = null)
    {
        var s = new SpoolScript(pid, day);
        for (var i = 0; i < count; i++)
            s.Visit(s.T(10 + i, 5), lb, s.T(10 + i, 0), grid ?? new[] { new[] { 1, 1 } });
        return s;
    }

    [Test]
    public void AbsentNeedsThreeCoveringVisitsOverTwoDays()
    {
        var atlas = NavAtlas.Create(locations: new[] { Loc("Old Guard", "NPC", "DA55001D", 30, 30) });
        var plan = _sb.Plan(atlas, null, Visits(100, "2026-12-01", 2), Visits(101, "2026-12-02", 1));

        Assert.That(Count(plan, "absent"), Is.EqualTo(1));
        var op = plan.Items.Single();
        Assert.That(op.File, Is.EqualTo("atlas/locations.observed.json"));
        Assert.That(op.Id, Is.EqualTo("obs-absent-da55-old-guard"));
        Assert.That((string?)op.Json["op"], Is.EqualTo("remove"));
        Assert.That((string?)op.Json["match"]!["name"], Is.EqualTo("Old Guard"));
        Assert.That((string?)op.Json["added"], Is.EqualTo("2026-12-01"));
        Assert.That(op.Json["evidence"]!["visits"]!.GetValue<int>(), Is.EqualTo(3));
        Assert.That(plan.Report.Any(r => r.Code == "absent"), Is.True);
    }

    [Test]
    public void ThreeVisitsOnOneDayOrASingleVisitAreNotAbsent()
    {
        var atlas = NavAtlas.Create(locations: new[]
        {
            Loc("Old Guard", "NPC", "DA55001D", 30, 30),
            Loc("Lone Clerk", "NPC", "DB55001D", 30, 30),
        });
        var plan = _sb.Plan(atlas, new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc),
            Visits(100, "2026-12-01", 3), Visits(101, "2026-12-01", 1, "DB55"));

        Assert.That(plan.Items, Is.Empty);
        Assert.That(Count(plan, "absent"), Is.EqualTo(0));
        Assert.That(plan.Pending.Count(p => (string?)p["kind"] == "absent"), Is.EqualTo(2));
        // Stuck below the threshold for 14+ days (first covered 2026-12-01, now 2026-12-20).
        Assert.That(plan.Report.Count(r => r.Code == "stuck-below-threshold"), Is.EqualTo(2));
    }

    [Test]
    public void ARecordFarFromTheVisitedSquaresIsNotCovered()
    {
        var atlas = NavAtlas.Create(locations: new[] { Loc("Old Guard", "NPC", "DA55001D", 150, 150) });
        var plan = _sb.Plan(atlas, null, Visits(100, "2026-12-01", 2), Visits(101, "2026-12-02", 1));

        Assert.That(plan.Items, Is.Empty);
        Assert.That(plan.Pending, Is.Empty);
    }

    [Test]
    public void ASeenOrMovedRecordIsNeverAbsentAndNeitherIsASpawnSpot()
    {
        var atlas = NavAtlas.Create(
            locations: new[]
            {
                Loc("Seen Guard", "NPC", "DA55001D", 30, 30),
                Loc("Moved Guard", "NPC", "DA55001D", 35, 35),
            },
            portals: new[] { Portal("Spot Gate", "DA55001D", 40, 40, spawnGroup: "obs-portalgroup-da55-spot-gate") });
        var s = new SpoolScript(100);
        s.Sight(s.T(18, 0), 1, 1, "Seen Guard", "Npc", "DA55001D", 30, 30);
        s.Sight(s.T(18, 0, 1), 2, 2, "Moved Guard", "Npc", "DA55001D", 50, 35); // 15 m
        // Visits (same squares) cover everything three times over two days.
        var v1 = Visits(100, "2026-12-01", 2);
        v1.Lines.AddRange(s.Lines.Skip(1));
        var plan = _sb.Plan(atlas, null, v1, Visits(101, "2026-12-02", 1));

        Assert.That(Count(plan, "absent"), Is.EqualTo(0));
        Assert.That(Count(plan, "npc-moved"), Is.EqualTo(1));
        Assert.That(Count(plan, "confirmed"), Is.EqualTo(1));
    }

    [Test]
    public void IndoorRecordsAreCoveredByTheirCellOrANeighbour()
    {
        var atlas = NavAtlas.Create(locations: new[]
        {
            Loc("Cellar Clerk", "NPC", "01A30105", 3, 4),
            Loc("Far Clerk", "NPC", "01A30150", 3, 4),
        });
        SpoolScript Indoor(int pid, string day, int n)
        {
            var s = new SpoolScript(pid, day);
            for (var i = 0; i < n; i++)
                s.Visit(s.T(10 + i, 5), "01A3", s.T(10 + i, 0), cells: new[] { "01A30104", "01A30103" }, indoor: true);
            return s;
        }

        var plan = _sb.Plan(atlas, null, Indoor(100, "2026-12-01", 2), Indoor(101, "2026-12-02", 1));

        Assert.That(plan.Items.Select(i => i.Name), Is.EqualTo(new[] { "Cellar Clerk" }), "01A30104 is next to 01A30105; 01A30150 was never near");
    }

    // ------------------------------------------------------------------------------------------------------ determinism, persistence, odds and ends

    private SpoolScript[] BusyScripts()
    {
        var s = new SpoolScript(100);
        var d2 = new SpoolScript(101, "2026-12-02");
        s.Sight(s.T(18, 0), 1879048200, 40002, "Infinite Leaftide Buffer", "Npc", "DA55001D", 83.8, 106.3, 20);
        s.Sight(s.T(18, 0, 1), 1879048201, 40003, "Overseer Oliver", "Npc", "DA55001D", 82.2, 105.8, 20);
        d2.Sight(d2.T(9, 0), 1879048200, 40002, "Infinite Leaftide Buffer", "Npc", "DA55001D", 83.9, 106.3, 20);
        for (var i = 0; i < 3; i++)
        {
            s.Sight(s.T(19, i * 20), 5000 + i, 777, "Wandering Portal", "Portal", "DA55001D", 20 + i * 30, 30);
            s.Teleport(s.T(19, i * 20, 30), SpoolScript.Pos("DA55001D", 20, 30), SpoolScript.Pos("00070145", 70, -80),
                SpoolScript.ViaUse(s.T(19, i * 20, 20), 5000 + i, 777, "Wandering Portal", "Portal", SpoolScript.Pos("DA55001D", 20 + i * 30, 30)));
        }

        s.Sight(s.T(20, 0), 77, 77, "Oak Door", "Door", "DA55001D", 90, 90);
        s.Visit(s.T(20, 10), "DA55", s.T(20, 0), new[] { new[] { 3, 4 } });
        return new[] { s, d2 };
    }

    [Test]
    public void AnalysingTwiceAndAfterARebuildGivesIdenticalJson()
    {
        var atlas = NavAtlas.Create(locations: new[] { Loc("Old Guard", "NPC", "DA55001D", 30, 30) });
        var scripts = BusyScripts();
        string first, second;
        using (var db = _sb.Ingest(scripts))
        {
            var now = new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc);
            first = AnalysisSandbox.Json(Analyzer.BuildPlan(_sb.Options, db, now, atlas));
            second = AnalysisSandbox.Json(Analyzer.BuildPlan(_sb.Options, db, now, atlas));
        }

        Assert.That(second, Is.EqualTo(first));
        Assert.That(first, Does.Contain("obs-portalgroup-da55-wandering-portal"));

        // Rebuild: a fresh database from the same spool files, ingested in a different order of insertion.
        using var other = new AnalysisSandbox();
        foreach (var s in scripts.AsEnumerable().Reverse())
            s.WriteTo(other.Sandbox.Spool);
        using var db2 = other.Sandbox.OpenDb();
        new Ingestor(db2, other.Sandbox.Spool).IngestAll(false);
        var third = AnalysisSandbox.Json(Analyzer.BuildPlan(other.Options, db2, new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc), atlas));
        Assert.That(third, Is.EqualTo(first));
    }

    [Test]
    public void EntitiesAndVerdictsAreStoredAndReplacedEachPass()
    {
        using var db = _sb.Ingest(BusyScripts());
        var atlas = NavAtlas.Create();
        var now = new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc);
        Analyzer.BuildPlan(_sb.Options, db, now, atlas);
        var entities = ObserverDb.Count(db, "entity");
        var verdicts = ObserverDb.Count(db, "verdict");
        Assert.That(entities, Is.EqualTo(6)); // buffer (seen on two days), overseer, 3 portal spots, 1 door
        Assert.That(verdicts, Is.GreaterThan(0));

        Analyzer.BuildPlan(_sb.Options, db, now, atlas);
        Assert.That(ObserverDb.Count(db, "entity"), Is.EqualTo(entities));
        Assert.That(ObserverDb.Count(db, "verdict"), Is.EqualTo(verdicts));
        Assert.That(ObserverDb.Scalar(db, "SELECT sightings FROM entity WHERE name='Infinite Leaftide Buffer'"), Is.EqualTo(2));
        Assert.That(ObserverDb.Scalar(db, "SELECT days FROM entity WHERE name='Infinite Leaftide Buffer'"), Is.EqualTo(2));
        Assert.That(ObserverDb.Scalar(db, "SELECT stable_id FROM entity WHERE name='Overseer Oliver'"), Is.EqualTo("obs-npc-da55-overseer-oliver"));
        Assert.That(ObserverDb.Scalar(db, "SELECT code FROM verdict v JOIN entity e ON e.id=v.entity_id WHERE e.name='Overseer Oliver'"), Is.EqualTo("npc-new"));
    }

    [Test]
    public void AReadOnlyConnectionAnalysesWithoutWriting()
    {
        using (var db = _sb.Ingest(BusyScripts()))
        {
        }

        using var ro = ObserverDb.OpenRead(_sb.Sandbox.DbPath);
        var plan = Analyzer.BuildPlan(_sb.Options, ro, DateTime.UtcNow, NavAtlas.Create());
        Assert.That(plan.Items, Is.Not.Empty);
        Assert.That(ObserverDb.Count(ro, "entity"), Is.EqualTo(0));
    }

    [Test]
    public void UnsettledLandingsAndMonstersAndPlayersAreIgnored()
    {
        var s = new SpoolScript(100);
        var at = SpoolScript.Pos("DA55001D", 20, 30);
        s.Sight(s.T(18, 0), 5001, 1, "Test Gate", "Portal", "DA55001D", 20, 30);
        s.Sight(s.T(18, 0, 5), 9, 9, "Some Player", "Player", "DA55001D", 20, 30);
        s.Sight(s.T(18, 0, 6), 10, 10, "A Rat", "Monster", "DA55001D", 20, 30);
        s.Teleport(s.T(18, 5), at, SpoolScript.Pos("00070145", 70, -80), SpoolScript.ViaUse(s.T(18, 4), 5001, 1, "Test Gate", "Portal", at), settled: false);
        s.Teleport(s.T(18, 8), at, SpoolScript.Pos("00070145", 70, -80), SpoolScript.ViaUse(s.T(18, 7), 5001, 1, "Test Gate", "Portal", at), settled: false);

        var plan = _sb.Plan(null, null, s);

        Assert.That(plan.Items.Select(i => i.Name), Is.EqualTo(new[] { "Test Gate" }));
        Assert.That(plan.Items.Single().Json["entry"]!.AsObject().ContainsKey("dst"), Is.False);
    }

    [Test]
    public void ItemsAreSortedByFileThenId()
    {
        using var db = _sb.Ingest(BusyScripts());
        var plan = Analyzer.BuildPlan(_sb.Options, db, DateTime.UtcNow, NavAtlas.Create());
        var keys = plan.Items.Select(i => i.File + "|" + i.Id).ToList();
        Assert.That(keys, Is.EqualTo(keys.OrderBy(k => k, StringComparer.Ordinal).ToList()));
        Assert.That(plan.Items.Select(i => i.Id).Distinct().Count(), Is.EqualTo(plan.Items.Count), "ids are unique");
    }
}
