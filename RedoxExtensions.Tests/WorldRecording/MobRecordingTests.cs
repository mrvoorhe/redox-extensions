using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

using NUnit.Framework;

using RedoxExtensions.WorldRecording;

namespace RedoxExtensions.Tests.WorldRecording;

/// <summary>The <c>mob</c> record (MonsterRecorder.md §3.2): filters, the 2 s still check, once per id per session.</summary>
[TestFixture]
public class MobRecordingTests
{
    private DateTime _now;
    private List<string> _lines;
    private WorldRecorderSettings _settings;
    private WorldRecorderCore _core;

    [SetUp]
    public void SetUp()
    {
        this._now = new DateTime(2026, 12, 15, 18, 0, 0, DateTimeKind.Utc);
        this._lines = new List<string>();
        this._settings = new WorldRecorderSettings();
        this._core = new WorldRecorderCore(() => this._now, () => this._settings, () => "Rexford", 4242, "TestServer", (line, _) => this._lines.Add(line));
        this._core.Start();
    }

    private List<JsonElement> Mobs() =>
        this._lines.Select(l => JsonDocument.Parse(l).RootElement).Where(e => e.GetProperty("type").GetString() == "mob").ToList();

    private static MobInfo Mob(int id, string name = "Grievver", double x = 101.2, double y = 33.75) => new MobInfo
    {
        Id = id, Wcid = 12345, Name = name, At = new Pos(0xA9B40021, x, y, 42.1), Heading = 190,
        Behavior = 0x14, CreateFlags2 = 0, GameHour = 14.5,
    };

    private void Advance(double seconds) => this._now = this._now.AddSeconds(seconds);

    private void ReadDue(Func<int, MobRead> read)
    {
        foreach (var id in this._core.MobsDue())
            this._core.OnMobRead(id, read(id));
    }

    [Test]
    public void AStillMonsterIsWrittenAfterItsSecondRead()
    {
        this._core.OnMobCreate(Mob(-2046881234));
        Assert.That(Mobs(), Is.Empty, "nothing before the second read");

        Advance(1.9);
        Assert.That(this._core.MobsDue(), Is.Empty);
        Advance(0.2);
        ReadDue(_ => new MobRead { At = new Pos(0xA9B40021, 101.3, 33.75, 42.1), Level = 80, Species = "Grievver" });

        var mob = Mobs().Single();
        Assert.That(mob.GetProperty("v").GetInt32(), Is.EqualTo(2));
        Assert.That(mob.GetProperty("id").GetInt32(), Is.EqualTo(-2046881234));
        Assert.That(mob.GetProperty("wcid").GetInt32(), Is.EqualTo(12345));
        Assert.That(mob.GetProperty("name").GetString(), Is.EqualTo("Grievver"));
        Assert.That(mob.GetProperty("at").GetProperty("cell").GetString(), Is.EqualTo("A9B40021"));
        Assert.That(mob.GetProperty("at").GetProperty("x").GetDouble(), Is.EqualTo(101.2), "the first-seen position");
        Assert.That(mob.GetProperty("heading").GetDouble(), Is.EqualTo(190));
        Assert.That(mob.GetProperty("level").GetInt32(), Is.EqualTo(80), "taken from the second read");
        Assert.That(mob.GetProperty("species").GetString(), Is.EqualTo("Grievver"));
        Assert.That(mob.GetProperty("gameHour").GetDouble(), Is.EqualTo(14.5));
        Assert.That(mob.GetProperty("still").GetBoolean(), Is.True);
        Assert.That(mob.GetProperty("t").GetString(), Is.EqualTo("2026-12-15T18:00:00.000Z"), "t is the CreateObject time");
        Assert.That(this._core.MobsWritten, Is.EqualTo(1));
    }

    [Test]
    public void AMovingMonsterIsNotStill()
    {
        this._core.OnMobCreate(Mob(1));
        Advance(2);
        ReadDue(_ => new MobRead { At = new Pos(0xA9B40021, 104, 33.75, 42.1) });

        Assert.That(Mobs().Single().GetProperty("still").GetBoolean(), Is.False);
        Assert.That(Mobs().Single().TryGetProperty("level", out _), Is.False, "unknown level is left out");
    }

    [Test]
    public void AMonsterGoneBeforeItsSecondReadHasNoStill()
    {
        this._core.OnMobCreate(Mob(1));
        this._core.OnMobCreate(Mob(2));
        this._core.OnRelease(1);
        Advance(2);
        ReadDue(_ => null);

        var mobs = Mobs();
        Assert.That(mobs, Has.Count.EqualTo(2));
        Assert.That(mobs.Any(m => m.TryGetProperty("still", out _)), Is.False);
    }

    [Test]
    public void EachIdIsWrittenOncePerSessionAndAgainAfterLogout()
    {
        this._core.OnMobCreate(Mob(1));
        Advance(2);
        ReadDue(_ => new MobRead { At = new Pos(0xA9B40021, 101.2, 33.75, 42.1) });
        this._core.OnMobCreate(Mob(1, x: 150));
        Advance(2);
        ReadDue(_ => new MobRead { At = new Pos(0xA9B40021, 150, 33.75, 42.1) });
        Assert.That(Mobs(), Has.Count.EqualTo(1));

        this._core.Logout();
        this._core.Login();
        this._core.OnMobCreate(Mob(1));
        Advance(2);
        ReadDue(_ => null);
        Assert.That(Mobs(), Has.Count.EqualTo(2));
    }

    [Test]
    public void ARespawnHasANewIdAndIsANewRecord()
    {
        this._core.OnMobCreate(Mob(1));
        this._core.OnMobCreate(Mob(2));
        Advance(2);
        ReadDue(_ => null);

        Assert.That(Mobs().Select(m => m.GetProperty("id").GetInt32()), Is.EquivalentTo(new[] { 1, 2 }));
    }

    [Test]
    public void PetsNonAttackableCreaturesAndTheCharacterAreNotRecorded()
    {
        var pet = Mob(1);
        pet.CreateFlags2 = MobTracker.PetOwnerFlag | 0x2;
        var critter = Mob(2);
        critter.Behavior = 0x4;
        var self = Mob(3, "rexford");
        this._core.OnMobCreate(pet);
        this._core.OnMobCreate(critter);
        this._core.OnMobCreate(self);
        Advance(2);
        ReadDue(_ => null);

        Assert.That(Mobs(), Is.Empty);
    }

    [Test]
    public void UnknownBehaviorIsNotTakenAsNotAttackable()
    {
        var m = Mob(1);
        m.Behavior = null;
        m.CreateFlags2 = null;
        this._core.OnMobCreate(m);
        Advance(2);
        ReadDue(_ => null);

        Assert.That(Mobs(), Has.Count.EqualTo(1));
    }

    [Test]
    public void MobsOffStopsOnlyMobRecords()
    {
        this._settings.Mobs = false;
        this._core.OnMobCreate(Mob(1));
        this._core.OnCreate(new WorldObjectInfo { Id = 9, Wcid = 7, Name = "Overseer Oliver", Class = "Npc", At = new Pos(0x01A3027D, 1, 2, 3) });

        Assert.That(this._core.MobsEnabled, Is.False);
        Assert.That(this._core.MobsDue(), Is.Empty);
        Assert.That(this._lines.Count(l => l.Contains("\"sight\"")), Is.EqualTo(1));
    }

    [Test]
    public void TurningMobsOffWritesThoseWaiting()
    {
        this._core.OnMobCreate(Mob(1));
        this._settings.Mobs = false;
        this._core.ApplyMobs();

        Assert.That(Mobs(), Has.Count.EqualTo(1));
        Assert.That(Mobs()[0].TryGetProperty("still", out _), Is.False);
    }

    [Test]
    public void RecordingOffWritesThoseWaitingBeforeStop()
    {
        this._core.OnMobCreate(Mob(1));
        this._core.Stop();

        var types = this._lines.Select(l => JsonDocument.Parse(l).RootElement.GetProperty("type").GetString()).ToList();
        Assert.That(types.IndexOf("mob"), Is.LessThan(types.LastIndexOf("session")));
    }

    [Test]
    public void MobsNearDropsFarMonsters()
    {
        this._settings.MobsNear = 50;
        this._core.Sample(new Pos(0xA9B40021, 10, 10, 42));
        this._core.OnMobCreate(Mob(1, x: 30, y: 10));
        this._core.OnMobCreate(Mob(2, x: 150, y: 10));
        Advance(2);
        ReadDue(_ => null);

        Assert.That(Mobs().Select(m => m.GetProperty("id").GetInt32()), Is.EqualTo(new[] { 1 }));
    }

    [Test]
    public void PastThePendingCapMonstersAreWrittenAtOnceWithoutStill()
    {
        for (var i = 0; i < MobTracker.MaxPending + 5; i++)
            this._core.OnMobCreate(Mob(i));

        Assert.That(Mobs(), Has.Count.EqualTo(5));
        Assert.That(this._core.MobsPending, Is.EqualTo(MobTracker.MaxPending));
    }

    [Test]
    public void TheSeenSetIsCapped()
    {
        var written = new List<Dictionary<string, object>>();
        var tracker = new MobTracker(() => this._now, written.Add);
        for (var i = 0; i < MobTracker.MaxSeen + 10; i++)
        {
            tracker.OnCreate(Mob(i), this._now);
            tracker.OnRelease(i);
        }

        Assert.That(tracker.SeenCount, Is.EqualTo(MobTracker.MaxSeen));
        tracker.OnCreate(Mob(0), this._now);
        Assert.That(tracker.PendingCount, Is.EqualTo(1), "the oldest id was dropped, so it counts as new");
    }

    [Test]
    public void StatusCountsRecordsAndDistinctNames()
    {
        this._core.OnMobCreate(Mob(1));
        this._core.OnMobCreate(Mob(2));
        this._core.OnMobCreate(Mob(3, "Grievver Shredder"));
        Advance(2);
        ReadDue(_ => null);

        Assert.That(this._core.MobsWritten, Is.EqualTo(3));
        Assert.That(this._core.MobNames, Is.EqualTo(2));
        Assert.That(this._core.LastMobWriteUtc, Is.EqualTo(this._now));
        var status = new WorldRecStatus { Enabled = true, Mobs = true, MobRecords = 3, MobNames = 2 };
        Assert.That(status.MobsLine(), Is.EqualTo("mobs: on, 3 this session"));
        Assert.That(status.ToLines(), Has.Some.Contains("mobs: on, 3 this session"));
        Assert.That(status.ToDictionary()["mobs"], Is.InstanceOf<Dictionary<string, object>>());
    }

    [Test]
    public void SessionRecordsCarryTheRecorderVersionThatWritesMobs()
    {
        var start = JsonDocument.Parse(this._lines[0]).RootElement;
        Assert.That(start.GetProperty("recorder").GetString(), Is.EqualTo("1.1.0"));
    }

    [TestCase(0, 8.0 - 210 / 476.25)]
    [TestCase(210, 8.0)]
    [TestCase(210 + 476.25 * 8, 0.0)]
    [TestCase(210 + 476.25 * 8 + 7620 * 3 + 476.25 * 14.5, 14.5)]
    public void GameHourFromTicks(double ticks, double hour)
    {
        Assert.That(GameClock.HourOf(ticks), Is.EqualTo(hour).Within(1e-9));
    }

    [Test]
    public void GameHourRoundsDownToOneDecimal()
    {
        Assert.That(GameClock.Round(14.57), Is.EqualTo(14.5));
        Assert.That(GameClock.Round(15.999), Is.EqualTo(15.9));
    }

    [Test]
    public void SpeciesNames()
    {
        Assert.That(CreatureSpecies.Name(44), Is.EqualTo("Grievver"));
        Assert.That(CreatureSpecies.Name(0), Is.Null);
        Assert.That(CreatureSpecies.Name(500), Is.EqualTo("Species 500"));
    }
}
