using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

using NUnit.Framework;

using RedoxExtensions.WorldRecording;

namespace RedoxExtensions.Tests.WorldRecording;

[TestFixture]
public class WorldRecordJsonTests
{
    private static readonly DateTime T = new DateTime(2026, 12, 1, 18, 4, 5, 123, DateTimeKind.Utc);

    private static JsonElement Parse(Dictionary<string, object> record) => JsonDocument.Parse(WorldRecordJson.Line(record)).RootElement;

    /// <summary>Property names, with those of nested objects as "name.child"; field order and values don't matter.</summary>
    private static List<string> Shape(JsonElement e, string prefix = "")
    {
        var names = new List<string>();
        foreach (var p in e.EnumerateObject())
        {
            names.Add(prefix + p.Name);
            if (p.Value.ValueKind == JsonValueKind.Object)
                names.AddRange(Shape(p.Value, prefix + p.Name + "."));
        }

        names.Sort(StringComparer.Ordinal);
        return names;
    }

    private static Dictionary<string, JsonElement> FixtureShapes()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "WorldRecorder", "2026-12-01.4242.jsonl");
        var shapes = new Dictionary<string, JsonElement>();
        foreach (var line in File.ReadAllLines(path))
        {
            if (line.Trim().Length == 0)
                continue;
            JsonElement e;
            try
            {
                e = JsonDocument.Parse(line).RootElement;
            }
            catch (JsonException)
            {
                continue; // The fixture ends with a deliberately truncated line.
            }

            var key = e.GetProperty("type").GetString();
            if (key == "portal" && e.GetProperty("via").ValueKind == JsonValueKind.Null)
                continue;
            if (key == "portal" && !e.GetProperty("settled").GetBoolean())
                continue;
            if (!shapes.ContainsKey(key))
                shapes[key] = e.Clone();
        }

        return shapes;
    }

    [Test]
    public void TimeIsUtcWithMillisecondsAndZ()
    {
        Assert.That(WorldRecordJson.Iso(T), Is.EqualTo("2026-12-01T18:04:05.123Z"));
        Assert.That(WorldRecordJson.Iso(T.ToLocalTime()), Is.EqualTo("2026-12-01T18:04:05.123Z"));
    }

    [Test]
    public void PosRoundsToTwoDecimalsAndUsesEightUpperHexDigits()
    {
        var pos = Pos.FromLandcell(0x01A3027D, 47.4549, -54.105, -0.001).ToJson();

        Assert.That(pos["cell"], Is.EqualTo("01A3027D"));
        Assert.That(pos["x"], Is.EqualTo(47.45));
        Assert.That(pos["y"], Is.EqualTo(-54.11));
        Assert.That(pos["z"], Is.EqualTo(0.0));
        Assert.That(Pos.FromLandcell(unchecked((int)0xDA55001D), 1, 2, 3).CellHex, Is.EqualTo("DA55001D"));
        Assert.That(Pos.FromLandcell(0x0007, 1, 2, 3).CellHex, Is.EqualTo("00000007"));
    }

    [Test]
    public void SessionMatchesTheContract()
    {
        var e = Parse(WorldRecordJson.Session(T, "start", 4242, "InfiniteLeaftide"));

        Assert.That(e.GetProperty("v").GetInt32(), Is.EqualTo(1));
        Assert.That(e.GetProperty("type").GetString(), Is.EqualTo("session"));
        Assert.That(e.GetProperty("t").GetString(), Is.EqualTo("2026-12-01T18:04:05.123Z"));
        Assert.That(e.GetProperty("event").GetString(), Is.EqualTo("start"));
        Assert.That(e.GetProperty("recorder").GetString(), Is.EqualTo("1.1.0"), "1.1.0 writes mob records");
        Assert.That(e.GetProperty("pid").GetInt32(), Is.EqualTo(4242));
        Assert.That(Shape(e), Is.EqualTo(Shape(FixtureShapes()["session"])));
    }

    [Test]
    public void SightMatchesTheFixtureShape()
    {
        var at = Pos.FromLandcell(0x01A3027D, 47.45, -54.10, -90.0);
        var e = Parse(WorldRecordJson.Sight(T, 1880766141, 694200123, "Factory Foreman", "Npc", at, 28.15));

        Assert.That(Shape(e), Is.EqualTo(Shape(FixtureShapes()["sight"])));
        Assert.That(e.GetProperty("id").GetInt32(), Is.EqualTo(1880766141));
        Assert.That(e.GetProperty("class").GetString(), Is.EqualTo("Npc"));
        Assert.That(e.GetProperty("at").GetProperty("cell").GetString(), Is.EqualTo("01A3027D"));
        Assert.That(e.GetProperty("heading").GetDouble(), Is.EqualTo(28.15));
    }

    [Test]
    public void SightWithoutHeadingOmitsIt()
    {
        var e = Parse(WorldRecordJson.Sight(T, -5, 1, "X", "Door", Pos.FromLandcell(0x01A3027D, 1, 2, 3), null));

        Assert.That(e.TryGetProperty("heading", out _), Is.False);
        Assert.That(e.GetProperty("id").GetInt32(), Is.EqualTo(-5));
    }

    [Test]
    public void UseUseItemAndCastMatchTheFixtureShapes()
    {
        var shapes = FixtureShapes();
        var at = Pos.FromLandcell(0x00070140, -101.66, -97.09, 0);

        Assert.That(Shape(Parse(WorldRecordJson.Use(T, 1, 2, "Shoushi Portal", "Portal", at))), Is.EqualTo(Shape(shapes["use"])));
        Assert.That(Shape(Parse(WorldRecordJson.UseItem(T, -256000000, 5678, "Town Network Sending Gem"))), Is.EqualTo(Shape(shapes["useItem"])));
        Assert.That(Shape(Parse(WorldRecordJson.Cast(T, 1635, "Lifestone Recall", 0))), Is.EqualTo(Shape(shapes["cast"])));
        Assert.That(Parse(WorldRecordJson.Use(T, 1, 2, "X", "Portal", null)).TryGetProperty("at", out _), Is.False);
    }

    [Test]
    public void VisitMatchesTheFixtureShapeAndWritesNullLeave()
    {
        var e = Parse(WorldRecordJson.Visit(T, "DA55", false, T.AddSeconds(-5), null, new string[0], new[] { new[] { 3, 4 }, new[] { 3, 5 } }));

        Assert.That(Shape(e), Is.EqualTo(Shape(FixtureShapes()["visit"])));
        Assert.That(e.GetProperty("leave").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(e.GetProperty("indoor").GetBoolean(), Is.False);
        Assert.That(e.GetProperty("grid")[1][1].GetInt32(), Is.EqualTo(5));
        Assert.That(e.GetProperty("cells").GetArrayLength(), Is.EqualTo(0));
    }

    [Test]
    public void PortalMatchesTheFixtureShapeAndViaDropsV()
    {
        var use = WorldRecordJson.UseItem(T, 1, 2, "Town Network Sending Gem");
        var e = Parse(WorldRecordJson.Portal(T, T, T.AddSeconds(4), true, Pos.FromLandcell(0x0007, 1, 2, 3), Pos.FromLandcell(0x00070145, 70, -80, 0.01), WorldRecordJson.AsVia(use)));

        Assert.That(Shape(e), Is.EqualTo(Shape(FixtureShapes()["portal"])));
        Assert.That(e.GetProperty("via").TryGetProperty("v", out _), Is.False);
        Assert.That(e.GetProperty("via").GetProperty("type").GetString(), Is.EqualTo("useItem"));
        Assert.That(use.ContainsKey("v"), Is.True);
    }

    [Test]
    public void PortalWithoutViaWritesNull()
    {
        var e = Parse(WorldRecordJson.Portal(T, T, T, false, null, null, null));

        Assert.That(e.GetProperty("via").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(e.GetProperty("settled").GetBoolean(), Is.False);
    }

    [Test]
    public void LinesAreSingleLinesOfValidJson()
    {
        var line = WorldRecordJson.Line(WorldRecordJson.Sight(T, 1, 2, "Naïve \"Quote\"\n", "Npc", Pos.FromLandcell(0x01A3027D, 1, 2, 3), 1));

        Assert.That(line, Does.Not.Contain("\n"));
        Assert.That(JsonDocument.Parse(line).RootElement.GetProperty("name").GetString(), Is.EqualTo("Naïve \"Quote\"\n"));
    }
}
