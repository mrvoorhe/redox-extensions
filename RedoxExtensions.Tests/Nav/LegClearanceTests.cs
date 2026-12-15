using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

using NUnit.Framework;

using RedoxExtensions.AgentCli;
using RedoxExtensions.Nav;

namespace RedoxExtensions.Tests.Nav;

/// <summary>
/// Legs (not only corners) kept off walls in the planner, and rectl nav clearance, on a floor with a box-shaped hole
/// (a building's footprint): world x 60..80, y 40..60; the mesh's edge sits the agent radius (0.5 m) outside it.
/// </summary>
[TestFixture]
[Category("Nav")]
public class LegClearanceTests
{
    private const double HoleWestEdge = 59.5;
    private SyntheticWorld _world = null!;

    [OneTimeSetUp]
    public void SetUp()
    {
        _world = SyntheticWorld.Bake(
            SyntheticWorld.Floor(0, 0, 190, 40), SyntheticWorld.Floor(0, 60, 190, 120),
            SyntheticWorld.Floor(0, 40, 60, 60), SyntheticWorld.Floor(80, 40, 190, 60));
        File.WriteAllText(Path.Combine(_world.Dir, "navdata.id"), "synthetic");
    }

    [OneTimeTearDown]
    public void TearDown() => _world.Dispose();

    private static WorldPoint P(double x, double y, double z = 0) => new(x, y, z);

    /// <summary>The least wall distance along the path's legs, every 0.25 m, leaving out <paramref name="skipEnds"/> m at its two ends.</summary>
    private static double LegsMin(IPathPlanner planner, PathResult r, double skipEnds = 0)
    {
        var min = double.MaxValue;
        var start = r.Corners[0].At;
        var goal = r.Corners[^1].At;
        for (var i = 1; i < r.Corners.Count; i++)
        {
            var a = r.Corners[i - 1].At;
            var b = r.Corners[i].At;
            var n = Math.Max(1, (int)Math.Ceiling(a.FlatDistanceTo(b) / 0.25));
            for (var k = 0; k <= n; k++)
            {
                var t = (double)k / n;
                var p = new WorldPoint(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t);
                if (p.FlatDistanceTo(start) < skipEnds || p.FlatDistanceTo(goal) < skipEnds)
                    continue;
                var w = planner.ProbeWall(p, 5);
                if (w.OnMesh)
                    min = Math.Min(min, w.Distance);
            }
        }

        return min;
    }

    [Test]
    public void StraightLegGrazingTheBoxIsBentToTheClearance()
    {
        using var data = _world.Open();
        var planner = data.CreatePlanner();
        var from = P(HoleWestEdge - 0.35, 10);
        var to = P(HoleWestEdge - 0.35, 110);

        var noWall = planner.FindPath(from, to, new PathOptions { Mode = PathMode.Direct, WallClearance = 0 });
        Assert.That(noWall.Status, Is.EqualTo(PathStatus.Ok), noWall.Note);
        Assert.That(noWall.Corners.Count, Is.EqualTo(2), "without a clearance: one straight leg");
        Assert.That(LegsMin(planner, noWall), Is.LessThan(0.5), "it grazes the box");

        var r = planner.FindPath(from, to, new PathOptions { Mode = PathMode.Direct, WallClearance = 1.5 });

        Assert.That(r.Status, Is.EqualTo(PathStatus.Ok), r.Note);
        Assert.That(r.LegsBent, Is.GreaterThan(0));
        Assert.That(r.MinClearance, Is.GreaterThanOrEqualTo(1.4));
        Assert.That(LegsMin(planner, r), Is.GreaterThanOrEqualTo(1.35), "every leg checked independently");
        Assert.That(r.Corners[0].At.FlatDistanceTo(from), Is.LessThan(0.3), "the start doesn't move");
        Assert.That(r.Corners[^1].At.FlatDistanceTo(to), Is.LessThan(0.3), "the goal doesn't move");
        Assert.That(r.Corners.Skip(1).Any(c => c.LegIn == LegKind.Gap), Is.False);
        Assert.That(r.Length2D, Is.LessThan(r.StraightDistance + 5), "a bend, not a detour");
    }

    [Test]
    public void GraphModeLegsAreBentToo()
    {
        using var data = _world.Open();
        var planner = data.CreatePlanner();

        var r = planner.FindPath(P(HoleWestEdge - 0.35, 10), P(HoleWestEdge - 0.35, 110), new PathOptions { Mode = PathMode.Graph, WallClearance = 1.5 });

        Assert.That(r.Status, Is.EqualTo(PathStatus.Ok), r.Note);
        Assert.That(r.MinClearance, Is.GreaterThanOrEqualTo(1.4));
        Assert.That(LegsMin(planner, r), Is.GreaterThanOrEqualTo(1.35));
    }

    [Test]
    public void LegAlreadyClearIsUnchanged()
    {
        using var data = _world.Open();
        var planner = data.CreatePlanner();

        var r = planner.FindPath(P(40, 10), P(40, 110), new PathOptions { Mode = PathMode.Direct, WallClearance = 1.5 });

        Assert.That(r.Status, Is.EqualTo(PathStatus.Ok), r.Note);
        Assert.That(r.Corners.Count, Is.EqualTo(2));
        Assert.That(r.LegsBent, Is.EqualTo(0));
        Assert.That(r.MinClearance, Is.GreaterThanOrEqualTo(1.5));
    }

    [Test]
    public void EndsByAWallStayAndOnlyTheMiddleIsBent()
    {
        using var data = _world.Open();
        var planner = data.CreatePlanner();
        var from = P(HoleWestEdge - 0.2, 45);   // a door in the box's west wall
        var to = P(HoleWestEdge - 0.4, 110);

        var r = planner.FindPath(from, to, new PathOptions { Mode = PathMode.Direct, WallClearance = 1.5 });

        Assert.That(r.Status, Is.EqualTo(PathStatus.Ok), r.Note);
        Assert.That(r.Corners[0].At.FlatDistanceTo(from), Is.LessThan(0.3));
        Assert.That(r.Corners[^1].At.FlatDistanceTo(to), Is.LessThan(0.3));
        Assert.That(r.LegsBent, Is.GreaterThan(0), "the 15 m along the wall is bent");
        Assert.That(LegsMin(planner, r, skipEnds: 3.0), Is.GreaterThanOrEqualTo(1.35), "the stretch by the door is not judged");
    }

    [Test]
    public void WallClearanceZeroLeavesTheLegAlone()
    {
        using var data = _world.Open();
        var planner = data.CreatePlanner();

        var r = planner.FindPath(P(HoleWestEdge - 0.35, 10), P(HoleWestEdge - 0.35, 110), new PathOptions { Mode = PathMode.Direct, WallClearance = 0 });

        Assert.That(r.LegsBent, Is.EqualTo(0));
        Assert.That(r.MinClearance, Is.NaN);
    }

    private (int Exit, JsonNode? Json, string Err) Clearance(string request, params string[] extra)
    {
        var file = Path.Combine(TestContext.CurrentContext.WorkDirectory, "clearance-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(file, request);
        try
        {
            var output = new StringWriter();
            var error = new StringWriter();
            var args = new[] { "nav", "clearance", "--points", file, "--navdata", _world.Dir, "--no-learned" }.Concat(extra).ToArray();
            var exit = new Cli(output, error, _ => null).Run(args);
            return (exit, exit == Cli.ExitUsage ? null : JsonNode.Parse(output.ToString()), error.ToString());
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static string Nav(double x, double y, double? z = 0)
    {
        var n = new WorldPoint(x, y, z ?? double.NaN).ToNav();
        return z is null
            ? string.Create(CultureInfo.InvariantCulture, $"[{n.Ew:F6},{n.Ns:F6}]")
            : string.Create(CultureInfo.InvariantCulture, $"[{n.Ew:F6},{n.Ns:F6},{n.ZNav:F6}]");
    }

    [Test]
    public void ClearanceFlagsTheGrazingSegmentWithTheWallAndItsNormal()
    {
        var request = $$"""
            {"step":0.5,"max":5,"lines":[
              {"id":"graze","points":[{{Nav(HoleWestEdge - 0.35, 10)}},{{Nav(HoleWestEdge - 0.35, 110)}}]},
              {"id":"open","points":[{{Nav(40, 10, null)}},{{Nav(40, 110, null)}},{{Nav(30, 110, null)}}]}]}
            """;

        var run = Clearance(request, "--min", "1.0");

        Assert.That(run.Exit, Is.EqualTo(Cli.ExitFailed), "a segment under --min");
        var lines = run.Json!["lines"]!.AsArray();
        var graze = lines[0]!["segments"]![0]!;
        Assert.That((double)graze["minWall"]!, Is.LessThan(0.5));
        Assert.That((bool)graze["tight"]!, Is.True);
        Assert.That((double)graze["wall"]!["nx"]!, Is.EqualTo(-1).Within(0.05), "the normal points west, away from the box");
        var wallX = WorldPoint.FromNav((double)graze["wall"]!["ew"]!, (double)graze["wall"]!["ns"]!).X;
        Assert.That(wallX, Is.EqualTo(HoleWestEdge).Within(0.4));
        var push = WorldPoint.FromNav((double)graze["pushTo"]!["ew"]!, (double)graze["pushTo"]!["ns"]!);
        Assert.That(push.X, Is.EqualTo(wallX - 1.0).Within(0.05), "--min 1.0 out from the wall along its normal");
        Assert.That((int)graze["samples"]!, Is.InRange(201, 202));

        var open = lines[1]!;
        Assert.That((double)open["minWall"]!, Is.GreaterThan(5 - 0.01), "no wall within max");
        Assert.That((bool)open["segments"]![0]!["tight"]!, Is.False);
        Assert.That(open["segments"]![0]!["wall"], Is.Null);
        Assert.That((int)run.Json["samples"]!, Is.InRange(201 + 201 + 21, 202 + 202 + 22));
    }

    [Test]
    public void ClearanceCountsSamplesInsideTheBoxAsOffTheMesh()
    {
        var request = $$"""{"lines":[{"id":"through","points":[{{Nav(50, 50)}},{{Nav(90, 50)}}]}]}""";

        var run = Clearance(request, "--samples");

        Assert.That(run.Exit, Is.EqualTo(Cli.ExitOk), run.Err);
        var seg = run.Json!["lines"]![0]!["segments"]![0]!;
        var off = (int)seg["offMesh"]!["count"]!;
        Assert.That(off, Is.InRange(38, 44), "the 21 m inside the box (and its 0.5 m rims) at 0.5 m steps");
        var first = WorldPoint.FromNav((double)seg["offMesh"]!["first"]!["ew"]!, (double)seg["offMesh"]!["first"]!["ns"]!);
        Assert.That(first.X, Is.InRange(59.5, 60.5));
        Assert.That(seg["all"]!.AsArray().Count, Is.InRange(81, 82));
        Assert.That((int)run.Json["lines"]![0]!["offMesh"]!, Is.EqualTo(off));
    }

    [Test]
    public void ClearanceDepthThroughTheBoxIsHalfItsWidthPlusTheErosion()
    {
        var request = $$"""{"lines":[{"id":"through","points":[{{Nav(50, 50)}},{{Nav(90, 50)}}]}]}""";

        var run = Clearance(request, "--samples", "--depth-max", "15");

        Assert.That(run.Exit, Is.EqualTo(Cli.ExitOk), run.Err);
        var line = run.Json!["lines"]![0]!;
        var seg = line["segments"]![0]!;
        Assert.That((double)seg["maxDepth"]!, Is.EqualTo(10.5).Within(0.5), "the box is 20 m wide, the mesh eroded 0.5 m");
        Assert.That((double)line["maxDepth"]!, Is.EqualTo((double)seg["maxDepth"]!));
        var deepest = WorldPoint.FromNav((double)seg["deepest"]!["ew"]!, (double)seg["deepest"]!["ns"]!);
        Assert.That(deepest.X, Is.EqualTo(70).Within(1.0));
        var off = seg["all"]!.AsArray().Where(s => s!.AsArray()[3] == null).ToList();
        Assert.That(off.All(s => s!.AsArray().Count == 5 && (double)s.AsArray()[4]! > 0), Is.True, "off-mesh samples carry their depth");
        Assert.That(seg["all"]!.AsArray().Where(s => s!.AsArray()[3] != null).All(s => s!.AsArray().Count == 4), Is.True);

        var capped = Clearance(request);
        Assert.That((double)capped.Json!["lines"]![0]!["maxDepth"]!, Is.EqualTo(6), "capped at the default --depth-max");
    }

    [Test]
    public void ClearanceBrushingTheBoxHasNoDepth()
    {
        var request = $$"""{"lines":[{"id":"brush","points":[{{Nav(HoleWestEdge - 0.35, 10)}},{{Nav(HoleWestEdge - 0.35, 110)}}]}]}""";

        var run = Clearance(request);

        Assert.That((double)run.Json!["lines"]![0]!["maxDepth"]!, Is.EqualTo(0));
        Assert.That(run.Json["lines"]![0]!["segments"]![0]!["offMesh"], Is.Null);
    }

    [Test]
    public void ClearanceTakesTheGroundForAZOffTheTerrain()
    {
        // A trace's straight-line z 5 m above the ground (a long leg over a hill).
        var request = $$"""{"lines":[{"id":"high","points":[{{Nav(40, 10, 5)}},{{Nav(40, 30, 5)}}]}]}""";

        var loose = Clearance(request);
        var seg = loose.Json!["lines"]![0]!["segments"]![0]!;
        Assert.That(seg["offMesh"], Is.Null, "on the ground under it");
        Assert.That((int)seg["zFixed"]!, Is.InRange(41, 42));
        Assert.That((double)seg["at"]!["z"]!, Is.EqualTo(0).Within(0.5));

        var strict = Clearance(request, "--strict-z");
        Assert.That((int)strict.Json!["lines"]![0]!["offMesh"]!, Is.InRange(41, 42), "--strict-z: no floor at that z");
    }

    [Test]
    public void ClearanceRejectsInputWithoutLines()
    {
        var run = Clearance("""{"step":0.5}""");

        Assert.That(run.Exit, Is.EqualTo(Cli.ExitUsage));
        Assert.That(run.Err, Does.Contain("lines"));
    }
}
