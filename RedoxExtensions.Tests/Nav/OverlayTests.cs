using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using NUnit.Framework;

using RedoxExtensions.Nav;

namespace RedoxExtensions.Tests.Nav;

[TestFixture]
[Category("Nav")]
public class OverlayTests
{
    private string _root = "";

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(TestContext.CurrentContext.WorkDirectory, "overlay-" + Guid.NewGuid().ToString("N"));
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

    private string Write(string layer, string relative, string json)
    {
        var path = Path.Combine(_root, layer, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, json);
        return path;
    }

    private IReadOnlyList<OverlayLayer> Layers(params string[] names) =>
        names.Select(n => new OverlayLayer(n, Path.Combine(_root, n))).ToList();

    private NavDataLocation Location(params string[] layers) =>
        new(_root, "test", null, null, NavDataState.Ok, "full", null, "ilt", _root, Layers(layers), Array.Empty<string>());

    private static string Avoid(params string[] entries) =>
        "{\"schema\":\"redox-navoverlay/avoid/1\",\"entries\":[" + string.Join(",", entries) + "]}";

    private static string Links(params string[] entries) =>
        "{\"schema\":\"redox-navoverlay/links/1\",\"entries\":[" + string.Join(",", entries) + "]}";

    private static string Locs(params string[] ops) =>
        "{\"schema\":\"redox-navoverlay/locations/1\",\"server\":\"x\",\"ops\":[" + string.Join(",", ops) + "]}";

    private static string Circle(string id, double x, double y, double r, string use = "both") =>
        $"{{\"id\":\"{id}\",\"kind\":\"npc\",\"shape\":\"circle\",\"at\":{{\"cell\":\"00000001\",\"x\":{x},\"y\":{y},\"z\":0}},\"radius\":{r},\"use\":\"{use}\"}}";

    private static string AddPortal(string id, string name, double x, double y, string confidence = "manual") =>
        $"{{\"op\":\"add\",\"id\":\"{id}\",\"confidence\":\"{confidence}\",\"entry\":{{\"name\":\"{name}\",\"type\":\"Portal\",\"cell\":\"00000001\",\"x\":{x},\"y\":{y},\"z\":0}}}}";

    [Test]
    public void GeometryAddsUpAcrossLayersAndALaterLayerCanDisableAnEarlierEntry()
    {
        Write("common", "geometry/avoid.json", Avoid(Circle("a-1", 10, 10, 2), Circle("a-2", 20, 20, 2)));
        Write("ilt", "geometry/avoid.json", Avoid(Circle("b-1", 30, 30, 2, "steer"), "{\"op\":\"disable\",\"id\":\"a-1\"}"));

        var overlay = NavOverlay.Load(Location("common", "ilt"));

        Assert.That(overlay.AvoidAreas.Select(a => a.Id), Is.EqualTo(new[] { "a-2", "b-1" }));
        Assert.That(overlay.AvoidAreas.Select(a => a.Layer), Is.EqualTo(new[] { "common", "ilt" }));
        Assert.That(overlay.AvoidAreas.Select(a => a.Hard), Is.EqualTo(new[] { true, false }));
        Assert.That(overlay.Layers.Select(l => l.Name), Is.EqualTo(new[] { "common", "ilt" }));
        Assert.That(overlay.Layers[0].Avoid, Is.EqualTo(1));
    }

    [Test]
    public void UnknownSchemaDuplicateIdAndBadEntriesAreWarningsNotErrors()
    {
        Write("common", "geometry/avoid.json", Avoid(Circle("a-1", 10, 10, 2), "{\"id\":\"bad\",\"kind\":\"npc\",\"shape\":\"circle\"}"));
        Write("ilt", "geometry/avoid.json", Avoid(Circle("a-1", 99, 99, 2)));
        Write("ilt", "geometry/links.json", "{\"schema\":\"redox-navoverlay/links/2\",\"entries\":[]}");

        var overlay = NavOverlay.Load(Location("common", "ilt"));

        Assert.That(overlay.AvoidAreas.Select(a => a.Id), Is.EqualTo(new[] { "a-1" }));
        Assert.That(overlay.AvoidAreas[0].Center.X, Is.EqualTo(10));
        Assert.That(overlay.Warnings, Has.Some.Contains("duplicate id a-1"));
        Assert.That(overlay.Warnings, Has.Some.Contains("bad skipped"));
        Assert.That(overlay.Warnings, Has.Some.Contains("schema major 2"));
    }

    [Test]
    public void ProposedAtlasFilesAreNotLoaded()
    {
        Write("common", "atlas/wiki.proposed.json", Locs(AddPortal("p-1", "Seed", 10, 10, "wiki")));
        Write("common", "atlas/locations.json", Locs(AddPortal("p-2", "Live", 20, 20)));

        var overlay = NavOverlay.Load(Location("common"));
        var atlas = NavAtlas.Load(Location("common"), overlay);

        Assert.That(atlas.Portals.Select(p => p.Name), Is.EqualTo(new[] { "Live" }));
        Assert.That(atlas.Portals[0].Layer, Is.EqualTo("common"));
        Assert.That(atlas.Portals[0].OpId, Is.EqualTo("p-2"));
    }

    [Test]
    public void AtlasOpsApplyRemoveThenOverrideThenAddPerLayerAndLaterLayersWin()
    {
        Write("common", "atlas/locations.json", Locs(
            AddPortal("c-1", "Gate", 10, 10, "wiki"),
            AddPortal("c-2", "Arch", 50, 50)));
        Write("ilt", "atlas/locations.json", Locs(
            AddPortal("i-add", "Gate", 12, 10),
            "{\"op\":\"remove\",\"id\":\"i-rm\",\"match\":{\"name\":\"gate\"}}",
            "{\"op\":\"override\",\"id\":\"i-ov\",\"match\":{\"name\":\"Arch\"},\"set\":{\"minLevel\":40,\"dest\":{\"cell\":\"00000001\",\"x\":150,\"y\":150,\"z\":0}}}",
            "{\"op\":\"remove\",\"id\":\"i-miss\",\"match\":{\"name\":\"Nothing\"}}"));

        var loc = Location("common", "ilt");
        var overlay = NavOverlay.Load(loc);
        var atlas = NavAtlas.Load(loc, overlay);

        Assert.That(atlas.Portals.Select(p => (p.Name, p.Layer, p.OpId)),
            Is.EquivalentTo(new[] { ("Arch", "ilt", "i-ov"), ("Gate", "ilt", "i-add") }));
        var arch = atlas.Portals.Single(p => p.Name == "Arch");
        Assert.That(arch.MinLevel, Is.EqualTo(40));
        Assert.That(arch.Destination!.Value.X, Is.EqualTo(150).Within(0.001));
        Assert.That(atlas.Warnings, Has.Some.Contains("overlay-unmatched: i-miss"));
    }

    [Test]
    public void AHigherConfidenceAddReplacesAWikiSeedButNotTheOtherWayRound()
    {
        Write("common", "atlas/locations.json", Locs(AddPortal("w-1", "Gate", 10, 10, "wiki")));
        Write("ilt", "atlas/locations.json", Locs(AddPortal("i-1", "Gate", 11, 10, "observed")));
        var loc = Location("common", "ilt");
        var atlas = NavAtlas.Load(loc, NavOverlay.Load(loc));
        Assert.That(atlas.Portals.Select(p => p.OpId), Is.EqualTo(new[] { "i-1" }));

        Write("common", "atlas/locations.json", Locs(AddPortal("o-1", "Gate", 10, 10, "observed")));
        Write("ilt", "atlas/locations.json", Locs(AddPortal("w-2", "Gate", 11, 10, "wiki")));
        atlas = NavAtlas.Load(loc, NavOverlay.Load(loc));
        Assert.That(atlas.Portals.Select(p => p.OpId), Is.EqualTo(new[] { "o-1" }));
        Assert.That(atlas.Warnings, Has.Some.Contains("duplicate add skipped: w-2"));
    }

    [Test]
    public void ObservedGeometryLoadsAfterHandWrittenAndCountsAsObserved()
    {
        Write("ilt", "geometry/avoid.observed.json", Avoid(Circle("obs-npc-1", 40, 40, 2)));
        Write("ilt", "geometry/avoid.json", Avoid(Circle("a-1", 10, 10, 2)));
        Write("ilt", "geometry/links.observed.json", Links(
            "{\"id\":\"obs-nm-1\",\"kind\":\"nomesh\",\"shape\":\"circle\",\"at\":{\"cell\":\"00000001\",\"x\":5,\"y\":5,\"z\":0},\"radius\":3,\"action\":\"proven-or-straight\"}"));

        var overlay = NavOverlay.Load(Location("ilt"));

        Assert.That(overlay.AvoidAreas.Select(a => a.Id), Is.EqualTo(new[] { "a-1", "obs-npc-1" }));
        Assert.That(overlay.NoMesh.Select(a => a.Id), Is.EqualTo(new[] { "obs-nm-1" }));
        Assert.That(overlay.Layers[0].Observed, Is.EqualTo(2));
        Assert.That(overlay.Layers[0].Avoid, Is.EqualTo(2));
        Assert.That(overlay.Layers[0].Files, Is.EqualTo(new[] { "geometry/avoid.json", "geometry/avoid.observed.json", "geometry/links.observed.json" }));
        Assert.That(overlay.Warnings, Is.Empty);
    }

    [Test]
    public void ADuplicateIdAcrossHandWrittenAndObservedGeometryWarnsAndKeepsTheHandWrittenOne()
    {
        Write("ilt", "geometry/avoid.json", Avoid(Circle("same-id", 10, 10, 2)));
        Write("ilt", "geometry/avoid.observed.json", Avoid(Circle("same-id", 99, 99, 2), Circle("obs-2", 50, 50, 2)));

        var overlay = NavOverlay.Load(Location("ilt"));

        Assert.That(overlay.AvoidAreas.Select(a => a.Id), Is.EqualTo(new[] { "same-id", "obs-2" }));
        Assert.That(overlay.AvoidAreas[0].Center.X, Is.EqualTo(10));
        Assert.That(overlay.Warnings, Has.Some.Contains("duplicate id same-id"));
    }

    [Test]
    public void ADisableInHandWrittenGeometryRemovesAnObservedEntry()
    {
        Write("ilt", "geometry/avoid.json", Avoid("{\"op\":\"disable\",\"id\":\"obs-npc-1\"}"));
        Write("ilt", "geometry/avoid.observed.json", Avoid(Circle("obs-npc-1", 40, 40, 2)));

        var overlay = NavOverlay.Load(Location("ilt"));

        Assert.That(overlay.AvoidAreas, Is.Empty);
        Assert.That(overlay.Warnings, Is.Empty);
    }

    private static string ObservedPortal(string id, string name, double x, double y, string extra = "") =>
        $"{{\"op\":\"add\",\"id\":\"{id}\",\"confidence\":\"observed\",\"source\":\"observer\",\"added\":\"2026-12-01\"," +
        "\"evidence\":{\"sightings\":3,\"days\":2,\"first\":\"2026-11-30\",\"last\":\"2026-12-01\"}," +
        $"\"entry\":{{\"name\":\"{name}\",\"type\":\"Portal\",\"cell\":\"00000001\",\"x\":{x},\"y\":{y},\"z\":0{extra}}}}}";

    [Test]
    public void ObservedAtlasOpsApplyOverAWikiSeedAndKeepSpawnGroupAndTags()
    {
        Write("common", "atlas/locations.json", Locs(AddPortal("w-1", "Gate", 10, 10, "wiki")));
        Write("ilt", "atlas/portals.observed.json",
            "{\"schema\":\"redox-navoverlay/portals/1\",\"server\":\"ilt\",\"ops\":[" +
            ObservedPortal("obs-portal-1", "Gate", 11, 10, ",\"spawnGroup\":\"obs-portalgroup-0001-gate\",\"tags\":[\"spawn-spot\"]") + "," +
            ObservedPortal("obs-portal-2", "Gate", 90, 90, ",\"spawnGroup\":\"obs-portalgroup-0001-gate\",\"tags\":[\"spawn-spot\"]") + "]}");

        var loc = Location("common", "ilt");
        var overlay = NavOverlay.Load(loc);
        var atlas = NavAtlas.Load(loc, overlay);

        Assert.That(overlay.Warnings, Is.Empty);
        Assert.That(overlay.Layers.Single(l => l.Name == "ilt").Observed, Is.EqualTo(2));
        Assert.That(atlas.Portals.Select(p => p.OpId), Is.EquivalentTo(new[] { "obs-portal-1", "obs-portal-2" }));
        Assert.That(atlas.Portals.All(p => p.SpawnGroup == "obs-portalgroup-0001-gate"), Is.True);
        Assert.That(atlas.Portals.All(p => p.Tags!.SequenceEqual(new[] { "spawn-spot" })), Is.True);
        Assert.That(atlas.Warnings, Has.Some.Contains("replaced wiki seed w-1 by obs-portal-1"));
    }

    [Test]
    public void AnObservedOverrideInALaterLayerSetsSpawnGroupOnAHandWrittenPortal()
    {
        Write("common", "atlas/locations.json", Locs(AddPortal("c-1", "Gate", 10, 10)));
        Write("ilt", "atlas/locations.observed.json", Locs(
            "{\"op\":\"override\",\"id\":\"obs-ov\",\"confidence\":\"observed\",\"source\":\"observer\",\"match\":{\"name\":\"Gate\"},\"set\":{\"spawnGroup\":\"g-2\",\"tags\":[\"spawn-spot\"]}}"));

        var loc = Location("common", "ilt");
        var atlas = NavAtlas.Load(loc, NavOverlay.Load(loc));

        var gate = atlas.Portals.Single();
        Assert.That((gate.OpId, gate.Layer, gate.SpawnGroup), Is.EqualTo(("obs-ov", "ilt", "g-2")));
        Assert.That(gate.Tags, Is.EqualTo(new[] { "spawn-spot" }));
        Assert.That(atlas.Warnings, Is.Empty);
    }

    [Test]
    public void SpawnGroupOnTheOpItselfPassesThroughToo()
    {
        Write("ilt", "atlas/portals.observed.json",
            "{\"schema\":\"redox-navoverlay/portals/1\",\"ops\":[" +
            ObservedPortal("obs-p", "Arch", 20, 20).Replace("\"entry\"", "\"spawnGroup\":\"g-1\",\"entry\"") + "]}");

        var loc = Location("ilt");
        var atlas = NavAtlas.Load(loc, NavOverlay.Load(loc));

        Assert.That(atlas.Portals.Single().SpawnGroup, Is.EqualTo("g-1"));
    }

    [Test]
    public void AnOverlayPortalBendsThePathAndPortalAvoidOffLetsItThrough()
    {
        Write("ilt", "atlas/locations.json", Locs(AddPortal("i-1", "Hub Portal", 100, 60)));
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 200, 120));
        var from = new WorldPoint(20, 60, 0);
        var to = new WorldPoint(180, 60, 0);

        using (var data = world.Open(layers: Layers("ilt")))
        {
            Assert.That(data.Portals.Select(p => p.Name), Is.EqualTo(new[] { "Hub Portal" }));
            var bent = data.CreatePlanner().FindPath(from, to, new PathOptions { Mode = PathMode.Direct });
            Assert.That(bent.Status, Is.EqualTo(PathStatus.Ok), bent.Note);
            Assert.That(bent.Length2D, Is.GreaterThan(160.5));
            Assert.That(bent.PortalsAvoided, Is.GreaterThan(0));
        }

        Write("ilt", "geometry/links.json", Links(
            "{\"id\":\"off-1\",\"kind\":\"portal-avoid-off\",\"shape\":\"circle\",\"at\":{\"cell\":\"00000001\",\"x\":100,\"y\":60,\"z\":0},\"radius\":10,\"portals\":[\"*\"]}"));
        using (var data = world.Open(layers: Layers("ilt")))
        {
            var straight = data.CreatePlanner().FindPath(from, to, new PathOptions { Mode = PathMode.Direct });
            Assert.That(straight.Length2D, Is.EqualTo(160).Within(0.5));
        }
    }

    [Test]
    public void HardAndSoftStaticAvoidAreasKeepThePathOutside()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 200, 120));
        var from = new WorldPoint(20, 60, 0);
        var to = new WorldPoint(180, 60, 0);
        foreach (var use in new[] { "both", "steer" })
        {
            Write("ilt", "geometry/avoid.json", Avoid(Circle("c-" + use, 100, 60, 6, use)));
            using var data = world.Open(layers: Layers("ilt"));
            var result = data.CreatePlanner().FindPath(from, to, new PathOptions { Mode = PathMode.Direct });
            Assert.That(result.Status, Is.EqualTo(PathStatus.Ok), result.Note);
            Assert.That(result.Length2D, Is.GreaterThan(160.1), use);
            foreach (var (a, b) in result.Corners.Zip(result.Corners.Skip(1)))
                Assert.That(SegmentDistance(100, 60, a.At, b.At), Is.GreaterThanOrEqualTo(5.9), use);
        }
    }

    [Test]
    public void APolygonEntryIsLoadedInWorldUnitsAndPlannedAsAPolygon()
    {
        Write("ilt", "geometry/avoid.json", Avoid(
            "{\"id\":\"p-arm\",\"kind\":\"server-object\",\"shape\":\"polygon\",\"lb\":\"0000\",\"points\":[[60,20],[60,110],[160,110],[160,100],[70,100],[70,20]],\"use\":\"filter\"}",
            "{\"id\":\"p-far\",\"kind\":\"server-object\",\"shape\":\"polygon\",\"lb\":\"0101\",\"points\":[[1,2],[5,2],[5,6]],\"use\":\"steer\"}",
            "{\"id\":\"p-bad\",\"kind\":\"server-object\",\"shape\":\"polygon\",\"lb\":\"0000\",\"points\":[[1,1],[2,2]]}"));
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 200, 120));
        using var data = world.Open(layers: Layers("ilt"));

        var far = data.StaticAvoids.Single(a => a.Id == "p-far");
        Assert.That(far.Polygon![0], Is.EqualTo((193.0, 194.0)));
        Assert.That(far.Hard, Is.False);
        Assert.That(data.StaticAvoids.Single(a => a.Id == "p-arm").Hard, Is.True);
        Assert.That(data.Warnings, Has.Some.Contains("p-bad skipped"));

        var result = data.CreatePlanner().FindPath(new WorldPoint(20, 40, 0), new WorldPoint(180, 40, 0), new PathOptions { Mode = PathMode.Direct });
        Assert.That(result.Status, Is.EqualTo(PathStatus.Ok), result.Note);
        Assert.That(result.AvoidAreasCrossed, Is.Empty);
        Assert.That(result.Length2D, Is.InRange(160.5, 200.0));
        Assert.That(result.Corners.Any(c => c.At.X is > 55 and < 75 && c.At.Y < 20), Is.True, "round the arm's end");
    }

    [Test]
    public void ManualLinkAcrossAGapGivesManualLinkCornersAndDirectionIsHonoured()
    {
        Write("common", "geometry/links.json", Links(
            "{\"id\":\"gap-1\",\"kind\":\"link\",\"mode\":\"straight\",\"bidirectional\":false,\"from\":{\"cell\":\"00000001\",\"x\":55,\"y\":30,\"z\":0},\"to\":{\"cell\":\"00000001\",\"x\":105,\"y\":30,\"z\":6}}"));
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 60, 60), SyntheticWorld.Floor(100, 0, 160, 60, 6));
        using var data = world.Open(layers: Layers("common"));
        var planner = data.CreatePlanner();

        var forward = planner.FindPath(new WorldPoint(30, 30, 0), new WorldPoint(130, 30, 6), new PathOptions { Mode = PathMode.Direct });
        var back = planner.FindPath(new WorldPoint(130, 30, 6), new WorldPoint(30, 30, 0), new PathOptions { Mode = PathMode.Direct });
        var off = planner.FindPath(new WorldPoint(30, 30, 0), new WorldPoint(130, 30, 6),
            new PathOptions { Mode = PathMode.Direct, UseManualLinks = false });

        Assert.That(forward.Status, Is.EqualTo(PathStatus.Ok), forward.Note);
        Assert.That(forward.Corners.Count(c => c.LegIn == LegKind.ManualLink), Is.EqualTo(1));
        Assert.That(forward.ManualLinks, Is.EqualTo(new[] { "gap-1" }));
        Assert.That(forward.Length2D, Is.EqualTo(100).Within(2));
        Assert.That(back.Corners.Any(c => c.LegIn == LegKind.ManualLink), Is.False, "one-way link is not used backwards");
        Assert.That(off.Status, Is.Not.EqualTo(PathStatus.Ok));
    }

    [Test]
    public void ABidirectionalLinkIsUsedBackwards()
    {
        Write("common", "geometry/links.json", Links(
            "{\"id\":\"gap-2\",\"kind\":\"link\",\"mode\":\"straight\",\"bidirectional\":true,\"from\":{\"cell\":\"00000001\",\"x\":55,\"y\":30,\"z\":0},\"to\":{\"cell\":\"00000001\",\"x\":105,\"y\":30,\"z\":6}}"));
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 60, 60), SyntheticWorld.Floor(100, 0, 160, 60, 6));
        using var data = world.Open(layers: Layers("common"));

        var back = data.CreatePlanner().FindPath(new WorldPoint(130, 30, 6), new WorldPoint(30, 30, 0), new PathOptions { Mode = PathMode.Direct });

        Assert.That(back.Status, Is.EqualTo(PathStatus.Ok), back.Note);
        Assert.That(back.Corners.Count(c => c.LegIn == LegKind.ManualLink), Is.EqualTo(1));
    }

    [Test]
    public void ANoMeshAreaAtAnEndGivesNoMeshWithTheAreaId()
    {
        Write("common", "geometry/links.json", Links(
            "{\"id\":\"nm-1\",\"kind\":\"nomesh\",\"shape\":\"circle\",\"at\":{\"cell\":\"00000001\",\"x\":30,\"y\":30,\"z\":0},\"radius\":10,\"action\":\"proven-or-straight\"}"));
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 200, 120));
        using var data = world.Open(layers: Layers("common"));
        var planner = data.CreatePlanner();

        var start = planner.FindPath(new WorldPoint(32, 30, 0), new WorldPoint(150, 60, 0), new PathOptions());
        var goal = planner.FindPath(new WorldPoint(150, 60, 0), new WorldPoint(32, 30, 0), new PathOptions());

        Assert.That(start.Status, Is.EqualTo(PathStatus.NoMeshAtStart));
        Assert.That(start.Note, Does.Contain("nm-1"));
        Assert.That(goal.Status, Is.EqualTo(PathStatus.NoMeshAtGoal));
    }

    private static double SegmentDistance(double px, double py, WorldPoint a, WorldPoint b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y, l2 = dx * dx + dy * dy;
        var t = l2 < 1e-9 ? 0 : Math.Clamp(((px - a.X) * dx + (py - a.Y) * dy) / l2, 0, 1);
        return Math.Sqrt(Math.Pow(a.X + t * dx - px, 2) + Math.Pow(a.Y + t * dy - py, 2));
    }
}
