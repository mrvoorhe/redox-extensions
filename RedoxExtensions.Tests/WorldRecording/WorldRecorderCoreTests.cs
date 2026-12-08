using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

using NUnit.Framework;

using RedoxExtensions.WorldRecording;

namespace RedoxExtensions.Tests.WorldRecording;

[TestFixture]
public class WorldRecorderCoreTests
{
    private DateTime _now;
    private List<string> _lines;
    private List<bool> _starts;
    private WorldRecorderSettings _settings;
    private WorldRecorderCore _core;

    [SetUp]
    public void SetUp()
    {
        this._now = new DateTime(2026, 12, 1, 18, 0, 0, DateTimeKind.Utc);
        this._lines = new List<string>();
        this._starts = new List<bool>();
        this._settings = new WorldRecorderSettings();
        this._core = new WorldRecorderCore(() => this._now, () => this._settings, () => "Rexford", 4242, "TestServer", (line, start) =>
        {
            this._lines.Add(line);
            this._starts.Add(start);
        });
    }

    private List<JsonElement> Records(string type = null) =>
        this._lines.Select(l => JsonDocument.Parse(l).RootElement).Where(e => type == null || e.GetProperty("type").GetString() == type).ToList();

    private static WorldObjectInfo Npc(int id, string name = "Overseer Oliver", string cls = "Npc") =>
        new WorldObjectInfo { Id = id, Wcid = 7, Name = name, Class = cls, At = new Pos(0x01A3027D, 1, 2, 3), Heading = 90 };

    [Test]
    public void StartWritesASessionStartOnceAndTellsTheSink()
    {
        this._core.Start();
        this._core.Start();

        Assert.That(this._lines, Has.Count.EqualTo(1));
        Assert.That(this._starts, Is.EqualTo(new[] { true }));
        Assert.That(Records()[0].GetProperty("event").GetString(), Is.EqualTo("start"));
        Assert.That(Records()[0].GetProperty("pid").GetInt32(), Is.EqualTo(4242));
    }

    [Test]
    public void PluginLoadWhileLoggedInWritesStartThenLogin()
    {
        this._core.Start();
        this._core.Login();

        Assert.That(Records("session").Select(e => e.GetProperty("event").GetString()), Is.EqualTo(new[] { "start", "login" }));
        Assert.That(this._starts, Is.EqualTo(new[] { true, false }));
    }

    [Test]
    public void NothingIsRecordedWhileOff()
    {
        this._core.OnCreate(Npc(1));
        this._core.OnUse(Npc(1), false);
        this._core.OnCast(1, "Portal Recall", 0);
        this._core.OnPortalEnter(null);
        this._core.Sample(new Pos(0x01A3027D, 1, 2, 3));
        this._core.Login();

        Assert.That(this._lines, Is.Empty);
    }

    [Test]
    public void SightsAreFilteredAndCounted()
    {
        this._core.Start();
        this._core.OnCreate(Npc(1));
        this._core.OnCreate(Npc(1));
        this._core.OnCreate(Npc(2, "Rexford"));
        this._core.OnCreate(Npc(3, "Rexford Jr", "Player"));
        this._core.OnCreate(Npc(4, "Drudge", "Monster"));

        Assert.That(Records("sight"), Has.Count.EqualTo(1));
        Assert.That(this._core.SightingsWritten, Is.EqualTo(1));
    }

    [Test]
    public void UseOfAnInventoryItemIsUseItemAndOfAWorldObjectIsUse()
    {
        this._core.Start();
        this._core.OnUse(Npc(1, "Town Network Sending Gem", "Misc"), true);
        this._core.OnUse(Npc(2, "Shoushi Portal", "Portal"), false);
        this._core.OnUse(Npc(3, "Wexley", "Player"), false);

        Assert.That(Records().Skip(1).Select(e => e.GetProperty("type").GetString()), Is.EqualTo(new[] { "useItem", "use" }));
        Assert.That(Records("use")[0].GetProperty("at").GetProperty("cell").GetString(), Is.EqualTo("01A3027D"));
    }

    [Test]
    public void OnlyTeleportishSpellsAreRecorded()
    {
        this._core.Start();
        this._core.OnCast(1635, "Lifestone Recall", 0);
        this._core.OnCast(100, "Strength Self", 0);
        this._core.OnCast(101, "Summon Primary Portal", 5);
        this._core.OnCast(102, null, 0);

        Assert.That(Records("cast").Select(e => e.GetProperty("spellName").GetString()), Is.EqualTo(new[] { "Lifestone Recall", "Summon Primary Portal" }));
    }

    [Test]
    public void ATeleportProducesVisitAtEnterThenAPortalWithViaAndSettledLanding()
    {
        this._core.Start();
        this._core.Sample(new Pos(0xDA55001D, 80, 120, 20));
        this._now = this._now.AddSeconds(5);
        this._core.OnCast(1635, "Lifestone Recall", 0);
        this._now = this._now.AddSeconds(5);
        this._core.OnPortalEnter(new Pos(0xDA55001D, 80, 120, 20));
        Assert.That(this._core.InPortalSpace, Is.True);
        this._core.Sample(new Pos(0, 0, 0, 0));
        this._now = this._now.AddSeconds(4);
        this._core.OnPortalExit();
        this._now = this._now.AddSeconds(1);
        this._core.Sample(new Pos(0xDA550020, 90, 180, 20));
        this._now = this._now.AddSeconds(0.5);
        this._core.Sample(new Pos(0xDA550020, 90, 180, 20));

        var types = Records().Select(e => e.GetProperty("type").GetString()).ToList();
        Assert.That(types, Is.EqualTo(new[] { "session", "cast", "visit", "portal" }));
        var visit = Records("visit")[0];
        Assert.That(visit.GetProperty("leave").GetString(), Is.EqualTo(WorldRecordJson.Iso(this._now.AddSeconds(-5.5))));
        var portal = Records("portal")[0];
        Assert.That(portal.GetProperty("settled").GetBoolean(), Is.True);
        Assert.That(portal.GetProperty("via").GetProperty("spellName").GetString(), Is.EqualTo("Lifestone Recall"));
        Assert.That(portal.GetProperty("to").GetProperty("cell").GetString(), Is.EqualTo("DA550020"));
        Assert.That(this._core.TeleportsWritten, Is.EqualTo(1));
        Assert.That(this._core.VisitsStarted, Is.EqualTo(2));
    }

    [Test]
    public void FromFallsBackToTheLastSampleWhenTheEventHasNoPosition()
    {
        this._core.Start();
        this._core.Sample(new Pos(0xDA55001D, 80, 120, 20));
        this._core.OnPortalEnter(null);
        this._core.OnPortalExit();
        this._core.Sample(new Pos(0xDA550020, 1, 1, 1));
        this._now = this._now.AddSeconds(0.6);
        this._core.Sample(new Pos(0xDA550020, 1, 1, 1));

        Assert.That(Records("portal")[0].GetProperty("from").GetProperty("cell").GetString(), Is.EqualTo("DA55001D"));
    }

    [Test]
    public void TurningRecordingOffClosesTheVisitAndWritesStopThenOnWritesStart()
    {
        this._core.Start();
        this._core.Sample(new Pos(0xDA55001D, 80, 120, 20));
        this._core.ApplyEnabled(false);
        this._core.OnCreate(Npc(1));
        this._core.ApplyEnabled(true);

        Assert.That(Records().Select(e => e.GetProperty("type").GetString() == "session" ? e.GetProperty("event").GetString() : e.GetProperty("type").GetString()),
            Is.EqualTo(new[] { "start", "visit", "stop", "start" }));
        Assert.That(this._starts, Is.EqualTo(new[] { true, false, false, true }));
    }

    [Test]
    public void LogoutClosesTheVisit()
    {
        this._core.Start();
        this._core.Login();
        this._core.Sample(new Pos(0xDA55001D, 80, 120, 20));
        this._core.Logout();

        Assert.That(Records().Select(e => e.GetProperty("type").GetString()), Is.EqualTo(new[] { "session", "session", "visit", "session" }));
        Assert.That(Records("session").Select(e => e.GetProperty("event").GetString()), Is.EqualTo(new[] { "start", "login", "logout" }));
    }
}
