using System;
using System.Linq;

using NUnit.Framework;

using RedoxExtensions.Nav;
using RedoxExtensions.Nav.Indoor;
using RedoxExtensions.Tests.Nav.RealData;

namespace RedoxExtensions.Tests.Nav;

[TestFixture]
public class DungeonPlaceTests
{
    private const ushort Dungeon = 0x01E9;
    private const string NpcCell = "01E901AD";

    private static MapLocation Npc(string name, string cell = NpcCell) =>
        new(name, "NPC", null, null, "base", null) { CellId = cell, Place = "dungeon" };

    private static MapPortal Portal(string name, double ew, double ns, string destCell = "01E90100", bool quest = false, bool closed = false) =>
        new(WorldPoint.FromNav(ew, ns), null, name, null, 0, 0, "base", null) { DestCellId = destCell, Quest = quest, Closed = closed };

    [Test]
    public void ADungeonNpcIsFoundAtItsPortalIn()
    {
        var atlas = NavAtlas.Create(new[] { Portal("Way In", 10, 20) }, new[] { Npc("Brannoc the Smith") });

        var m = PlaceSearch.Resolve(atlas, "brannoc");

        Assert.That(m.Inside, Is.Not.Null);
        Assert.That(m.Inside!.Landblock, Is.EqualTo(Dungeon));
        Assert.That(m.Inside.Landcell, Is.EqualTo(0x01E901ADu));
        Assert.That(m.Inside.Entrance.Name, Is.EqualTo("Way In"));
        Assert.That(m.Inside.At, Is.Null);
        Assert.That(m.Point.FlatDistanceTo(WorldPoint.FromNav(10, 20)), Is.LessThan(0.01));
        Assert.That(m.IndoorCell, Is.Null);
    }

    [Test]
    public void TheEntranceIsOpenNotDestroyedNeedsNoQuestAndIsNearest()
    {
        var atlas = NavAtlas.Create(new[]
        {
            Portal("Near But Quest", 1, 1, quest: true),
            Portal("Near But Closed", 1, 1.01, closed: true),
            Portal("Destroyed Portal to Somewhere", 1, 1.02),
            Portal("Elsewhere", 1, 1.03, destCell: "01EA0100"),
            Portal("Far", 30, 30),
            Portal("Farther", 60, 60),
        }, new[] { Npc("Brannoc") });

        var m = PlaceSearch.Resolve(atlas, "Brannoc", near: WorldPoint.FromNav(1, 1));

        Assert.That(m.Inside!.Entrance.Name, Is.EqualTo("Far"));
    }

    [Test]
    public void AQuestPortalIsUsedWhenItIsTheOnlyWayIn()
    {
        var atlas = NavAtlas.Create(new[] { Portal("Quest Door", 5, 5, quest: true) }, new[] { Npc("Brannoc") });

        Assert.That(PlaceSearch.Resolve(atlas, "Brannoc").Inside!.Entrance.Quest, Is.True);
    }

    [Test]
    public void ADungeonNpcWithNoWayInSaysSo()
    {
        var atlas = NavAtlas.Create(new[] { Portal("Shut", 5, 5, closed: true) }, new[] { Npc("Brannoc") });

        Assert.That(PlaceSearch.Find(atlas, "Brannoc"), Is.Empty);
        var e = Assert.Throws<PlaceSearchException>(() => PlaceSearch.Resolve(atlas, "Brannoc"));
        Assert.That(e!.Message, Does.Contain("inside a dungeon").And.Contain("no open portal"));
    }

    [Test]
    public void ASightingInADungeonKeepsItsSpotButIsReachedThroughThePortal()
    {
        var cell = new CellPos(0x01E901AD, 40, -20, -6);
        var seen = new MapLocation("Brannoc", "NPC", cell.ToWorld(), cell, "ilt", "obs-1") { CellId = NpcCell, CellOnly = true };
        var atlas = NavAtlas.Create(new[] { Portal("Way In", 10, 20) }, new[] { seen });

        var m = PlaceSearch.Resolve(atlas, "Brannoc");

        Assert.That(m.Inside!.At, Is.EqualTo(cell));
        Assert.That(m.Point.FlatDistanceTo(WorldPoint.FromNav(10, 20)), Is.LessThan(0.01));
    }

    [Test]
    public void ABuildingSightingStaysAMapPlace()
    {
        var shop = new MapLocation("Town Shop", "Landmark", WorldPoint.FromNav(33.5, 42.1), null, "base", null) { CellId = "A9B40021" };
        var cell = new CellPos(0xA9B40105, 80, 70, 94);
        var seen = new MapLocation("Shopkeeper", "Vendor", cell.ToWorld(), cell, "ilt", "obs-2") { CellId = "A9B40105", CellOnly = true };
        var atlas = NavAtlas.Create(new[] { Portal("Into Town", 1, 1, destCell: "A9B40105") }, new[] { shop, seen });

        var m = PlaceSearch.Resolve(atlas, "Shopkeeper");

        Assert.That(atlas.IsDungeonLandblock(0xA9B4), Is.False);
        Assert.That(m.Inside, Is.Null);
        Assert.That(m.IndoorCell, Is.EqualTo(cell));
    }

    [Test]
    public void PortalsAndDungeonsAreWaysInNotPlacesInside()
    {
        var inner = new MapLocation("Inner Portal", "Portal", null, null, "base", null) { CellId = "01E90150", Place = "dungeon" };
        var atlas = NavAtlas.Create(new[] { Portal("Way In", 10, 20) }, new[] { inner, Npc("Brannoc") });

        Assert.That(PlaceSearch.DungeonCell(atlas, inner), Is.Null);
        Assert.That(PlaceSearch.Find(atlas, "Inner Portal"), Is.Empty);
    }

    [Test]
    [Category("NavData")]
    public void MiniFixtureBarkeepIsReachedThroughTheNearestTownNetworkPortal()
    {
        using var data = RealDataLocator.OpenMiniOrSkip();

        var holtburg = PlaceSearch.Resolve(data.Atlas, "Barkeep Hosaam", near: WorldPoint.FromNav(33.6, 42.1));
        var arwic = PlaceSearch.Resolve(data.Atlas, "Barkeep Hosaam", near: WorldPoint.FromNav(56.65, 33.27));

        Assert.That(holtburg.Inside, Is.Not.Null);
        Assert.That(holtburg.Inside!.Landcell, Is.EqualTo(0x00070114u));
        Assert.That(holtburg.Inside.Entrance.CellId, Is.EqualTo("A9B40003"));
        Assert.That(holtburg.Inside.Entrance.DestCellId, Is.EqualTo("00070143"));
        Assert.That(arwic.Inside!.Entrance.CellId, Is.EqualTo("C6A9001B"));
        Assert.That(holtburg.Distance, Is.LessThan(100));
    }
}

[TestFixture]
[Category("Dats")]
public class DungeonPlaceDatsTests
{
    private IndoorPathfinder? _pf;

    [OneTimeSetUp]
    public void OpenDats()
    {
        var loc = DatSource.Resolve(new DatSourceOptions(), Environment.GetEnvironmentVariable);
        if (loc.Found)
            _pf = new IndoorPathfinder(loc);
    }

    [OneTimeTearDown]
    public void CloseDats() => _pf?.Dispose();

    private IndoorPathfinder Pathfinder()
    {
        if (_pf == null)
            Assert.Ignore("No AC client dats");
        return _pf!;
    }

    [Test]
    public void StandInIsOnTheCellsFloorAndClearOfItsWalls()
    {
        var spot = Pathfinder().StandIn(0x00070114);

        Assert.That(spot, Is.Not.Null);
        Assert.That(spot!.Value.Landcell, Is.EqualTo(0x00070114u));
        var hit = Pathfinder().Locate(spot.Value.ToWorld(), 0x0007, out _);
        Assert.That(hit?.Landcell, Is.EqualTo(0x00070114u));
    }

    [Test]
    public void StandInHasNothingForAnOutdoorOrUnknownCell()
    {
        Assert.That(Pathfinder().StandIn(0xA9B40021), Is.Null);
        Assert.That(Pathfinder().StandIn(0x0007FFF0), Is.Null);
    }

    [Test]
    public void TheTownNetworkLandingWalksToABarkeep()
    {
        var pf = Pathfinder();
        var landing = pf.StandIn(0x00070143);
        var barkeep = pf.StandIn(0x00070114);
        Assert.That(landing, Is.Not.Null);
        Assert.That(barkeep, Is.Not.Null);

        var r = pf.FindPath(landing!.Value, barkeep!.Value, new IndoorOptions());

        Assert.That(r.Status, Is.EqualTo(PathStatus.Ok), r.Note);
        Assert.That(barkeep.Value.Z, Is.LessThan(0.5), "the floor in front of the bar, not the raised floor behind it");
        Assert.That(r.Corners[^1].At.DistanceTo(barkeep.Value.ToWorld()), Is.LessThan(1.0));
        TestContext.Out.WriteLine($"landing {landing.Value.Format()} to barkeep {barkeep.Value.Format()}: {r.Length3D:F1} m, {r.Cells.Count} cells");
    }
}
