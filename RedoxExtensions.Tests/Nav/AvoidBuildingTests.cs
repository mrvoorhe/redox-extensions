using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

using NUnit.Framework;

using RedoxExtensions.AgentCli.NavEmit;
using RedoxExtensions.Nav;
using RynthCore.Plugin.RynthNav;

using static RedoxExtensions.Tests.NavEmit.FakeMeshProbe;

namespace RedoxExtensions.Tests.Nav;

/// <summary>PathOptions.AvoidBuildingFloors: legs round a building's outline where there is another way (worldmap.vec).</summary>
[TestFixture]
[Category("Nav")]
public class AvoidBuildingTests
{
    private static WorldPoint P(double x, double y, double z = 0) => new(x, y, z);

    // A port of RynthNav's LegsRoundABuildingAndOffWalls: two strips of ground joined by a room with a narrow way in from
    // each strip (the two not in line), and, the long way, a lane at the west end.
    private static SyntheticWorld Town(bool lane) => lane
        ? SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 190, 60), SyntheticWorld.Floor(0, 132, 190, 190), SyntheticWorld.Floor(0, 60, 30, 132),
            SyntheticWorld.Floor(70, 68, 114, 124), SyntheticWorld.Floor(72, 58, 84, 70), SyntheticWorld.Floor(100, 122, 112, 134))
        : SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 190, 60), SyntheticWorld.Floor(0, 132, 190, 190),
            SyntheticWorld.Floor(70, 68, 114, 124), SyntheticWorld.Floor(72, 58, 84, 70), SyntheticWorld.Floor(100, 122, 112, 134));

    private static readonly (double X, double Y)[] Outline = { (68, 62), (116, 62), (116, 130), (68, 130) };

    private static BuildingOutlines Outlines() => BuildingOutlines.FromPolygons(new[] { Outline });

    private static bool Enters(PathResult r)
    {
        for (var i = 1; i < r.Corners.Count; i++)
        {
            var a = r.Corners[i - 1].At;
            var b = r.Corners[i].At;
            var n = Math.Max(2, (int)Math.Ceiling(a.FlatDistanceTo(b) * 4));
            for (var k = 0; k <= n; k++)
            {
                var x = a.X + (b.X - a.X) * k / n;
                var y = a.Y + (b.Y - a.Y) * k / n;
                if (x > 72 && x < 112 && y > 64 && y < 128)
                    return true;
            }
        }

        return false;
    }

    private static PathResult Plan(NavData data, PathMode mode, bool avoid, PortalPolicy portals = PortalPolicy.Avoid) =>
        data.CreatePlanner().FindPath(P(150, 30), P(150, 162),
            new PathOptions { Mode = mode, Portals = portals, AvoidBuildingFloors = avoid, Guard = DetourGuard.None });

    [TestCase(PathMode.Direct)]
    [TestCase(PathMode.Graph)]
    public void LegsGoRoundABuildingByTheLaneOnlyWhenAsked(PathMode mode)
    {
        using var world = Town(lane: true);
        using var data = world.Open();
        data.SetBuildings(Outlines());

        var off = Plan(data, mode, false);
        var on = Plan(data, mode, true);

        Assert.That(off.Status, Is.EqualTo(PathStatus.Ok), off.Note);
        Assert.That(Enters(off), Is.True, "without the flag the leg goes through the building");
        Assert.That(on.Status, Is.EqualTo(PathStatus.Ok), on.Note);
        Assert.That(Enters(on), Is.False, "with it the leg goes round");
        Assert.That(on.Corners.Any(c => c.At.X < 32), Is.True, "...by the west lane");
        Assert.That(on.Length2D, Is.GreaterThan(off.Length2D));
    }

    [TestCase(PathMode.Direct, PortalPolicy.Avoid)]
    [TestCase(PathMode.Direct, PortalPolicy.Strict)]
    [TestCase(PathMode.Graph, PortalPolicy.Avoid)]
    [TestCase(PathMode.Graph, PortalPolicy.Strict)]
    public void WhenTheBuildingIsTheOnlyWayItIsWalkedThrough(PathMode mode, PortalPolicy portals)
    {
        using var world = Town(lane: false);
        using var data = world.Open();
        data.SetBuildings(Outlines());

        var on = Plan(data, mode, true, portals);

        Assert.That(on.Status, Is.EqualTo(PathStatus.Ok), on.Note);
        Assert.That(Enters(on), Is.True);
        Assert.That(on.FellBack, Is.False, "giving way on buildings is not the portal fallback");
        if (mode == PathMode.Direct)
            Assert.That(on.Note, Does.Contain("no way round the building floors"));
    }

    [Test]
    public void StrictPortalsStillGoRoundTheBuilding()
    {
        using var world = Town(lane: true);
        using var data = world.Open();
        data.SetBuildings(Outlines());

        var on = Plan(data, PathMode.Direct, true, PortalPolicy.Strict);

        Assert.That(on.Status, Is.EqualTo(PathStatus.Ok), on.Note);
        Assert.That(Enters(on), Is.False);
    }

    [Test]
    public void TheFlagWithoutOutlinesSaysSoAndPlansAsBefore()
    {
        using var world = Town(lane: true);
        using var data = world.Open();
        data.SetBuildings(null);

        var off = Plan(data, PathMode.Direct, false);
        var on = Plan(data, PathMode.Direct, true);

        Assert.That(on.Note, Does.Contain("no building outlines (worldmap.vec)"));
        Assert.That(off.Note, Does.Not.Contain("worldmap.vec"));
        Assert.That(on.Length2D, Is.EqualTo(off.Length2D).Within(0.01));
    }

    [Test]
    public void TheOutlinesAreReadFromTheNavDataFolder()
    {
        using var world = Town(lane: true);
        File.WriteAllBytes(Path.Combine(world.Dir, BuildingOutlines.FileName), VecFile());
        using var data = world.Open();

        var on = Plan(data, PathMode.Direct, true);

        Assert.That(data.Buildings, Is.Not.Null);
        Assert.That(data.Buildings!.Count, Is.EqualTo(1));
        Assert.That(Enters(on), Is.False, on.Note);
    }

    [Test]
    public void NoFileMeansNoOutlines()
    {
        using var world = Town(lane: true);
        using var data = world.Open();

        Assert.That(data.Buildings, Is.Null);
    }

    // Ported from RynthNav's BuildingOutlinesFile: two buildings (in map cells, 24 yd) and a road segment.
    private static byte[] VecFile()
    {
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms))
        {
            w.Write(new[] { (byte)'R', (byte)'V', (byte)'E', (byte)'C' });
            w.Write(1u);
            w.Write(1u);
            w.Write(0u);
            w.Write((byte)4);
            // Outline (68,62)-(116,130) in map cells of 24 yards.
            foreach (var (x, y) in Outline)
            {
                w.Write((float)(x / 24.0));
                w.Write((float)(y / 24.0));
            }
        }

        return ms.ToArray();
    }

    [Test]
    public void BuildingOutlinesFile()
    {
        var dir = Path.Combine(TestContext.CurrentContext.WorkDirectory, "vec-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, BuildingOutlines.FileName);
            using (var w = new BinaryWriter(File.Create(file)))
            {
                w.Write(new[] { (byte)'R', (byte)'V', (byte)'E', (byte)'C' });
                w.Write(1u);
                w.Write(2u);
                w.Write(1u);
                w.Write((byte)4);
                foreach (var (x, y) in new[] { (10f, 10f), (11f, 10f), (11f, 11f), (10f, 11f) })
                {
                    w.Write(x);
                    w.Write(y);
                }

                w.Write((byte)3);
                foreach (var (x, y) in new[] { (20f, 20f), (21f, 20f), (20f, 21f) })
                {
                    w.Write(x);
                    w.Write(y);
                }

                w.Write((ushort)0);
                w.Write((ushort)0);
                w.Write((ushort)1);
                w.Write((ushort)0);
            }

            var b = BuildingOutlines.Load(file);
            Assert.That(b, Is.Not.Null);
            Assert.That(b!.Count, Is.EqualTo(2));
            Assert.That(b.Inside(10.5 * 24, 10.5 * 24), Is.EqualTo(0), "inside the square");
            Assert.That(b.Inside(11.2 * 24, 10.5 * 24), Is.EqualTo(-1), "4.8 yd outside: not inside");
            Assert.That(b.Inside(11.2 * 24, 10.5 * 24, margin: 5), Is.EqualTo(0), "...but within a 5 yd margin");
            Assert.That(b.Inside(20.2 * 24, 20.2 * 24), Is.EqualTo(1));
            Assert.That(b.Inside(20.9 * 24, 20.9 * 24), Is.EqualTo(-1), "the triangle, not its bounding box");
            Assert.That(b.Inside(-5, -5), Is.EqualTo(-1), "off the map: none");
            File.WriteAllBytes(Path.Combine(dir, "bad.vec"), new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 });
            Assert.That(BuildingOutlines.Load(Path.Combine(dir, "bad.vec")), Is.Null);
            Assert.That(BuildingOutlines.Load(Path.Combine(dir, "none.vec")), Is.Null);
            var fromPolys = BuildingOutlines.FromPolygons(new[] { new (double, double)[] { (0, 0), (10, 0), (10, 10), (0, 10) } });
            Assert.That(fromPolys.Inside(5, 5), Is.EqualTo(0));
            Assert.That(fromPolys.Inside(15, 5), Is.EqualTo(-1));
        }
        finally
        {
            try
            {
                Directory.Delete(dir, true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Test]
    public void TheRealWorldmapVecReadsWhenInstalled()
    {
        var location = NavDataLocator.Resolve(new NavDataOptions(), Environment.GetEnvironmentVariable, out var why);
        if (location.Dir == null || !File.Exists(Path.Combine(location.Dir, BuildingOutlines.FileName)))
            Assert.Ignore("No worldmap.vec in the local NavData: " + why);

        var all = BuildingOutlines.Load(Path.Combine(location.Dir, BuildingOutlines.FileName));

        Assert.That(all, Is.Not.Null);
        Assert.That(all!.Count, Is.GreaterThan(1000));
    }

    [Test]
    public void NavEmitCarriesTheOptionToEveryPlan()
    {
        var probe = new RedoxExtensions.Tests.NavEmit.FakeMeshProbe();
        string Nav(double x, double y) => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"nav:{(Base + x - 24468) / 240},{(Base + y - 24468) / 240},0");
        string Request(string options) =>
            "{\"start\":\"" + Nav(0, 0) + "\"," + options + "\"legs\":[{\"kind\":\"walk\",\"to\":\"" + Nav(60, 0) + "\"}]}";

        new TripEmitter(probe).Emit(NavEmitRequest.Parse(JsonNode.Parse(Request("\"options\":{\"avoid_building_floors\":true},"))!));
        Assert.That(probe.Requests, Is.Not.Empty);
        Assert.That(probe.Requests.All(r => r.AvoidBuildingFloors), Is.True);

        probe.Requests.Clear();
        new TripEmitter(probe).Emit(NavEmitRequest.Parse(JsonNode.Parse(Request(""))!));
        Assert.That(probe.Requests, Is.Not.Empty);
        Assert.That(probe.Requests.Any(r => r.AvoidBuildingFloors), Is.False, "off by default");
    }
}
