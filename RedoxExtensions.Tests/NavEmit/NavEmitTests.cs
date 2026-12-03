using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;

using NUnit.Framework;

using RedoxExtensions.AgentCli;
using RedoxExtensions.AgentCli.NavEmit;
using RedoxExtensions.Nav;
using RedoxExtensions.Tests.Nav;

using static RedoxExtensions.Tests.NavEmit.FakeMeshProbe;

namespace RedoxExtensions.Tests.NavEmit;

[TestFixture]
[Category("Nav")]
public class PointSpecTests
{
    [Test]
    public void NavFormTakesEwThenNsAndMatchesTheViewerConstants()
    {
        var p = PointSpec.Parse("nav:-96.659458,-101.628246,0.000875").At;
        Assert.That(p.X, Is.EqualTo(-96.659458 * 240 + 24468).Within(1e-6));
        Assert.That(p.Y, Is.EqualTo(-101.628246 * 240 + 24468).Within(1e-6));
        Assert.That(p.Z, Is.EqualTo(0.21).Within(1e-6));
        Assert.That(PointSpec.Parse("nav:1,2").At.HasZ, Is.False);
    }

    [Test]
    public void CellFormRoundTripsAgainstNavCoordValues()
    {
        var parsed = PointSpec.Parse("cell:C6A9001B,77.22,69.73,42.0");
        Assert.That(parsed.Cell!.Value.Landcell, Is.EqualTo(0xC6A9001Bu));
        var nav = parsed.At.ToNav();
        Assert.That(nav.Ew, Is.EqualTo(((0xC6 - 127) * 192.0 + 77.22 - 84.0) / 240.0).Within(1e-9));
        Assert.That(nav.Ns, Is.EqualTo(((0xA9 - 127) * 192.0 + 69.73 - 84.0) / 240.0).Within(1e-9));
        Assert.That(parsed.At.ToOutdoorCell().Landcell, Is.EqualTo(0xC6A9001Bu - 0x1Bu + (uint)((int)(77.22 / 24) * 8 + (int)(69.73 / 24) + 1)));
    }

    [Test]
    public void MapFormAndBadInputGiveErrors()
    {
        Assert.That(PointSpec.Parse("map:42.1N,33.6E").At.ToNav().Ns, Is.EqualTo(42.1).Within(1e-9));
        Assert.That(PointSpec.Parse("map:33.6E,42.1N").At.ToNav().Ew, Is.EqualTo(33.6).Within(1e-9));
        foreach (var bad in new[] { "", "1,2", "nav:1", "nav:a,b", "cell:xyz,1,2,3", "cell:C6A9001B,1,2", "bogus:1,2", "place:Nowhere", "navfile:x.nav#0" })
            Assert.Throws<PointSpecException>(() => PointSpec.Parse(bad), bad);
    }
}

[TestFixture]
[Category("Nav")]
public class VtNavShaperTests
{
    private static ShaperOptions Options => new();

    private static double MaxGap(System.Collections.Generic.IReadOnlyList<ShapedPoint> pts) =>
        Enumerable.Range(1, pts.Count - 1).Max(i => pts[i - 1].At.FlatDistanceTo(pts[i].At));

    [Test]
    public void OpenFieldKeepsPointsAtMostThirtyMetresApart()
    {
        var shaped = new VtNavShaper(new FakeMeshProbe(), Options).Shape(new[] { P(0, 0), P(200, 0) }, false);

        Assert.That(MaxGap(shaped), Is.LessThanOrEqualTo(30.0));
        Assert.That(shaped.Count, Is.GreaterThanOrEqualTo(7));
    }

    [Test]
    public void NarrowCorridorUsesTightSpacing()
    {
        var probe = new FakeMeshProbe { Walkable = (Base - 5, Base - 1, Base + 100, Base + 1) };

        var shaped = new VtNavShaper(probe, Options).Shape(new[] { P(0, 0), P(60, 0) }, false);

        Assert.That(MaxGap(shaped), Is.LessThanOrEqualTo(1.5 + 1e-6));
    }

    [Test]
    public void SimplifyNeverDropsACornerWhoseChordCrossesAnObstacle()
    {
        var probe = new FakeMeshProbe();
        probe.Boxes.Add((Base + 2, Base + 2, Base + 8, Base + 8));

        var shaped = new VtNavShaper(probe, Options).Shape(new[] { P(0, 0), P(10, 0), P(10, 10) }, false);

        Assert.That(shaped.Any(p => p.At.FlatDistanceTo(P(10, 0)) < 1.0), Is.True, "corner kept");
    }

    [Test]
    public void ArrivalModelMovesACornerOutwardWhenTheChordHitsAnObstacle()
    {
        var probe = new FakeMeshProbe();
        probe.Boxes.Add((Base + 8.0, Base + 1.0, Base + 8.6, Base + 3.0));
        var shaper = new VtNavShaper(probe, Options);
        var nodes = new[] { P(0, 0), P(10, 0), P(10, 10) }.Select(p => new VtNavShaper.Working(p)).ToList();

        new ArrivalModel(shaper, probe, Options).Fix(nodes);

        Assert.That(nodes[1].Flags, Does.Contain("corner_moved"));
        Assert.That(nodes[1].Flags, Does.Not.Contain("corner_risk"));
        Assert.That(nodes[1].At.X - Base, Is.GreaterThan(10.0));
        Assert.That(new ArrivalModel(shaper, probe, Options).ChordOk(nodes[0].At, nodes[1].At, nodes[2].At), Is.True);
    }

    [Test]
    public void CornerRiskWhenThereIsNoRoomToMoveOrInsert()
    {
        var probe = new FakeMeshProbe { Walkable = (Base - 50, Base - 0.5, Base + 50, Base + 50) };
        probe.Boxes.Add((Base + 0.7, Base + 0.8, Base + 1.2, Base + 3.0));
        var nodes = new[] { P(0, 0), P(2.5, 0), P(2.5, 10) }.Select(p => new VtNavShaper.Working(p)).ToList();

        new ArrivalModel(new VtNavShaper(probe, Options), probe, Options).Fix(nodes);

        Assert.That(nodes.Any(n => n.Flags.Contains("corner_risk")), Is.True);
    }

    [Test]
    public void ACornerTheArrivalModelCanFixHasNoRisk()
    {
        var probe = new FakeMeshProbe { Walkable = (Base - 50, Base - 0.8, Base + 50, Base + 50) };
        probe.Boxes.Add((Base + 8.0, Base + 1.0, Base + 8.6, Base + 3.0));
        var nodes = new[] { P(0, 0), P(10, 0), P(10, 10) }.Select(p => new VtNavShaper.Working(p)).ToList();

        new ArrivalModel(new VtNavShaper(probe, Options), probe, Options).Fix(nodes);

        Assert.That(nodes.Any(n => n.Flags.Contains("corner_risk")), Is.False);
    }

    [Test]
    public void StairsGetClimbSpacing()
    {
        var probe = new FakeMeshProbe { Floors = p => new[] { Math.Floor((p.X - Base) / 0.5) * 0.3 } };

        var shaped = new VtNavShaper(probe, Options).Shape(new[] { P(0, 0, 0), P(20, 0, 3.6) }, false);

        Assert.That(MaxGap(shaped), Is.LessThanOrEqualTo(1.5 + 1e-6));
    }

    [Test]
    public void HeightFollowsTheWalkedLayerOnABridge()
    {
        var probe = new FakeMeshProbe { Floors = p => p.X - Base is > 40 and < 80 ? new[] { 0.0, 8.0 } : new[] { 0.0 } };
        var onBridge = new[] { P(0, 0, 0), P(30, 0, 8), P(100, 0, 8) };
        probe.Floors = p => new[] { 0.0, 8.0 };

        var shaped = new VtNavShaper(probe, Options).Shape(onBridge.Select(p => p with { Z = 8 }).ToArray(), false);

        Assert.That(shaped.All(p => Math.Abs(p.At.Z - 8) < 1e-6), Is.True);
    }

    [Test]
    public void CircularRouteDropsTheClosingPoint()
    {
        var path = new[] { P(0, 0), P(40, 0), P(40, 40), P(0, 40), P(0, 0.5) };

        var shaped = new VtNavShaper(new FakeMeshProbe(), Options).Shape(path, true);

        Assert.That(shaped[^1].At.FlatDistanceTo(P(0, 0)), Is.GreaterThan(2.0));
        Assert.That(shaped.Count(p => p.At.FlatDistanceTo(P(0, 0)) < 2.0), Is.EqualTo(1));
    }

    [Test]
    public void KeepOutCirclesBlockAChordThroughAPortal()
    {
        var probe = new FakeMeshProbe();
        var circle = new AvoidCircle(Base + 20, Base + 1.0, 4, AvoidKind.Portal, "p", true);

        var shaped = new VtNavShaper(probe, Options, new[] { circle }).Shape(new[] { P(0, 0), P(15, 8), P(30, 0) }, false);

        Assert.That(shaped.Any(p => Math.Abs(p.At.X - (Base + 15)) < 1 && Math.Abs(p.At.Y - (Base + 8)) < 1), Is.True);
    }
}

[TestFixture]
[Category("Nav")]
public class PortalDetourTests
{
    private static PathOptions Make(PortalPolicy policy, double radius) => new() { Portals = policy, PortalRadius = radius };

    [Test]
    public void ABigDetourAtFiveMetresFallsBackToAFinerRadius()
    {
        var probe = new FakeMeshProbe
        {
            Planner = (a, b, o) =>
            {
                var detour = o.Portals == PortalPolicy.Off ? 0 : o.PortalRadius >= 4 ? 200 : o.PortalRadius >= 2.5 ? 12 : 4;
                var result = Straight(a, b, detour == 0 ? Array.Empty<WorldPoint>() : new[] { P(50, detour) });
                return new PathResult
                {
                    Status = PathStatus.Ok, Corners = result.Corners, Length2D = result.Length2D, StraightDistance = result.StraightDistance,
                    PortalsAvoided = o.Portals == PortalPolicy.Off ? 0 : 1, Mode = "direct",
                };
            },
        };

        var plan = PortalDetour.Plan(probe, P(0, 0), P(100, 0), Make, new[] { 5.0, 3.5, 2.5 }, 1.3, true);

        Assert.That(plan.RadiusM, Is.EqualTo(3.5));
        Assert.That(plan.DetourWarning, Is.False);
        Assert.That(probe.Requests.Select(r => r.PortalRadius), Is.EqualTo(new[] { 0.0, 4.0, 2.5 }));
    }

    [Test]
    public void NoRadiusQualifyingTakesTheSmallestAndWarns()
    {
        var probe = new FakeMeshProbe
        {
            Planner = (a, b, o) =>
            {
                var result = Straight(a, b, o.Portals == PortalPolicy.Off ? Array.Empty<WorldPoint>() : new[] { P(50, 300) });
                return new PathResult
                {
                    Status = PathStatus.Ok, Corners = result.Corners, Length2D = result.Length2D, StraightDistance = result.StraightDistance,
                    PortalsAvoided = o.Portals == PortalPolicy.Off ? 0 : 1, Mode = "direct",
                };
            },
        };

        var plan = PortalDetour.Plan(probe, P(0, 0), P(100, 0), Make, new[] { 5.0, 3.5, 2.5 }, 1.3, true);

        Assert.That(plan.RadiusM, Is.EqualTo(2.5));
        Assert.That(plan.DetourWarning, Is.True);
    }

    [Test]
    public void WithoutPortalsOnTheWayTheFirstRadiusIsUsed()
    {
        var plan = PortalDetour.Plan(new FakeMeshProbe(), P(0, 0), P(100, 0), Make, new[] { 5.0, 3.5, 2.5 }, 1.3, true);

        Assert.That(plan.RadiusM, Is.EqualTo(5.0));
        Assert.That(plan.DetourWarning, Is.False);
    }

    [Test]
    public void AvoidOffReturnsThePlainPath()
    {
        var probe = new FakeMeshProbe();

        var plan = PortalDetour.Plan(probe, P(0, 0), P(100, 0), Make, new[] { 5.0 }, 1.3, false);

        Assert.That(plan.RadiusM, Is.Null);
        Assert.That(probe.Requests.Single().Portals, Is.EqualTo(PortalPolicy.Off));
    }
}

[TestFixture]
[Category("Nav")]
public class NavValidatorTests
{
    private static EmitNode Pt(double x, double y, string src = "mesh") => new() { T = "point", At = P(x, y), Src = src };

    private static string[] Codes(FakeMeshProbe probe, EmitNode[] nodes, ValidatorOptions? options = null) =>
        new NavValidator(probe, options ?? new ValidatorOptions()).Validate(nodes).Select(f => f.Code).ToArray();

    private static string Severity(FakeMeshProbe probe, EmitNode[] nodes, string code, ValidatorOptions? options = null) =>
        new NavValidator(probe, options ?? new ValidatorOptions()).Validate(nodes).First(f => f.Code == code).Sev;

    [Test]
    public void CleanRouteHasNoFindings()
    {
        Assert.That(Codes(new FakeMeshProbe(), new[] { Pt(0, 0), Pt(20, 0), Pt(40, 0) }), Is.Empty);
    }

    [Test]
    public void OffMeshPointIsAnError()
    {
        var probe = new FakeMeshProbe { Walkable = (Base - 10, Base - 10, Base + 10, Base + 10) };

        var nodes = new[] { Pt(0, 0), Pt(30, 0, "proven") };

        Assert.That(Codes(probe, nodes), Does.Contain("off_mesh_point"));
        Assert.That(Severity(probe, nodes, "off_mesh_point"), Is.EqualTo("error"));
    }

    [Test]
    public void BlockedSegmentIsAnErrorUnlessAWalkableRouteIsShort()
    {
        var probe = new FakeMeshProbe();
        probe.Boxes.Add((Base + 8, Base - 3, Base + 12, Base + 3));
        probe.Planner = (a, b, o) => new PathResult { Status = PathStatus.NoPath };

        Assert.That(Codes(probe, new[] { Pt(0, 0), Pt(20, 0) }), Does.Contain("seg_blocked"));

        probe.Planner = (a, b, o) => Straight(a, b, P(10, 5));
        Assert.That(Codes(probe, new[] { Pt(0, 0), Pt(20, 0) }), Does.Not.Contain("seg_blocked"));
    }

    [Test]
    public void SegmentsShorterThanTheArrivalRadiusAreNotChecked()
    {
        var probe = new FakeMeshProbe();
        probe.Boxes.Add((Base + 0.5, Base - 3, Base + 1.0, Base + 3));
        probe.Planner = (a, b, o) => new PathResult { Status = PathStatus.NoPath };

        Assert.That(Codes(probe, new[] { Pt(0, 0), Pt(1.5, 0) }), Does.Not.Contain("seg_blocked"));
    }

    [Test]
    public void TightSegmentWarns()
    {
        var probe = new FakeMeshProbe { Walkable = (Base - 5, Base - 0.5, Base + 100, Base + 0.5) };

        var codes = Codes(probe, new[] { Pt(0, 0), Pt(3, 0), Pt(6, 0) });

        Assert.That(codes, Does.Contain("seg_tight"));
    }

    [Test]
    public void PortalNearIsAnErrorUnder2p5AndAWarningUnder4()
    {
        var probe = new FakeMeshProbe();
        probe.Portals.Add(Portal(10, 2.0));
        Assert.That(Severity(probe, new[] { Pt(0, 0), Pt(20, 0), Pt(40, 0) }, "portal_near"), Is.EqualTo("error"));

        probe.Portals.Clear();
        probe.Portals.Add(Portal(10, 3.5));
        Assert.That(Severity(probe, new[] { Pt(0, 0), Pt(20, 0), Pt(40, 0) }, "portal_near"), Is.EqualTo("warn"));
    }

    [Test]
    public void ThePortalANavGoesIntoIsNotNear()
    {
        var probe = new FakeMeshProbe();
        probe.Portals.Add(Portal(40, 0));
        var nodes = new[]
        {
            Pt(0, 0), Pt(20, 0), Pt(37, 0),
            new EmitNode { T = "portal", Name = "Portal to Arwic", Class = 14, Obj = P(40, 0) },
            new EmitNode { T = "pause", Ms = 5000 },
        };

        Assert.That(Codes(probe, nodes), Does.Not.Contain("portal_near"));
    }

    [Test]
    public void StubAndMissingTilesAreErrorsExceptForProvenNodes()
    {
        var probe = new FakeMeshProbe { Tiles = p => p.X - Base > 25 ? TileKind.Stub : TileKind.Walkable };
        var codes = Codes(probe, new[] { Pt(0, 0), Pt(20, 0), Pt(40, 0) });
        Assert.That(codes, Does.Contain("stub_tile"));
        Assert.That(Severity(probe, new[] { Pt(0, 0), Pt(20, 0), Pt(40, 0) }, "stub_tile"), Is.EqualTo("error"));
        Assert.That(Severity(probe, new[] { Pt(0, 0), Pt(20, 0), Pt(40, 0, "proven") }, "stub_tile"), Is.EqualTo("warn"));

        probe.Tiles = _ => TileKind.Missing;
        Assert.That(Codes(probe, new[] { Pt(0, 0) }), Does.Contain("no_mesh"));
    }

    [Test]
    public void ReCommandIsAnErrorInFarmBuildersAndAWarningElsewhere()
    {
        var nodes = new[] { new EmitNode { T = "chat", Text = "/re go" } };
        Assert.That(Severity(new FakeMeshProbe(), nodes, "re_command", new ValidatorOptions { Builder = "aFJamBridge" }), Is.EqualTo("error"));
        Assert.That(Severity(new FakeMeshProbe(), nodes, "re_command", new ValidatorOptions { Builder = "aKTHoshino" }), Is.EqualTo("warn"));
        Assert.That(Codes(new FakeMeshProbe(), new[] { new EmitNode { T = "chat", Text = "/rest" } }), Does.Not.Contain("re_command"));
    }

    [Test]
    public void DoorUseNodeIsAnError()
    {
        var nodes = new[] { new EmitNode { T = "talk", Name = "Door", Class = 37, Obj = P(5, 5) } };

        Assert.That(Severity(new FakeMeshProbe(), nodes, "door_use_node"), Is.EqualTo("error"));
    }

    [Test]
    public void TeleportsNeedAFiveSecondPause()
    {
        var probe = new FakeMeshProbe();
        Assert.That(Codes(probe, new[] { new EmitNode { T = "recall", Spell = 1636 } }), Does.Contain("teleport_no_pause"));
        Assert.That(Codes(probe, new[] { new EmitNode { T = "recall", Spell = 1636 }, new EmitNode { T = "pause", Ms = 3000 } }), Does.Contain("teleport_no_pause"));
        Assert.That(Codes(probe, new[] { new EmitNode { T = "chat", Text = "/ub usei Town Network Sending Gem" }, new EmitNode { T = "pause", Ms = 5000 } }), Is.Empty);
    }

    [Test]
    public void LongGapsAndWideGapsInTightPlacesWarnAboutSpacing()
    {
        var probe = new FakeMeshProbe();
        Assert.That(Codes(probe, new[] { Pt(0, 0), Pt(70, 0) }), Does.Contain("spacing"));

        probe.Walkable = (Base - 5, Base - 0.8, Base + 100, Base + 0.8);
        Assert.That(Codes(probe, new[] { Pt(0, 0), Pt(5, 0) }), Does.Contain("spacing"));
    }

    [Test]
    public void SelfApproachWarnsOnAnOutAndBackRouteButNotOnACircularOne()
    {
        var probe = new FakeMeshProbe();
        var nodes = new[] { Pt(0, 0), Pt(20, 0), Pt(40, 0), Pt(40, 20), Pt(20, 20), Pt(2, 3) };

        Assert.That(Codes(probe, nodes), Does.Contain("self_approach"));
        Assert.That(Codes(probe, nodes, new ValidatorOptions { RouteType = "circular" }), Does.Not.Contain("self_approach"));
    }

    [Test]
    public void BlockedArrivalChordWarns()
    {
        var probe = new FakeMeshProbe();
        probe.Boxes.Add((Base + 8.5, Base + 1.0, Base + 9.5, Base + 3.0));

        Assert.That(Codes(probe, new[] { Pt(0, 0), Pt(10, 0), Pt(10, 10) }), Does.Contain("chord_blocked"));
    }
}

[TestFixture]
[Category("Nav")]
public class TripEmitterTests
{
    private static NavEmitRequest Request(string json) => NavEmitRequest.Parse(JsonNode.Parse(json)!);

    private static string Nav(double x, double y) => string.Create(CultureInfo.InvariantCulture, $"nav:{(Base + x - 24468) / 240},{(Base + y - 24468) / 240}");

    [Test]
    public void ASingleWalkLegBecomesPointNodes()
    {
        var result = new TripEmitter(new FakeMeshProbe()).Emit(Request($$"""{"start":"{{Nav(0, 0)}}","legs":[{"kind":"walk","to":"{{Nav(100, 0)}}"}]}"""));

        Assert.That(result.Status, Is.EqualTo("ok"));
        var nodes = result.Navs.Single().Nodes;
        Assert.That(nodes.All(n => n.IsPoint), Is.True);
        Assert.That(nodes.Count, Is.GreaterThanOrEqualTo(4));
        Assert.That(nodes[0].At.FlatDistanceTo(P(0, 0)), Is.LessThan(0.01));
        Assert.That(nodes[^1].At.FlatDistanceTo(P(100, 0)), Is.LessThan(0.01));
    }

    [Test]
    public void ViaPointsAreVisitedInOrderAndAvoidCirclesReachThePlanner()
    {
        var probe = new FakeMeshProbe();
        var json = $$"""{"start":"{{Nav(0, 0)}}","legs":[{"kind":"walk","via":["{{Nav(50, 30)}}"],"to":"{{Nav(100, 0)}}"}],"avoid":[{"at":"{{Nav(40, 5)}}","r_m":1.2}]}""";

        var result = new TripEmitter(probe).Emit(Request(json));

        var nodes = result.Navs.Single().Nodes;
        Assert.That(nodes.Any(n => n.At.FlatDistanceTo(P(50, 30)) < 0.01), Is.True);
        Assert.That(probe.Requests.All(r => r.Avoid.Count == 1 && r.Avoid[0].Radius == 1.2), Is.True);
    }

    [Test]
    public void UnknownAndUnsupportedLegKindsNameTheLeg()
    {
        var start = Nav(0, 0);
        var unknown = Assert.Throws<RequestException>(() => Request($$"""{"start":"{{start}}","legs":[{"kind":"walk","to":"{{start}}"},{"kind":"swim"}]}"""))!;
        Assert.That(unknown.Message, Does.Contain("leg 1").And.Contain("swim"));
        var plan = Assert.Throws<RequestException>(() => Request($$"""{"start":"{{start}}","legs":[{"kind":"plan","to":"place:Arwic"}]}"""))!;
        Assert.That(plan.Message, Does.Contain("leg 0").And.Contain("not supported").And.Contain("trip planner"));
        var indoor = Assert.Throws<RequestException>(() => Request($$"""{"start":"{{start}}","legs":[{"kind":"indoor","to":"{{start}}"}]}"""))!;
        Assert.That(indoor.Message, Does.Contain("not supported").And.Contain("proven or manual"));
        var incomplete = Assert.Throws<RequestException>(() => Request($$"""{"start":"{{start}}","legs":[{"kind":"portal"}]}"""))!;
        Assert.That(incomplete.Message, Does.Contain("leg 0").And.Contain("name"));
    }

    [Test]
    public void AMeshGapBecomesAGapStraightError()
    {
        var probe = new FakeMeshProbe
        {
            Planner = (a, b, o) =>
            {
                var mid = P(50, 0);
                return new PathResult
                {
                    Status = PathStatus.Ok, Mode = "direct", Length2D = 100, StraightDistance = 100,
                    Corners = new[]
                    {
                        new PathCorner(a, LegKind.Start, CornerKind.Start),
                        new PathCorner(mid, LegKind.Mesh, CornerKind.Turn),
                        new PathCorner(P(80, 0), LegKind.Gap, CornerKind.Turn),
                        new PathCorner(b, LegKind.Mesh, CornerKind.Goal),
                    },
                };
            },
        };
        probe.Boxes.Add((Base + 55, Base - 5, Base + 75, Base + 5));

        var result = new TripEmitter(probe).Emit(Request($$"""{"start":"{{Nav(0, 0)}}","legs":[{"kind":"walk","to":"{{Nav(100, 0)}}"}]}"""));

        Assert.That(result.Findings.Select(f => f.Code), Does.Contain("gap_straight"));
        Assert.That(result.Status, Is.EqualTo("errors"));
    }

    [Test]
    public void AStubTileEndsInAStubTileFindingWithAHint()
    {
        var probe = new FakeMeshProbe { Planner = (a, b, o) => new PathResult { Status = PathStatus.Indoor, Note = "dungeon" } };

        var result = new TripEmitter(probe).Emit(Request($$"""{"start":"{{Nav(0, 0)}}","legs":[{"kind":"walk","to":"{{Nav(100, 0)}}"}]}"""));

        var finding = result.Findings.Single(f => f.Code == "stub_tile");
        Assert.That(finding.Detail, Does.Contain("proven or manual"));
    }
}

[TestFixture]
[Category("Nav")]
public class EmitJsonTests
{
    private static EmitResult Result()
    {
        var emitter = new TripEmitter(new FakeMeshProbe());
        var start = string.Create(CultureInfo.InvariantCulture, $"nav:{(Base - 24468) / 240},{(Base - 24468) / 240}");
        var to = string.Create(CultureInfo.InvariantCulture, $"nav:{(Base + 123.456 - 24468) / 240},{(Base + 50.5 - 24468) / 240}");
        var result = emitter.Emit(NavEmitRequest.Parse(JsonNode.Parse($$"""{"start":"{{start}}","legs":[{"kind":"walk","to":"{{to}}"}]}""")!));
        result.Provenance["navdata"] = "id";
        return result;
    }

    [Test]
    public void SameInputTwiceIsByteIdenticalEvenUnderGermanCulture()
    {
        var saved = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            var a = EmitJson.Write(Result()).ToJsonString();
            var b = EmitJson.Write(Result()).ToJsonString();
            Assert.That(a, Is.EqualTo(b));
            Assert.That(a, Does.Not.Contain("123,"));
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = saved;
        }
    }

    [Test]
    public void NodesCarryNavUnitsCellsAndRoundedValues()
    {
        var json = EmitJson.Write(Result());

        var node = json["navs"]![0]!["nodes"]![0]!.AsObject();
        Assert.That(node["t"]!.GetValue<string>(), Is.EqualTo("point"));
        Assert.That(node["cell"]!.GetValue<string>(), Has.Length.EqualTo(8));
        Assert.That(node["ew"]!.GetValue<double>(), Is.EqualTo(Math.Round(node["ew"]!.GetValue<double>(), 6)));
        Assert.That(node["x"]!.GetValue<double>(), Is.EqualTo(Math.Round(node["x"]!.GetValue<double>(), 2)));
        Assert.That(json["status"]!.GetValue<string>(), Is.EqualTo("ok"));
    }

    [Test]
    public void ReadNodesParsesTheValidateInput()
    {
        var nodes = EmitJson.ReadNodes(JsonNode.Parse("""[{"t":"point","ew":1.5,"ns":2.5,"z":0.1,"cell":"C6A9001B"},{"t":"pause","ms":5000},{"t":"chat","text":"/ub usel Door"},{"t":"recall","spell":1636},{"t":"portal","name":"P","class":14,"obj":[1,2,0.1]}]""")!.AsArray());

        Assert.That(nodes.Select(n => n.T), Is.EqualTo(new[] { "point", "pause", "chat", "recall", "portal" }));
        Assert.That(nodes[0].Src, Is.EqualTo("existing"));
        Assert.That(nodes[4].Obj!.Value.ToNav().Ew, Is.EqualTo(1).Within(1e-9));
    }
}

[TestFixture]
[Category("Nav")]
public class NavEmitCliTests
{
    private string _dir = "";

    [SetUp]
    public void SetUp() => _dir = Path.Combine(Path.GetTempPath(), "navemit-" + Guid.NewGuid().ToString("N"));

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, true);
    }

    private static (int Exit, string Out, string Err) Run(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = new Cli(output, error, _ => null).Run(args);
        return (exit, output.ToString(), error.ToString());
    }

    [Test]
    public void BadRequestsAndUsageExitTwoWithoutTouchingInstances()
    {
        Assert.That(Run("nav", "emit").Exit, Is.EqualTo(Cli.ExitUsage));
        Assert.That(Run("nav", "emit", "nav:1,2").Exit, Is.EqualTo(Cli.ExitUsage));
        Assert.That(Run("nav", "validate").Exit, Is.EqualTo(Cli.ExitUsage));

        Directory.CreateDirectory(_dir);
        var file = Path.Combine(_dir, "r.json");
        File.WriteAllText(file, """{"start":"nav:1,2","legs":[{"kind":"swim"}]}""");
        var run = Run("nav", "emit", "--request", file);
        Assert.That(run.Exit, Is.EqualTo(Cli.ExitUsage));
        Assert.That(run.Err, Does.Contain("leg 0"));
    }

    [Test]
    public void MissingNavDataExitsThree()
    {
        var run = Run("nav", "emit", "nav:1,2", "nav:3,4", "--navdata", Path.Combine(_dir, "nothing-here"));

        Assert.That(run.Exit, Is.EqualTo(Cli.ExitNoData), run.Err);
    }

    [Test]
    public void EmitAndValidateRunOnASyntheticWorldWithoutAnInstance()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 190, 190));
        File.WriteAllText(Path.Combine(world.Dir, "navdata.id"), "synthetic");

        var run = Run("nav", "emit", "cell:00000001,10,10,0", "cell:00000001,150,120,0", "--navdata", world.Dir, "--no-avoid-portals");

        Assert.That(run.Exit, Is.EqualTo(Cli.ExitOk), run.Err + run.Out);
        var json = JsonNode.Parse(run.Out)!;
        Assert.That(json["status"]!.GetValue<string>(), Is.AnyOf("ok", "warnings"));
        var nodes = json["navs"]![0]!["nodes"]!.AsArray();
        Assert.That(nodes.Count, Is.GreaterThanOrEqualTo(3));

        var input = new JsonObject { ["type"] = "once", ["nodes"] = nodes.DeepClone() };
        var file = Path.Combine(Path.GetDirectoryName(world.Dir)!, "validate-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(file, input.ToJsonString());
        try
        {
            var check = Run("nav", "validate", "--points", file, "--navdata", world.Dir);
            Assert.That(check.Exit, Is.EqualTo(Cli.ExitOk), check.Out + check.Err);
            Assert.That(JsonNode.Parse(check.Out)!["status"]!.GetValue<string>(), Is.AnyOf("ok", "warnings"));
        }
        finally
        {
            File.Delete(file);
        }
    }
}
