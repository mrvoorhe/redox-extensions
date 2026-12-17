#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using NUnit.Framework;
using RedoxExtensions.Nav;
using RedoxExtensions.Observer;
using RedoxExtensions.Observer.Analysis;
using RedoxExtensions.Observer.Publishing;
using RedoxExtensions.Tests.Observer.Publishing;

namespace RedoxExtensions.Tests.Observer.Analysis;

/// <summary>Grouping monster sightings into spawn spots (MonsterRecorder.md §4.2) and publishing them (§4.4).</summary>
[TestFixture]
public class MobSpotsTests
{
    private static readonly DateTime T0 = new(2026, 12, 10, 18, 0, 0, DateTimeKind.Utc);
    private const uint Cell = 0xA9B40022; // outdoors

    private static MobSighting S(string name, double x, double y, int minutes, bool? still = true, string file = "2026-12-10.1.jsonl",
                                 uint cell = Cell, double z = 40, string source = "spool", long id = 0, double? hour = 5.0)
    {
        var t = T0.AddMinutes(minutes);
        return new MobSighting(file, t.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"), t, id == 0 ? 0x80000000L + minutes : id, 1234, name,
            "Grievver", 80, new CellPos(cell, x, y, z), hour, still, source);
    }

    private static MobResult Analyse(IEnumerable<MobSighting> s, IReadOnlyList<MobAnchor>? anchors = null) =>
        MobSpots.Analyse(s.ToList(), new List<VisitInfo>(), new HashSet<string> { "2026-12-10.1.jsonl" }, anchors ?? new List<MobAnchor>());

    [Test]
    public void TenRespawnsWithinThreeMetresAreOneSpot()
    {
        var rnd = new Random(7);
        var s = Enumerable.Range(0, 10).Select(i => S("Grievver", 100 + rnd.NextDouble() * 3, 30 + rnd.NextDouble() * 3, i * 10)).ToList();
        var r = Analyse(s);
        Assert.That(r.Spots, Has.Count.EqualTo(1));
        Assert.That(r.Spots[0].Id, Is.EqualTo("obs-mobspot-a9b4-1"));
        Assert.That(r.Spots[0].Kind, Is.EqualTo("fixed"));
        Assert.That(r.Spots[0].Quality, Is.EqualTo("ok"));
    }

    [Test]
    public void TwoAlternatingNamesMakeAMixedSpot()
    {
        var s = Enumerable.Range(0, 10).Select(i => S(i % 2 == 0 ? "Grievver" : "Grievver Shredder", 100 + i * 0.2, 30, i * 10));
        var r = Analyse(s);
        Assert.That(r.Spots, Has.Count.EqualTo(1));
        Assert.That(r.Spots[0].Kind, Is.EqualTo("mixed"));
        var names = MobSpots.SpotJson(r.Spots[0])["names"]!.AsArray();
        Assert.That(names, Has.Count.EqualTo(2));
    }

    [Test]
    public void AMidChaseSightingDoesNotDragTheSpot()
    {
        var s = Enumerable.Range(0, 8).Select(i => S("Grievver", 100 + (i % 3) * 0.5, 30, i * 10)).ToList();
        var before = Analyse(s).Spots.Single();
        s.Add(S("Grievver", 106.5, 30, 200, still: false)); // within the spot radius' reach of the chain, but moving
        s.Add(S("Grievver", 115, 30, 210, still: false));
        var after = Analyse(s);
        var spot = after.Spots.OrderByDescending(p => p.Sightings.Count).First();
        Assert.That(Math.Abs(spot.X - before.X), Is.LessThanOrEqualTo(1.0));
    }

    [Test]
    public void SpotsFarApartAreSeparateAndRebuildIsIdentical()
    {
        var s = new List<MobSighting>();
        for (var i = 0; i < 5; i++)
        {
            s.Add(S("Grievver", 20, 20, i * 10));
            s.Add(S("Rabbit", 150, 150, i * 10 + 1));
        }

        var a = Analyse(s);
        var b = Analyse(s.AsEnumerable().Reverse().OrderBy(x => x.Time));
        Assert.That(a.Spots, Has.Count.EqualTo(2));
        Assert.That(a.Spots.Select(x => MobSpots.SpotJson(x).ToJsonString()), Is.EqualTo(b.Spots.Select(x => MobSpots.SpotJson(x).ToJsonString())));
    }

    [Test]
    public void AnchorsKeepIdsAndNewSpotsGetTheNextNumber()
    {
        var anchors = new List<MobAnchor> { new("obs-mobspot-a9b4-7", 0xA9B4, 7, false, 150, 150, 40) };
        var s = Enumerable.Range(0, 3).SelectMany(i => new[] { S("Rabbit", 151, 150, i), S("Grievver", 20, 20, i + 5) });
        var r = Analyse(s, anchors);
        Assert.That(r.Spots.Select(x => x.Id), Is.EquivalentTo(new[] { "obs-mobspot-a9b4-7", "obs-mobspot-a9b4-8" }));
    }

    [Test]
    public void IndoorSpotsOnOtherFloorsStayApart()
    {
        const uint dungeon = 0x01A3027D;
        var s = Enumerable.Range(0, 4).SelectMany(i => new[]
        {
            S("Olthoi", 10, 10, i, cell: dungeon, z: -12), S("Olthoi", 10, 10, i + 10, cell: dungeon, z: -6),
        });
        var r = Analyse(s);
        Assert.That(r.Spots, Has.Count.EqualTo(2));
        Assert.That(r.Spots.All(x => x.Indoor));
    }

    [Test]
    public void OnlyMovingSightingsMakeAMovingSpotAndSeedsASeedSpot()
    {
        var r = Analyse(new[]
        {
            S("Grievver", 20, 20, 0, still: false), S("Grievver", 20.5, 20, 5, still: false),
            S("Rabbit", 150, 150, 0, source: "mobsurvey", hour: null), S("Rabbit", 150, 150.5, 1, source: "mobsurvey", hour: null),
        });
        var byName = r.Spots.ToDictionary(x => x.Sightings[0].Name);
        Assert.That(byName["Grievver"].Quality, Is.EqualTo("moving"));
        Assert.That(byName["Rabbit"].Quality, Is.EqualTo("seed"));
    }

    [Test]
    public void ASpawnPointSeenOnlyMovingIsStillOk()
    {
        // A farm spot: each respawn appears at the same place and is chasing someone 2 s later.
        var s = Enumerable.Range(0, 4).Select(i => S("Strawberry Jam Golem", 51.05, 40, i * 10, still: false));
        Assert.That(Analyse(s).Spots.Single().Quality, Is.EqualTo("ok"));
    }

    [Test]
    public void IgnoredNamesAreDroppedAndCounted()
    {
        var s = new[] { S("Grievver", 20, 20, 0), S("Rexford's Pet", 20, 20, 1) };
        var r = MobSpots.Analyse(s, new List<VisitInfo>(), new HashSet<string>(), new List<MobAnchor>(), n => n.Contains("Pet"));
        Assert.That(r.IgnoredSightings, Is.EqualTo(1));
        Assert.That(r.Spots.SelectMany(x => x.Sightings).Select(x => x.Name), Is.EqualTo(new[] { "Grievver" }));
    }

    [Test]
    public void FileJsonPassesLint()
    {
        var r = Analyse(Enumerable.Range(0, 3).Select(i => S("Grievver", 20, 20, i)));
        var text = PublishJson.Render(MobSpots.FileJson(r.Spots.Select(MobSpots.SpotJson), r.Newest));
        var errs = ObservedLint.Lint(new Dictionary<string, string> { [OverlayLayout.MonsterFile] = text },
            new Dictionary<string, string>(), Array.Empty<string>());
        Assert.That(errs, Is.Empty);
        var doc = JsonNode.Parse(text)!;
        Assert.That(doc["schema"]!.GetValue<string>(), Is.EqualTo("redox-navoverlay/monster-spawns/1"));
        Assert.That(doc["generated"]!.GetValue<string>(), Does.StartWith("2026-12-10T18:02"));
        Assert.That(doc["spots"]![0]!["hours"]!.AsArray(), Has.Count.EqualTo(ObserverRules.HourBuckets));
    }

    [Test]
    public void LintCatchesABadSpot()
    {
        const string bad = """{"schema":"redox-navoverlay/monster-spawns/1","source":"observer","spots":[{"id":"obs-mobspot-A9B4-1","at":{"cell":"A9B40022","x":1,"y":2,"z":3}}]}""";
        var errs = ObservedLint.Lint(new Dictionary<string, string> { [OverlayLayout.MonsterFile] = bad },
            new Dictionary<string, string>(), Array.Empty<string>());
        Assert.That(errs, Is.Not.Empty);
    }

    [Test]
    public void CommitMessageCountsNewSpawnSpots()
    {
        Assert.That(OverlayPublisher.CommitMessage(new PublishPlan { Server = "ilt" }, 3), Is.EqualTo("observer: +3 spawn spots"));
        Assert.That(OverlayPublisher.CommitMessage(new PublishPlan { Server = "ilt" }), Is.EqualTo("observer: update"));
    }
}

/// <summary>The spawn file through the publisher: written once, then left alone; spot-id ignore rules.</summary>
[TestFixture]
public class MobPublishTests
{
    private PubSandbox _sb = null!;

    [SetUp]
    public void SetUp() => _sb = new PubSandbox(git: false);

    [TearDown]
    public void TearDown() => _sb.Dispose();

    private static PublishPlan Plan(params string[] names)
    {
        var s = names.SelectMany((n, k) => Enumerable.Range(0, 3).Select(i =>
        {
            var t = new DateTime(2026, 12, 10, 18, k, i, DateTimeKind.Utc);
            return new MobSighting("f", t.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"), t, 100 + k * 10 + i, 5, n, null, null,
                new CellPos(0xA9B40022, 20 + k * 50, 20, 40), 3.0, true, "spool");
        })).ToList();
        var r = MobSpots.Analyse(s, new List<VisitInfo>(), new HashSet<string> { "f" }, new List<MobAnchor>());
        var plan = new PublishPlan { Server = "ilt", Monsters = new MonsterPlan { Generated = r.Newest, Anchors = MobSpots.AnchorsJson(r.Anchors) } };
        plan.Monsters.Spots.AddRange(r.Spots.Select(x => (x.Id, MobSpots.SpotJson(x))));
        return plan;
    }

    [Test]
    public void SecondPublishWithNoNewDataChangesNothing()
    {
        var first = _sb.Apply(Plan("Grievver", "Rabbit"), CommitMode.Never);
        Assert.That(first.Errors, Is.Empty);
        Assert.That(first.Written, Does.Contain(OverlayLayout.MonsterFile));
        var text = _sb.Read(OverlayLayout.MonsterFile);
        var second = _sb.Apply(Plan("Grievver", "Rabbit"), CommitMode.Never);
        Assert.That(second.Written, Is.Empty);
        Assert.That(_sb.Read(OverlayLayout.MonsterFile), Is.EqualTo(text));
    }

    [Test]
    public void IgnoredSpotIdIsLeftOut()
    {
        _sb.WriteHand("observed.ignore.json", """{"schema":"redox-navoverlay/observed-ignore/1","ignore":[{"id":"obs-mobspot-a9b4-2","reason":"test"}]}""");
        _sb.Apply(Plan("Grievver", "Rabbit"), CommitMode.Never);
        var text = _sb.Read(OverlayLayout.MonsterFile);
        Assert.That(text, Does.Contain("obs-mobspot-a9b4-1"));
        Assert.That(text, Does.Not.Contain("obs-mobspot-a9b4-2"));
    }
}
