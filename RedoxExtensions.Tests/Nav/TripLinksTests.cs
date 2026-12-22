using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

using NUnit.Framework;

using RedoxExtensions.Nav;
using RedoxExtensions.Nav.Trips;

namespace RedoxExtensions.Tests.Nav;

/// <summary>Plan-TripPlanner §3: the links built from a made-up Atlas, and places as trip ends.</summary>
[TestFixture]
public class TripLinksTests
{
    private const string OutCell = "A9B40019";

    private static PortalRecord Record(string name, string cell, string? dest, string layer = "base", double? x = null, double y = 0) =>
        new(name, cell, x is { } v ? new CellPos(Convert.ToUInt32(cell, 16), v, y, 0) : null,
            x is { } w ? new CellPos(Convert.ToUInt32(cell, 16), w, y, 0).ToWorld() : null, dest, null, null, layer);

    private static TravelLinkSet Build(params PortalRecord[] records) => TravelLinks.Build(NavAtlas.Create(portalRecords: records));

    private static TownNetItem Item(string section, string key, string name, string json)
    {
        var o = JsonNode.Parse(json)!.AsObject();
        var cell = o["cell"] is { } c
            ? new CellPos(Convert.ToUInt32((string)c!, 16), (double)o["x"]!, (double)o["y"]!, (double)o["z"]!)
            : (CellPos?)null;
        return new TownNetItem(section, key, name, cell, "base", null, o);
    }

    private static TownNetwork Town() => new(
        new[] { Item("arrivals", "A1", "A1", """{"id":"A1","cell":"00070133","x":60,"y":-70,"z":0}""") },
        new[]
        {
            Item("entries", "E1", "Portal to Town Network",
                """{"cell":"A9B40019","x":10,"y":10,"z":0,"arrival":"A1","noOlthoi":true}"""),
        },
        new[]
        {
            Item("exits", "X1", "Portal to Arwic",
                """{"cell":"00070163","x":86,"y":-40,"z":0,"dest":{"cell":"C6A90009","x":46,"y":4,"z":42}}"""),
        },
        new[] { Item("walks", "A1>X1", "", """{"from":"A1","to":"X1","length":55.4}""") },
        Array.Empty<TownNetItem>(), Array.Empty<StaleWalk>());

    [Test]
    public void DungeonPortalsWithOnlyACellAreLinks()
    {
        var set = Build(Record("Surface", "000102C8", "26E5001D"));
        var link = set.Links.Single();
        Assert.That((link.From!.Value.Cell, link.From.Value.At, link.Land.Cell), Is.EqualTo((0x000102C8u, (WorldPoint?)null, 0x26E5001Du)));
    }

    [Test]
    public void TownNetworkAndAtlasRecordsOfOnePortalAreOneLink()
    {
        var atlas = NavAtlas.Create(townNet: Town(), portalRecords: new[] { Record("Portal to Arwic", "00070163", "C6A90009") });
        var set = TravelLinks.Build(atlas);
        Assert.That(set.Links.Count, Is.EqualTo(2));
        Assert.That(set.Merged, Is.EqualTo(1));
        var exit = set.Links.Single(l => l.Name == "Portal to Arwic");
        Assert.That(exit.From!.Value.At, Is.Not.Null);
        Assert.That(set.KnownWalks.Single().Meters, Is.EqualTo(55.4));
        Assert.That(set.TownNetLandblocks, Is.EquivalentTo(new ushort[] { 0x0007 }));
        Assert.That(set.Links.Single(l => l.Name == "Portal to Town Network").NoOlthoi, Is.True);
    }

    [Test]
    public void ASightingWithNoDestinationBorrowsItFromTheSamePortalNearby()
    {
        var set = Build(Record("Portal to Yaraq", OutCell, "7D64000D", x: 10),
            Record("Portal to Yaraq", OutCell, null, "ilt", x: 40));
        var link = set.Links.Single();
        Assert.That((link.Layer, link.Land.Cell, link.From!.Value.At!.Value.X % 192), Is.EqualTo(("ilt", 0x7D64000Du, 40.0)));
        Assert.That(set.LeftOut, Is.Empty);
    }

    [Test]
    public void OtherwiseItIsLeftOutWithAHint()
    {
        var set = Build(Record("Portal to Yaraq", OutCell, "7D64000D", x: 10),
            Record("Portal to Yaraq", "C6A90009", null, "ilt", x: 10));
        Assert.That(set.Links.Count, Is.EqualTo(1));
        var left = set.LeftOut.Single();
        Assert.That(left.Reason, Does.Contain("no destination"));
        Assert.That(left.Hint, Is.EqualTo("portals of that name lead to landblock 7D64"));

        var differ = Build(Record("Surface", OutCell, "7D64000D", x: 10), Record("Surface", OutCell, "C6A90009", x: 30),
            Record("Surface", OutCell, null, "ilt", x: 20));
        Assert.That(differ.LeftOut.Single().Reason, Does.Contain("different places"));
        Assert.That(differ.LeftOut.Single().Hint, Is.Null);
    }

    private static MapTeleport Teleport(string kind, string name, bool perCharacter, string trigger)
    {
        var record = new JsonObject
        {
            ["kind"] = kind,
            ["trigger"] = JsonNode.Parse(trigger),
            ["to"] = JsonNode.Parse("""{"cell":"00070145","x":70,"y":-80,"z":0}"""),
        };
        return new MapTeleport(kind, name, null, new CellPos(0x00070145, 70, -80, 0), perCharacter, "ilt", null, record);
    }

    private static MapLocation Npc(string name, string cell, string type = "NPC") =>
        new(name, type, null, null, "base", null) { CellId = cell };

    [Test]
    public void GemsRecallsAndNpcTeleports()
    {
        var recall = new MapRecall(2931, "Recall Aphus Lassel", null, null, "base", null,
            JsonNode.Parse("""{"spell":2931,"cell":"F6820033"}""")!.AsObject());
        var set = TravelLinks.Build(NavAtlas.Create(
            locations: new[] { Npc("Jonathan", "000102C8"), Npc("Statue", "000102C8"), Npc("Statue", "000202C8") },
            recalls: new[] { recall },
            teleports: new[]
            {
                Teleport("gem", "g", false, """{"item":"Town Network Sending Gem"}"""),
                Teleport("gem", "mine", true, """{"item":"My Gem"}"""),
                Teleport("npc", "j", false, """{"npc":"Jonathan"}"""),
                Teleport("npc", "s", false, """{"npc":"Statue"}"""),
                Teleport("npc", "n", false, """{"npc":"Nobody"}"""),
            }));
        Assert.That(set.Links.Select(l => l.Id), Is.EqualTo(new[] { "recall:2931", "gem:townnetworksendinggem", "npc:jonathan" }));
        Assert.That(set.Links.Where(l => l.Kind != LinkKind.Npc).All(l => l.From == null));
        Assert.That(set.LeftOut.Select(o => o.Reason), Has.Some.Contains("each character")
            .And.Some.Contains("2 places named 'Statue'").And.Some.Contains("no NPC, portal or vendor named 'Nobody'"));
        Assert.That(TripPlanner.RealSeconds(set.Links[2]), Is.EqualTo(42.5));
    }

    [Test]
    public void APersonInADungeonIsTheirOwnCellAndADungeonIsAllOfIt()
    {
        var npc = new MapLocation("Roderick", "NPC", null, null, "base", null) { CellId = "01F80374", Place = "dungeon" };
        var atlas = NavAtlas.Create(locations: new[] { npc }, dungeons: new[] { new MapDungeon("Mite Maze", 0x01F8) });
        Assert.That(TripPlaces.Resolve(atlas, "roderick").At!.Value.Cell, Is.EqualTo(0x01F80374u));
        Assert.That(TripPlaces.Resolve(atlas, "mite maze").Dungeon, Is.EqualTo(0x01F8));
        Assert.That(() => TripPlaces.Resolve(atlas, "nobody"), Throws.TypeOf<PlaceSearchException>());
    }

    [Test]
    public void ATownNetworkPortalIsNotRetailWhateverItsLayer()
    {
        var link = new TravelLink("portal:1", LinkKind.Portal, "Portal to Arwic", null, new TripPos(0xC6A90009, null)) { Layer = "base" };
        Assert.That(link.Retail, Is.True);
        Assert.That((link with { TownNet = true }).Retail, Is.False);
        Assert.That((link with { Layer = "ilt" }).Retail, Is.False);
    }

    [TestCase(null, null, true)]
    [TestCase(null, true, false)]
    [TestCase(null, false, true)]
    [TestCase(false, null, false)]
    [TestCase(true, true, true)]
    public void AGemIsUsedUpAsTheItemSaysElseTheOverlayElseYes(bool? item, bool? reusable, bool usedUp)
    {
        var profile = new TripProfile { Known = true, Gems = new[] { new CarriedGem("Arwic Gem", 1, item) } };
        var link = new TravelLink("gem:1", LinkKind.Gem, "Arwic Gem", null, new TripPos(0xC6A90009, null)) { Item = "Arwic Gem", Reusable = reusable };
        Assert.That(profile.UsesUp(link), Is.EqualTo(usedUp));
        Assert.That(profile.UsesUp(link with { Kind = LinkKind.Portal }), Is.False);
    }
}
