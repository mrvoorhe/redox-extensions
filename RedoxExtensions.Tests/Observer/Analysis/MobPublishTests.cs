#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using RedoxExtensions.Nav;
using RedoxExtensions.Observer;
using RedoxExtensions.Observer.Analysis;
using RedoxExtensions.Observer.Publishing;
using RedoxExtensions.Tests.Observer.Publishing;

namespace RedoxExtensions.Tests.Observer.Analysis;

/// <summary>The spawn files through the publisher: one per landblock, only the changed ones written.</summary>
[TestFixture]
public class MobPublishTests
{
    private PubSandbox _sb = null!;
    private MobDb _db = null!;

    [SetUp]
    public void SetUp()
    {
        _sb = new PubSandbox();
        _db = new MobDb();
    }

    [TearDown]
    public void TearDown()
    {
        _db.Dispose();
        _sb.Dispose();
    }

    private static int _minute;

    private static MobSighting[] Three(string name, uint cell, double x) => Enumerable.Range(0, 3).Select(i =>
    {
        var t = new DateTime(2026, 12, 10, 18, 0, 0, DateTimeKind.Utc).AddSeconds(_minute++ * 10);
        return new MobSighting("f", t.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"), t, _minute, 5, name, null, null, new CellPos(cell, x, 20, 40), 3.0, true, "spool");
    }).ToArray();

    private PublishOutcome Publish(CommitMode mode = CommitMode.Never, bool world = true) =>
        _sb.Publisher.Apply(_sb.Options, _db.Db, new PublishPlan { Server = "ilt" }, mode, world);

    private const string A = "monsters/spawns/a9b4.observed.json", B = "monsters/spawns/c6a9.observed.json";

    [Test]
    public void OnlyTheLandblockThatChangedIsWritten()
    {
        _db.Add(Three("Grievver", 0xA9B40022, 20).Concat(Three("Rabbit", 0xC6A90022, 20)));
        Assert.That(Publish().Written, Is.EquivalentTo(new[] { A, B }));
        Assert.That(Publish().Written, Is.Empty);
        _db.Add(Three("Rabbit", 0xC6A90022, 20));
        Assert.That(Publish(world: false).Written, Is.EqualTo(new[] { B }));
        Assert.That(_db.Count("SELECT COUNT(*) FROM mob_dirty"), Is.Zero);
    }

    [Test]
    public void TheOldSingleFileGivesItsIdsAndIsReplaced()
    {
        _sb.WriteHand(OverlayLayout.LegacyMonsterFile, """{"schema":"redox-navoverlay/monster-spawns/1","spots":[{"id":"obs-mobspot-a9b4-9","indoor":false,"at":{"cell":"A9B40022","x":21,"y":20,"z":40}}]}""");
        _sb.Git("add", "-A");
        _sb.Git("commit", "-q", "-m", "old layout");
        _db.Add(Three("Grievver", 0xA9B40022, 20).Concat(Three("Rabbit", 0xA9B40022, 80)));
        var o = Publish(CommitMode.Now);
        Assert.That(o.Deleted, Is.EqualTo(new[] { OverlayLayout.LegacyMonsterFile }));
        Assert.That(_db.Spots.Select(s => s.Id), Is.EquivalentTo(new[] { "obs-mobspot-a9b4-9", "obs-mobspot-a9b4-10" }));
        Assert.That(o.CommitMessage, Is.EqualTo("observer: +1 spawn spots"));
        Assert.That(_sb.Git("status", "--porcelain"), Is.Empty);
        _db.Add(Three("Drudge", 0xA9B40022, 140));
        Assert.That(Publish(CommitMode.Now).CommitMessage, Is.EqualTo("observer: +1 spawn spots"));
    }

    [Test]
    public void ARevertedFileComesBackWithTheNextProcess()
    {
        _db.Add(Three("Grievver", 0xA9B40022, 20));
        Publish();
        File.Delete(_sb.Layout.FilePath(A));
        Assert.That(Publish().Written, Is.Empty);
        var next = new OverlayPublisher(_sb.Services).Apply(_sb.Options, _db.Db, new PublishPlan(), CommitMode.Never);
        Assert.That(next.Written, Is.EqualTo(new[] { A }));
    }

    [Test]
    public void NoMonsterDataLeavesPublishedFilesAlone()
    {
        _sb.WriteHand(A, "{}");
        _sb.WriteHand(OverlayLayout.LegacyMonsterFile, "{}");
        Publish();
        Assert.That(_sb.Exists(A) && _sb.Exists(OverlayLayout.LegacyMonsterFile), Is.True);
    }

    [Test]
    public void IgnoreRulesForSpotsAndNamesComeAndGo()
    {
        _db.Add(Three("Grievver", 0xA9B40022, 20).Concat(Three("Rabbit", 0xA9B40022, 80)));
        Publish();
        var before = _sb.Read(A);
        const string head = """{"schema":"redox-navoverlay/observed-ignore/1","ignore":[""";
        _sb.WriteHand("observed.ignore.json", head + """{"id":"obs-mobspot-a9b4-2","reason":"test"}]}""");
        Publish();
        Assert.That(_sb.Read(A), Does.Contain("obs-mobspot-a9b4-1").And.Not.Contain("obs-mobspot-a9b4-2"));

        _sb.WriteHand("observed.ignore.json", head + """{"match":{"type":"Monster","name":"Rabbit"},"reason":"test"}]}""");
        Publish();
        Assert.That(_sb.Read(A), Does.Contain("Grievver").And.Not.Contain("Rabbit"));

        _sb.WriteHand("observed.ignore.json", head + "]}");
        Publish();
        Assert.That(_sb.Read(A), Is.EqualTo(before), "the ids and counts come back");
    }

    [Test]
    public void ACharacterNameHoldsBackOnlyItsOwnFile()
    {
        _sb.Services.GetEnv = k => k == "PUBLIC_EXTRA_NAMES" ? "Rexford" : null;
        _db.Add(Three("Grievver", 0xA9B40022, 20).Concat(Three("Rexford's Friend", 0xC6A90022, 20)));
        var o = Publish();
        Assert.That(o.Errors, Has.Some.Contain("character name"));
        Assert.That(o.Written, Is.EqualTo(new[] { A }));
        Assert.That(_db.Count("SELECT COUNT(*) FROM mob_dirty"), Is.EqualTo(1), "tried again next time");
    }
}
