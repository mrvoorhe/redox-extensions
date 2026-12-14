using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

using NUnit.Framework;

using RedoxExtensions.AgentCli;
using RedoxExtensions.Tests.Nav;

namespace RedoxExtensions.Tests.NavEmit;

/// <summary>rectl nav find, nav scout and place:&lt;name&gt; on a synthetic world (no game, no bridge).</summary>
[TestFixture]
[Category("Nav")]
public class NavFindCliTests
{
    private SyntheticWorld _world = null!;
    private string _overlay = "";

    // The synthetic floor covers world x/y 0..190 (landblock 0000): nav -101.95 .. -101.16.
    [OneTimeSetUp]
    public void SetUp()
    {
        _world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 190, 190));
        File.WriteAllText(Path.Combine(_world.Dir, "navdata.id"), "synthetic");
        File.WriteAllText(Path.Combine(_world.Dir, "locations.json"), """
            {"locations": [
              {"id": 1, "name": "Rexford", "type": "Town", "cell": "00000001", "place": "outdoor", "ns": -101.55, "ew": -101.55},
              {"id": 2, "name": "Wexley the Smith", "type": "Vendor", "cell": "00000001", "place": "outdoor", "ns": -101.5, "ew": -101.6},
              {"id": 3, "name": "Guard", "type": "NPC", "cell": "00000001", "place": "outdoor", "ns": -101.9, "ew": -101.9},
              {"id": 4, "name": "Guard", "type": "NPC", "cell": "00000001", "place": "outdoor", "ns": -101.3, "ew": -101.3},
              {"id": 5, "name": "Hall of Deeps", "type": "Portal", "cell": "00000002", "place": "outdoor", "ns": -101.4, "ew": -101.4,
               "quest": true, "dest": {"cell": "01E90100", "place": "dungeon", "name": "Deeps"}},
              {"id": 6, "name": "Brannoc the Deepkeeper", "type": "NPC", "cell": "01E901AD", "place": "dungeon"}
            ]}
            """);
        _overlay = Path.Combine(Path.GetDirectoryName(_world.Dir)!, "overlay-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(_overlay, "ilt", "atlas"));
        File.WriteAllText(Path.Combine(_overlay, "ilt", "atlas", "locations.observed.json"), """
            {"schema":"redox-navoverlay/locations/1","server":"ilt","ops":[
              {"op":"add","id":"obs-npc-0000-valdor","entry":{"name":"Valdor ","type":"NPC","cell":"00000105","guid":1880766141,
               "x":60,"y":70,"z":6},"source":"observer","confidence":"observed","added":"2026-12-01",
               "evidence":{"sightings":3,"days":1,"first":"2026-12-01","last":"2026-12-01"}}]}
            """);
    }

    [OneTimeTearDown]
    public void TearDown()
    {
        try { Directory.Delete(_overlay, true); } catch (IOException) { }
        try { Directory.Delete(_world.Dir, true); } catch (IOException) { }
    }

    private (int Exit, string Out, string Err) Run(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var all = args.Concat(new[] { "--navdata", _world.Dir, "--overlay", _overlay, "--server", "ilt", "--no-learned" }).ToArray();
        var exit = new Cli(output, error, _ => null).Run(all);
        return (exit, output.ToString(), error.ToString());
    }

    [Test]
    public void FindListsBaseAndObservedPlaces()
    {
        var run = Run("nav", "find", "VALDOR");

        Assert.That(run.Exit, Is.EqualTo(Cli.ExitOk), run.Err);
        var m = JsonNode.Parse(run.Out)!["matches"]![0]!;
        Assert.That(m["name"]!.GetValue<string>(), Is.EqualTo("Valdor "), "the exact game name, trailing space included");
        Assert.That(m["guid"]!.GetValue<long>(), Is.EqualTo(1880766141));
        Assert.That(m["guidHex"]!.GetValue<string>(), Is.EqualTo("0x701A36BD"));
        Assert.That(m["confidence"]!.GetValue<string>(), Is.EqualTo("observed"));
        Assert.That(m["cell"]!.GetValue<string>(), Is.EqualTo("00000105"));
        Assert.That(m["goTo"]!.GetValue<string>(), Does.EndWith("--goal-cell 00000105"));

        var smith = Run("nav", "find", "smith", "--type", "vendor");
        Assert.That(JsonNode.Parse(smith.Out)!["matches"]![0]!["layer"]!.GetValue<string>(), Is.EqualTo("base"));
    }

    [Test]
    public void FindGivesTheWayIntoADungeonPlace()
    {
        var run = Run("nav", "find", "brannoc");

        Assert.That(run.Exit, Is.EqualTo(Cli.ExitOk), run.Err);
        var m = JsonNode.Parse(run.Out)!["matches"]![0]!;
        Assert.That(m["place"]!.GetValue<string>(), Is.EqualTo("dungeon"));
        Assert.That(m["goTo"]!.GetValue<string>(), Does.StartWith("-101.40000 -101.40000 --mesh").And.EndWith("--into-portal"));
        var inside = m["inside"]!;
        Assert.That(inside["landblock"]!.GetValue<string>(), Is.EqualTo("01E9"));
        Assert.That(inside["cell"]!.GetValue<string>(), Is.EqualTo("01E901AD"));
        Assert.That(inside["entrance"]!["name"]!.GetValue<string>(), Is.EqualTo("Hall of Deeps"));
        Assert.That(inside["entrance"]!["destCell"]!.GetValue<string>(), Is.EqualTo("01E90100"));
        Assert.That(inside["entrance"]!["quest"]!.GetValue<bool>(), Is.True);
    }

    [Test]
    public void FindWithNoMatchExitsOneAndWaitRetries()
    {
        var run = Run("nav", "find", "Cobble", "--wait", "0.3");

        Assert.That(run.Exit, Is.EqualTo(Cli.ExitFailed));
        var json = JsonNode.Parse(run.Out)!;
        Assert.That(json["count"]!.GetValue<int>(), Is.Zero);
        Assert.That(json["tries"]!.GetValue<int>(), Is.GreaterThan(1));
        Assert.That(Run("nav", "find").Exit, Is.EqualTo(Cli.ExitUsage));
    }

    [Test]
    public void PathToAPlaceByName()
    {
        var run = Run("nav", "path", "-101.9", "-101.5", "place:Wexley the Smith");

        Assert.That(run.Exit, Is.EqualTo(Cli.ExitOk), run.Err + run.Out);
        Assert.That(run.Err, Does.Contain("to: \"Wexley the Smith\""));
        var to = JsonNode.Parse(run.Out)!["to"]!;
        Assert.That(to["ew"]!.GetValue<double>(), Is.EqualTo(-101.6).Within(1e-6));
    }

    [Test]
    public void AnAmbiguousPlaceFailsUnlessNearPicksOne()
    {
        var run = Run("nav", "path", "-101.6", "-101.6", "place:guard");
        Assert.That(run.Exit, Is.EqualTo(Cli.ExitFailed));
        Assert.That(run.Err, Does.Contain("matches 2 places"));

        var near = Run("nav", "path", "-101.6", "-101.6", "place:guard", "--near", "-101.35,-101.35");
        Assert.That(near.Exit, Is.EqualTo(Cli.ExitOk), near.Err + near.Out);
        Assert.That(JsonNode.Parse(near.Out)!["to"]!["ew"]!.GetValue<double>(), Is.EqualTo(-101.3).Within(1e-6));
    }

    [Test]
    public void ScoutATownGivesStopsOnTheMeshThatSeeItAll()
    {
        var run = Run("nav", "scout", "Rexford", "--radius", "90", "--from", "-101.9,-101.9");

        Assert.That(run.Exit, Is.EqualTo(Cli.ExitOk), run.Err + run.Out);
        var json = JsonNode.Parse(run.Out)!;
        Assert.That(json["place"]!.GetValue<string>(), Is.EqualTo("Rexford"));
        Assert.That(json["placeType"]!.GetValue<string>(), Is.EqualTo("Town"));
        var stops = json["stops"]!.AsArray();
        Assert.That(stops.Count, Is.InRange(1, 4));
        Assert.That(json["uncovered"]!.GetValue<int>(), Is.Zero, "the whole 0..190 floor is walkable");

        var equals = Run("nav", "scout", "Rexford", "--radius=90", "--from=-101.9,-101.9");
        Assert.That(equals.Exit, Is.EqualTo(Cli.ExitOk), equals.Err + equals.Out);
        Assert.That(JsonNode.Parse(equals.Out)!["stops"]!.ToJsonString(), Is.EqualTo(stops.ToJsonString()), "--name=value is --name value");

        var walk = Run("nav", "scout", "0000", "--format", "walkto");
        Assert.That(walk.Exit, Is.EqualTo(Cli.ExitOk), walk.Err);
        Assert.That(walk.Out.Trim().Split(' ').Length % 2, Is.Zero);
    }
}
