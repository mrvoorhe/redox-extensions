using System;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;

using NUnit.Framework;

using RedoxExtensions.AgentCli.NavEmit;
using RedoxExtensions.Nav;

using static RedoxExtensions.Tests.NavEmit.FakeMeshProbe;

namespace RedoxExtensions.Tests.NavEmit;

[TestFixture]
[Category("Nav")]
public class TripLegsTests
{
    private static string Nav(double x, double y) => string.Create(CultureInfo.InvariantCulture, $"nav:{(Base + x - 24468) / 240},{(Base + y - 24468) / 240},0");

    private static EmitResult Emit(string json, FakeMeshProbe? probe = null) =>
        new TripEmitter(probe ?? new FakeMeshProbe()).Emit(NavEmitRequest.Parse(JsonNode.Parse(json)!));

    private static string Trip(string legs, string start = "") =>
        $$"""{"start":"{{(start.Length > 0 ? start : Nav(0, 0))}}","legs":[{{legs}}]}""";

    [Test]
    public void EachTeleportEndsANavAndTheLastWalkIsItsOwn()
    {
        var result = Emit(Trip($$"""
            {"kind":"gem","item":"Town Network Sending Gem","land":"landblock:0007","arrive":"{{Nav(10, 0)}}"},
            {"kind":"walk","to":"{{Nav(60, 0)}}"},
            {"kind":"portal","name":"Portal to Arwic","object":"{{Nav(120, 0)}}","land":"landblock:C6A9","arrive":"{{Nav(200, 0)}}"},
            {"kind":"walk","to":"{{Nav(260, 0)}}"}
            """));

        Assert.That(result.Navs.Select(n => n.Suffix), Is.EqualTo(new[] { "1", "2", "3" }));
        Assert.That(result.Navs.Select(n => n.EndsWith), Is.EqualTo(new[] { "gem", "portal", "none" }));
        Assert.That(result.Navs.Select(n => n.Land), Is.EqualTo(new[] { "landblock:0007", "landblock:C6A9", "" }));
        Assert.That(result.Navs.All(n => n.RouteType == "once"), Is.True);
        Assert.That(result.Navs[1].Nodes.First(n => n.IsPoint).At.FlatDistanceTo(P(10, 0)), Is.LessThan(0.01));
        Assert.That(result.Navs[2].Nodes.First(n => n.IsPoint).At.FlatDistanceTo(P(200, 0)), Is.LessThan(0.01));
        Assert.That(result.Findings.Where(f => f.Sev == "error"), Is.Empty);
    }

    [Test]
    public void GemAndRecallLegsPauseBeforeAndAfter()
    {
        var result = Emit(Trip("""
            {"kind":"gem","item":"Halls of Introduction Gem","land":"landblock:012F"},
            {"kind":"recall","spell":1636,"land":"landblock:A9B4","pre_pause_ms":500,"pause_ms":9000}
            """));

        var gem = result.Navs[0].Nodes;
        Assert.That(gem.Select(n => n.T), Is.EqualTo(new[] { "pause", "chat", "pause" }));
        Assert.That(gem[0].Ms, Is.EqualTo(1000));
        Assert.That(gem[1].Text, Is.EqualTo("/ub usei Halls of Introduction Gem"));
        Assert.That(gem[2].Ms, Is.EqualTo(8000));
        var recall = result.Navs[1].Nodes;
        Assert.That(recall.Select(n => n.T), Is.EqualTo(new[] { "pause", "recall", "pause" }));
        Assert.That(recall[1].Spell, Is.EqualTo(1636));
        Assert.That(recall[2].Ms, Is.EqualTo(9000));
        Assert.That(result.Findings.Select(f => f.Code), Does.Not.Contain("teleport_no_pause"));
    }

    [Test]
    public void ASingleNavOptionKeepsEverythingTogether()
    {
        var result = Emit(Trip($$"""
            {"kind":"walk","to":"{{Nav(60, 0)}}"},
            {"kind":"recall","spell":1636,"arrive":"{{Nav(10, 10)}}"},
            {"kind":"walk","to":"{{Nav(60, 10)}}"}
            """).Replace("\"legs\"", "\"split\":\"none\",\"legs\""));

        Assert.That(result.Navs, Has.Count.EqualTo(1));
        Assert.That(result.Navs[0].Suffix, Is.EqualTo(""));
        Assert.That(result.Navs[0].Nodes.Count(n => n.T == "recall"), Is.EqualTo(1));
    }

    [Test]
    public void APortalLegStopsShortOfTheObjectOnALineIntoIt()
    {
        var result = Emit(Trip($$"""{"kind":"portal","name":"Portal to Arwic","object":"{{Nav(100, 0)}}","standoff_m":3}"""));

        var nodes = result.Navs[0].Nodes;
        var portal = nodes.Single(n => n.T == "portal");
        Assert.That(portal.Class, Is.EqualTo(14));
        Assert.That(portal.Obj!.Value.FlatDistanceTo(P(100, 0)), Is.LessThan(0.01));
        var points = nodes.Where(n => n.IsPoint).ToList();
        Assert.That(points[^1].At.FlatDistanceTo(P(100, 0)), Is.EqualTo(3.0).Within(0.05));
        Assert.That(points[^1].At.FlatDistanceTo(points[^2].At), Is.LessThanOrEqualTo(1.5 + 1e-6));
        Assert.That(Math.Abs(points[^1].At.Y - points[^2].At.Y), Is.LessThan(0.01));
        Assert.That(nodes[^1].T, Is.EqualTo("pause"));
        Assert.That(nodes[^1].Ms, Is.EqualTo(5000));
    }

    [Test]
    public void ThePortalWeAreWalkingIntoIsNotAvoided()
    {
        var probe = new FakeMeshProbe();
        probe.Portals.Add(Portal(100, 0));
        var result = Emit(Trip($$"""{"kind":"portal","name":"Portal to Arwic","object":"{{Nav(100, 0)}}"}"""), probe);

        Assert.That(result.Findings.Select(f => f.Code), Does.Not.Contain("portal_near"));
        Assert.That(probe.Requests.All(r => r.TargetPortal is { } t && t.FlatDistanceTo(P(100, 0)) < 0.01), Is.True);
    }

    [Test]
    public void APortalLegWithWalkOffEmitsJustTheUse()
    {
        var result = Emit(Trip($$"""
            {"kind":"manual","points":["{{Nav(0, 0)}}","{{Nav(3, 0)}}"]},
            {"kind":"portal","name":"Dungeon Portal","object":"{{Nav(6, 0)}}","walk":false}
            """));

        Assert.That(result.Navs[0].Nodes.Select(n => n.T), Is.EqualTo(new[] { "point", "point", "portal", "pause" }));
    }

    [Test]
    public void DoorLegWritesTheUseAndPauseThenTightPointsThroughTheDoorway()
    {
        var result = Emit(Trip($$"""
            {"kind":"door","at":"{{Nav(40, 0)}}"},
            {"kind":"walk","to":"{{Nav(100, 0)}}"}
            """));

        var nodes = result.Navs[0].Nodes;
        var door = nodes.FindIndex(n => n.T == "chat");
        Assert.That(nodes[door].Text, Is.EqualTo("/ub usel Door"));
        Assert.That(nodes[door + 1].T, Is.EqualTo("pause"));
        Assert.That(nodes[door + 1].Ms, Is.EqualTo(800));
        var after = nodes.Skip(door + 2).Where(n => n.IsPoint).Take(4).ToList();
        for (var i = 1; i < after.Count; i++)
            Assert.That(after[i].At.FlatDistanceTo(after[i - 1].At), Is.LessThanOrEqualTo(1.5 + 1e-6));
        var before = nodes.Take(door).Where(n => n.IsPoint).Reverse().Take(3).ToList();
        Assert.That(before[0].At.FlatDistanceTo(before[1].At), Is.LessThanOrEqualTo(1.5 + 1e-6));
        Assert.That(nodes.Select(n => n.Text), Does.Not.Contain("/re"));
    }

    [Test]
    public void ProvenAndManualPointsKeepTheirSourceAndIndoorCells()
    {
        var result = Emit(Trip("""
            {"kind":"proven","points":["cell:00070145,70,-80,0","cell:00070146,70,-60,0"]},
            {"kind":"manual","points":["cell:977B0013,10.5,20.5,26.1"]}
            """, "cell:00070145,70,-80,0"), new FakeMeshProbe { Tiles = _ => TileKind.Stub });

        var points = result.Navs[0].Nodes;
        Assert.That(points.Select(n => n.Src), Is.EqualTo(new[] { "proven", "proven", "manual" }));
        Assert.That(points[0].Cell, Is.EqualTo(0x00070145u));
        Assert.That(points[1].LocalY, Is.EqualTo(-60).Within(1e-9));
        Assert.That(result.Findings.Select(f => f.Code), Does.Contain("manual_leg"));
        Assert.That(result.Findings.Where(f => f.Sev == "error"), Is.Empty);
        var json = EmitJson.Write(result)["navs"]![0]!["nodes"]![1]!.AsObject();
        Assert.That(json["cell"]!.GetValue<string>(), Is.EqualTo("00070146"));
        Assert.That(json["y"]!.GetValue<double>(), Is.EqualTo(-60).Within(1e-9));
    }

    [Test]
    public void AWalkAfterATeleportWithoutAnArrivePointNeedsAFrom()
    {
        var json = Trip($$"""
            {"kind":"gem","item":"Town Network Sending Gem"},
            {"kind":"walk","to":"{{Nav(60, 0)}}"}
            """);
        var error = Assert.Throws<RequestException>(() => Emit(json))!;
        Assert.That(error.Message, Does.Contain("leg 1").And.Contain("arrive"));

        var fixedJson = json.Replace("\"item\":\"Town Network Sending Gem\"", $"\"item\":\"Town Network Sending Gem\",\"arrive\":\"{Nav(5, 0)}\"");
        Assert.That(Emit(fixedJson).Navs, Has.Count.EqualTo(2));
    }

    [Test]
    public void ARequestMayStartWithATeleportAndHaveNoStartPoint()
    {
        var result = Emit("""{"legs":[{"kind":"recall","spell":1636,"land":"landblock:A9B4"}]}""");

        Assert.That(result.Navs, Has.Count.EqualTo(1));
        Assert.That(result.Navs[0].EndsWith, Is.EqualTo("recall"));
        Assert.Throws<RequestException>(() => NavEmitRequest.Parse(JsonNode.Parse($$"""{"legs":[{"kind":"walk","to":"{{Nav(1, 1)}}"}]}""")!));
    }

    [Test]
    public void ChatLegsPassThroughAndATeleportChatSplits()
    {
        var result = Emit(Trip("""
            {"kind":"chat","text":"/vt echo hello"},
            {"kind":"pause","ms":300},
            {"kind":"chat","text":"/ub uselp Lord Brem's War Tent","land":"landblock:49E4"},
            {"kind":"pause","ms":5000}
            """));

        Assert.That(result.Navs, Has.Count.EqualTo(2));
        Assert.That(result.Navs[0].Nodes.Select(n => n.T), Is.EqualTo(new[] { "chat", "pause", "chat" }));
        Assert.That(result.Navs[0].EndsWith, Is.EqualTo("portal"));
        Assert.That(result.Navs[0].Land, Is.EqualTo("landblock:49E4"));
        Assert.That(result.Findings.Select(f => f.Code), Does.Contain("teleport_no_pause"));
    }

    [Test]
    public void ReCommandsStillFailInFarmBuilders()
    {
        var result = Emit(Trip("""{"kind":"chat","text":"/re startmeta x"}""").Replace("\"legs\"", "\"builder\":\"aFTest\",\"legs\""));

        Assert.That(result.Findings.Any(f => f.Code == "re_command" && f.Sev == "error"), Is.True);
    }

    [Test]
    public void EmittingTwiceGivesTheSameJson()
    {
        var json = Trip($$"""
            {"kind":"gem","item":"Town Network Sending Gem","arrive":"{{Nav(5, 0)}}"},
            {"kind":"portal","name":"Portal to Arwic","object":"{{Nav(90, 0)}}","land":"landblock:C6A9"}
            """);

        Assert.That(EmitJson.Write(Emit(json)).ToJsonString(), Is.EqualTo(EmitJson.Write(Emit(json)).ToJsonString()));
    }
}
