using System;
using System.IO;

using Newtonsoft.Json.Linq;
using NUnit.Framework;

using RedoxExtensions.WorldRecording;

namespace RedoxExtensions.Tests.WorldRecording;

[TestFixture]
public class WorldRecorderSettingsTests
{
    private string _dir;
    private string _path;

    [SetUp]
    public void SetUp()
    {
        this._dir = Path.Combine(Path.GetTempPath(), "worldrec-settings-" + Guid.NewGuid().ToString("N"));
        this._path = WorldRecorderSettings.PathFor(this._dir);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(this._dir))
            Directory.Delete(this._dir, true);
    }

    private void Write(string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(this._path));
        File.WriteAllText(this._path, text);
    }

    [Test]
    public void PathIsUnderWorldRecorder()
    {
        Assert.That(this._path, Is.EqualTo(Path.Combine(this._dir, "WorldRecorder", "Global.json")));
    }

    [Test]
    public void MissingFileMeansDefaultsWithRecordingOn()
    {
        var s = WorldRecorderSettings.Load(this._path);

        Assert.That(s.Enabled, Is.True);
        Assert.That(s.Classes, Is.EqualTo(new[] { "Npc", "Vendor", "Portal", "Lifestone", "Door" }));
        Assert.That(s.MiscNames, Is.EqualTo(new[] { "Bindstone", "Buffer" }));
        Assert.That(s.MonoRoot, Is.Null);
        Assert.That(s.Warning, Is.Null);
    }

    [Test]
    public void EveryKeyIsOptional()
    {
        this.Write("{\"observer\": {\"monoRoot\": \"X:\\\\mono\"}}");

        var s = WorldRecorderSettings.Load(this._path);

        Assert.That(s.Enabled, Is.True);
        Assert.That(s.Classes, Has.Count.EqualTo(5));
        Assert.That(s.MonoRoot, Is.EqualTo("X:\\mono"));
    }

    [Test]
    public void ReadsAllKeys()
    {
        this.Write("{\"enabled\": false, \"classes\": [\"Npc\"], \"miscNames\": [\"Gate\"], \"observer\": {\"monoRoot\": \"/m\"}}");

        var s = WorldRecorderSettings.Load(this._path);

        Assert.That(s.Enabled, Is.False);
        Assert.That(s.Classes, Is.EqualTo(new[] { "Npc" }));
        Assert.That(s.MiscNames, Is.EqualTo(new[] { "Gate" }));
        Assert.That(s.MonoRoot, Is.EqualTo("/m"));
    }

    [Test]
    public void CorruptFileGivesDefaultsAndAWarningWithoutThrowing()
    {
        this.Write("{ not json");

        WorldRecorderSettings s = null;
        Assert.DoesNotThrow(() => s = WorldRecorderSettings.Load(this._path));

        Assert.That(s.Enabled, Is.True);
        Assert.That(s.Warning, Is.Not.Null);
    }

    [Test]
    public void OffThenOnRewritesOnlyEnabledAndKeepsUnknownKeys()
    {
        this.Write("{\"classes\": [\"Npc\"], \"future\": {\"a\": [1, 2]}, \"observer\": {\"monoRoot\": \"/m\"}}");

        WorldRecorderSettings.SetEnabled(this._path, false);
        var off = JObject.Parse(File.ReadAllText(this._path));
        Assert.That((bool)off["enabled"], Is.False);
        Assert.That((string)off["observer"]["monoRoot"], Is.EqualTo("/m"));
        Assert.That(((JArray)off["future"]["a"]).Count, Is.EqualTo(2));
        Assert.That(WorldRecorderSettings.Load(this._path).Enabled, Is.False);

        WorldRecorderSettings.SetEnabled(this._path, true);
        Assert.That(WorldRecorderSettings.Load(this._path).Enabled, Is.True);
        Assert.That(WorldRecorderSettings.Load(this._path).Classes, Is.EqualTo(new[] { "Npc" }));
        Assert.That(File.Exists(this._path + ".tmp"), Is.False);
    }

    [Test]
    public void MobsDefaultsToOnWithNoDistanceLimit()
    {
        this.Write("{\"enabled\": true}");

        var settings = WorldRecorderSettings.Load(this._path);
        Assert.That(settings.Mobs, Is.True);
        Assert.That(settings.MobsNear, Is.EqualTo(0));
    }

    [Test]
    public void MobsAndMobsNearAreRead()
    {
        this.Write("{\"mobs\": false, \"mobsNear\": 80}");

        var settings = WorldRecorderSettings.Load(this._path);
        Assert.That(settings.Mobs, Is.False);
        Assert.That(settings.MobsNear, Is.EqualTo(80));
        Assert.That(settings.Enabled, Is.True);
    }

    [Test]
    public void SetMobsRewritesOnlyMobs()
    {
        this.Write("{\"enabled\": false, \"mobsNear\": 50, \"observer\": {\"monoRoot\": \"/m\"}}");

        WorldRecorderSettings.SetMobs(this._path, false);
        var json = JObject.Parse(File.ReadAllText(this._path));
        Assert.That((bool)json["mobs"], Is.False);
        Assert.That((bool)json["enabled"], Is.False);
        Assert.That((double)json["mobsNear"], Is.EqualTo(50));
        Assert.That((string)json["observer"]["monoRoot"], Is.EqualTo("/m"));

        WorldRecorderSettings.SetMobs(this._path, true);
        Assert.That(WorldRecorderSettings.Load(this._path).Mobs, Is.True);
        Assert.That(WorldRecorderSettings.Load(this._path).Enabled, Is.False);
    }

    [Test]
    public void SetEnabledCreatesTheFileAndFolder()
    {
        WorldRecorderSettings.SetEnabled(this._path, false);

        Assert.That(WorldRecorderSettings.Load(this._path).Enabled, Is.False);
    }

    [Test]
    public void SetEnabledOverACorruptFileReplacesIt()
    {
        this.Write("garbage");

        Assert.DoesNotThrow(() => WorldRecorderSettings.SetEnabled(this._path, true));
        Assert.That(WorldRecorderSettings.Load(this._path).Warning, Is.Null);
    }
}
