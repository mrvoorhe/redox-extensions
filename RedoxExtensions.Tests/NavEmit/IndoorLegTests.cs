using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

using NUnit.Framework;

using RedoxExtensions.AgentCli.NavEmit;
using RedoxExtensions.Nav;

namespace RedoxExtensions.Tests.NavEmit;

[TestFixture]
[Category("Nav")]
public class IndoorLegTests
{
    private const uint A = 0x01F80101, B = 0x01F80102;

    private static PathCorner Corner(uint cell, double x, double y, CornerKind kind = CornerKind.Turn) =>
        new(WorldPoint.FromCell(cell, x, y, 6), LegKind.Mesh, kind, cell);

    private static readonly List<(CellPos From, CellPos To, IndoorOptions Options)> Asked = new();

    private static EmitResult Emit(string legs, PathStatus status = PathStatus.Ok, params PathCorner[] corners)
    {
        Asked.Clear();
        var emitter = new TripEmitter(new FakeMeshProbe(), indoor: (from, to, _, indoor) =>
        {
            Asked.Add((from, to, indoor));
            return new PathResult { Status = status, Note = "no cell route", Corners = corners };
        });
        var request = $$"""{"start":"cell:01F80101,10,-10,6","legs":[{{legs}}]}""";
        return emitter.Emit(NavEmitRequest.Parse(JsonNode.Parse(request)!));
    }

    private static PathCorner[] Straight() => new[] { Corner(A, 10, -10), Corner(A, 15, -10), Corner(B, 20, -10) };

    [Test]
    public void ThePlannersPointsKeepTheirCellsAndArePlannedForVt()
    {
        var result = Emit("""{"kind":"indoor","to":"cell:01F80102,20,-10,6"}""", PathStatus.Ok, Straight());

        Assert.That(Asked.Single().From.Landcell, Is.EqualTo(A));
        Assert.That(Asked.Single().To.Landcell, Is.EqualTo(B));
        Assert.That(Asked.Single().Options.DensifyForVt, Is.True);
        var nodes = result.Navs.Single().Nodes;
        Assert.That(nodes.Select(n => n.Cell), Is.EqualTo(new[] { A, A, B }));
        Assert.That(nodes.All(n => n.Src == "indoor"), Is.True);
        Assert.That(nodes[2].LocalX, Is.EqualTo(20).Within(1e-6));
        Assert.That(nodes[2].LocalY, Is.EqualTo(-10).Within(1e-6));
        Assert.That(result.Findings.Where(f => f.Sev == "error"), Is.Empty);
    }

    [Test]
    public void ADoorCornerIsADoorStepAndTheRememberedDoorsArePassedOn()
    {
        var result = Emit("""{"kind":"indoor","to":"cell:01F80102,20,-10,6","doors":[{"doorway":["01F80102","01F80101"],"name":"Door"}]}""",
            PathStatus.Ok, Corner(A, 10, -10), Corner(A, 14, -10, CornerKind.Door), Corner(B, 20, -10));

        Assert.That(Asked.Single().Options.RememberedDoors.Keys.Single(), Is.EqualTo(DoorwayRef.KeyOf(A, B)));
        var nodes = result.Navs.Single().Nodes;
        Assert.That(nodes.Select(n => n.T), Is.EqualTo(new[] { "point", "point", "chat", "pause", "point" }));
        Assert.That(nodes[2].Text, Is.EqualTo("/ub usel Door"));
    }

    [Test]
    public void AStandoffStopsShortOfTheEndForTheFollowingPortal()
    {
        var result = Emit("""
            {"kind":"indoor","to":"cell:01F80102,20,-10,6","standoff_m":3},
            {"kind":"portal","name":"Surface","object":"cell:01F80102,20,-10,6","walk":false,"land":"landblock:C6A9"}
            """, PathStatus.Ok, Straight());

        var nodes = result.Navs[0].Nodes;
        var last = nodes.Last(n => n.IsPoint);
        Assert.That(last.LocalX, Is.EqualTo(17).Within(1e-6));
        Assert.That(nodes.Select(n => n.T).Skip(nodes.Count - 2), Is.EqualTo(new[] { "portal", "pause" }));
    }

    [Test]
    public void AFailedPlanNamesTheLegAndWritesNoStraightLine()
    {
        var e = Assert.Throws<RequestException>(() => Emit("""{"kind":"indoor","to":"cell:01F80102,20,-10,6"}""", PathStatus.Partial, Straight()));

        Assert.That(e!.Message, Does.Contain("leg 0").And.Contain("01F80101").And.Contain("Partial"));
    }

    [Test]
    public void TheOutdoorStretchOfABuildingWalkIsAMeshWalk()
    {
        var outside = FakeMeshProbe.P(0, 0);
        var result = Emit("""{"kind":"indoor","to":"cell:01F80102,20,-10,6"}""", PathStatus.Ok,
            Corner(A, 10, -10), new PathCorner(outside, LegKind.Mesh, CornerKind.ExitOutdoors), new PathCorner(FakeMeshProbe.P(40, 0), LegKind.Mesh, CornerKind.Goal));

        var nodes = result.Navs.Single().Nodes;
        Assert.That(nodes[0].Src, Is.EqualTo("indoor"));
        Assert.That(nodes.Skip(1).All(n => n.Src == "mesh"), Is.True);
        Assert.That(nodes.Count, Is.GreaterThan(3), "shaped: spaced for VT");
    }

    [Test]
    public void ADoorWithoutADoorwayAndAPlanLegAreRefused()
    {
        Assert.That(() => Emit("""{"kind":"indoor","to":"cell:01F80102,20,-10,6","doors":[{"name":"Door"}]}"""),
            Throws.TypeOf<RequestException>().With.Message.Contains("doorway"));
        Assert.That(() => Emit("""{"kind":"plan","to":"place:Arwic"}"""),
            Throws.TypeOf<RequestException>().With.Message.Contains("plan --expand"));
    }
}
