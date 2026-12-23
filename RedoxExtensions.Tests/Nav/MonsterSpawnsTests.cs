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

    /// <summary>The single-file fixture split into <c>monsters/spawns/&lt;landblock&gt;.observed.json</c> under a new
    /// server dir, each with the <c>generated</c> of the fixture but the first, which is older.</summary>
    private static string SplitFixture()
    {
        var doc = JsonNode.Parse(File.ReadAllText(Path.Combine(Dir, "spawns.observed.json")))!.AsObject();
        var server = Directory.CreateTempSubdirectory("mobspawns-").FullName;
        var folder = Path.Combine(server, "monsters", "spawns");
        Directory.CreateDirectory(folder);
        var groups = doc["spots"]!.AsArray().GroupBy(s => s!["at"]!["cell"]!.GetValue<string>()[..4].ToLowerInvariant())
            .OrderBy(g => g.Key, StringComparer.Ordinal).ToList();
        Assert.That(groups.Count, Is.GreaterThan(1));
        for (var i = 0; i < groups.Count; i++)
        {
            var file = new JsonObject
            {
                ["schema"] = doc["schema"]!.DeepClone(),
                ["landblock"] = groups[i].Key,
                ["generated"] = i == 0 ? "2000-01-01T00:00:00Z" : doc["generated"]!.GetValue<string>(),
                ["spots"] = new JsonArray(groups[i].Reverse().Select(s => s!.DeepClone()).ToArray()),
            };
            File.WriteAllText(Path.Combine(folder, $"{groups[i].Key}.observed.json"), file.ToJsonString());
        }

        return server;
    }

    [TestCaseSource(nameof(Cases))]
    public void SharedCaseFromLandblockFiles(string[] args, string expectedJson)
    {
        var server = SplitFixture();
        try
        {
            var file = MonsterSpawns.Load(MonsterSpawns.SpawnsPath(server));
            var actual = MonsterSpawns.Query(file, MonsterSpawns.ParseArgs(args), a => new[] { Path.Combine(Dir, a) });
            AssertSame(JsonNode.Parse(expectedJson), actual, "$");
        }
        finally
        {
            Directory.Delete(server, true);
        }
    }

    [Test]
    public void FolderWinsOverTheOldFileAndAnEmptyFolderFallsBack()
    {
        var server = SplitFixture();
        try
        {
            var monsters = Path.Combine(server, "monsters");
            var folder = Path.Combine(monsters, "spawns");
            var old = Path.Combine(monsters, "spawns.observed.json");
            File.WriteAllText(old, "{\"spots\":[]}");
            Assert.That(MonsterSpawns.SpawnsPath(server), Is.EqualTo(folder));
            Assert.That(MonsterSpawns.Load(folder).Spots.Select(s => s.Id), Is.Ordered.Using((IComparer<string>)StringComparer.Ordinal));

            foreach (var f in Directory.GetFiles(folder)) File.Delete(f);
            Assert.That(MonsterSpawns.SpawnsPath(server), Is.EqualTo(old));
            Assert.That(MonsterSpawns.Load(old).Spots, Is.Empty);

            var error = new StringWriter();
            Assert.That(MonsterSpawns.Run(new[] { "stats", "--file", folder }, new StringWriter(), error, _ => null), Is.EqualTo(1));
            Assert.That(error.ToString(), Does.Contain("no spawn spots at"));
        }
        finally
        {
            Directory.Delete(server, true);
        }
    }

    [Test]
    public void RunReadsTheDefaultFolderOfAMonoRootAndNamesABadFile()
    {
        var server = SplitFixture();
        var root = Directory.CreateTempSubdirectory("mobroot-").FullName;
        try
        {
            var overlay = Path.Combine(root, "navdata", "overlay", "ilt");
            Directory.CreateDirectory(Path.GetDirectoryName(overlay)!);
            Directory.Move(server, overlay);
            var output = new StringWriter();
            var error = new StringWriter();
            Assert.That(MonsterSpawns.Run(new[] { "stats", "--mono-root", root }, output, error, _ => null), Is.EqualTo(0), error.ToString());
            Assert.That(JsonNode.Parse(output.ToString())!["spots"]!.GetValue<int>(), Is.EqualTo(8));

            File.WriteAllText(Path.Combine(overlay, "monsters", "spawns", "ffff.observed.json"), "{");
            Assert.That(MonsterSpawns.Run(new[] { "stats", "--mono-root", root }, new StringWriter(), error, _ => null), Is.EqualTo(1));
            Assert.That(error.ToString(), Does.Contain("ffff.observed.json"));
        }
        finally
        {
            Directory.Delete(root, true);
            if (Directory.Exists(server)) Directory.Delete(server, true);
        }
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
