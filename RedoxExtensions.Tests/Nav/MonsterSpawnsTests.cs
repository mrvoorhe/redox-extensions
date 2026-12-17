#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using NUnit.Framework;
using RedoxExtensions.Nav;

namespace RedoxExtensions.Tests.Nav;

/// <summary>
/// The shared cases (Fixtures/MonsterSpawns/cases.json), which meta-tools/tests/test_mobspawns.py runs too: both query
/// engines must give the same JSON.  Numbers compare within 1e-6 (int vs double doesn't matter).
/// </summary>
[TestFixture]
public class MonsterSpawnsTests
{
    private static string Dir => Path.Combine(AppContext.BaseDirectory, "Fixtures", "MonsterSpawns");

    private static IEnumerable<TestCaseData> Cases()
    {
        var doc = JsonNode.Parse(File.ReadAllText(Path.Combine(Dir, "cases.json")))!.AsObject();
        foreach (var c in doc["cases"]!.AsArray())
        {
            var args = c!["args"]!.AsArray().Select(a => a!.GetValue<string>()).ToArray();
            yield return new TestCaseData(args, c["expected"]!.ToJsonString()).SetName("mobs " + string.Join(' ', args));
        }
    }

    [TestCaseSource(nameof(Cases))]
    public void SharedCase(string[] args, string expectedJson)
    {
        var file = MonsterSpawns.Parse(JsonNode.Parse(File.ReadAllText(Path.Combine(Dir, "spawns.observed.json")))!.AsObject());
        var o = MonsterSpawns.ParseArgs(args);
        var actual = MonsterSpawns.Query(file, o, a => new[] { Path.Combine(Dir, a) });
        AssertSame(JsonNode.Parse(expectedJson), actual, "$");
    }

    [Test]
    public void RunPrintsJsonAndUsesTheGivenFile()
    {
        var doc = JsonNode.Parse(File.ReadAllText(Path.Combine(Dir, "spawns.observed.json")))!.AsObject();
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = MonsterSpawns.Run(new[] { "stats" }, output, error, _ => null, doc);
        Assert.That(exit, Is.EqualTo(0), error.ToString());
        Assert.That(JsonNode.Parse(output.ToString())!["spots"]!.GetValue<int>(), Is.EqualTo(8));
    }

    [Test]
    public void UnknownCommandAndBadRegexAreUsageErrors()
    {
        var doc = JsonNode.Parse(File.ReadAllText(Path.Combine(Dir, "spawns.observed.json")))!.AsObject();
        Assert.That(MonsterSpawns.Run(new[] { "frobnicate" }, new StringWriter(), new StringWriter(), _ => null, doc), Is.EqualTo(2));
        Assert.That(MonsterSpawns.Run(new[] { "where", "(" }, new StringWriter(), new StringWriter(), _ => null, doc), Is.EqualTo(2));
    }

    [TestCase("night", new[] { 0, 1, 6, 7 })]
    [TestCase("day", new[] { 2, 3, 4, 5 })]
    [TestCase("6-8", new[] { 3 })]
    [TestCase("14-2", new[] { 7, 0 })]
    [TestCase("3-5", new[] { 1, 2 })]
    public void HourBuckets(string spec, int[] expected) =>
        Assert.That(MonsterSpawns.HourBuckets(spec), Is.EquivalentTo(expected));

    private static void AssertSame(JsonNode? expected, JsonNode? actual, string path)
    {
        if (expected == null || actual == null)
        {
            Assert.That(actual == null, Is.EqualTo(expected == null), $"{path}: {actual?.ToJsonString()} vs {expected?.ToJsonString()}");
            return;
        }

        switch (expected)
        {
            case JsonObject eo:
                Assert.That(actual, Is.InstanceOf<JsonObject>(), path);
                var ao = actual.AsObject();
                Assert.That(ao.Select(p => p.Key).OrderBy(k => k), Is.EqualTo(eo.Select(p => p.Key).OrderBy(k => k)), $"{path}: keys");
                foreach (var (k, v) in eo) AssertSame(v, ao[k], $"{path}.{k}");
                break;
            case JsonArray ea:
                Assert.That(actual, Is.InstanceOf<JsonArray>(), path);
                var aa = actual.AsArray();
                Assert.That(aa.Count, Is.EqualTo(ea.Count), $"{path}: length {aa.ToJsonString()}");
                for (var i = 0; i < ea.Count; i++) AssertSame(ea[i], aa[i], $"{path}[{i}]");
                break;
            default:
                var ev = expected.AsValue();
                var av = actual.AsValue();
                if (ev.TryGetValue<double>(out var ed) && av.TryGetValue<double>(out var ad))
                    Assert.That(ad, Is.EqualTo(ed).Within(1e-6), path);
                else
                    Assert.That(av.ToJsonString(), Is.EqualTo(ev.ToJsonString()), path);
                break;
        }
    }
}
