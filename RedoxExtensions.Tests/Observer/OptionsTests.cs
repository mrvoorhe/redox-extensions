#nullable enable
using System;
using System.IO;
using NUnit.Framework;
using RedoxExtensions.Observer;

namespace RedoxExtensions.Tests.Observer;

[TestFixture]
public class OptionsTests
{
    private ObserverSandbox _sb = null!;
    private string _mono = "";

    [SetUp]
    public void SetUp()
    {
        _sb = new ObserverSandbox();
        _mono = Path.Combine(_sb.Root, "mono");
        Directory.CreateDirectory(Path.Combine(_mono, "navdata"));
        Directory.CreateDirectory(Path.Combine(_mono, "meta-tools"));
    }

    [TearDown]
    public void TearDown() => _sb.Dispose();

    private static string? NoEnv(string _) => null;

    private ObserverOptions Resolved(string[] args, Func<string, string?>? env = null)
    {
        var o = ObserverOptions.Parse(args);
        o.Resolve(env ?? NoEnv, Path.Combine(_sb.Root, "bin", "Observer"), _ => _mono);
        return o;
    }

    private void Local(string json) => File.WriteAllText(Path.Combine(_mono, "navdata", "local.json"), json);

    [Test]
    public void ParsesFlagsAndKnobs()
    {
        var o = ObserverOptions.Parse(new[]
        {
            "run", "--mutex-name", "Local\\X", "--idle-minutes", "0.02", "--client-process", "fakeclient",
            "--debounce-ms", "50", "--min-analysis-seconds", "12", "--poll-seconds", "0.5", "--spool", "s", "--db", "d",
            "--server", "srv",
        });
        Assert.That(o.MinAnalysisSeconds, Is.EqualTo(12).Within(1e-9));
        Assert.That(o.Command, Is.EqualTo("run"));
        Assert.That(o.MutexName, Is.EqualTo("Local\\X"));
        Assert.That(o.StopEventName, Is.EqualTo("Local\\X.Stop"));
        Assert.That(o.IdleMinutes, Is.EqualTo(0.02).Within(1e-9));
        Assert.That(o.ClientProcess, Is.EqualTo("fakeclient"));
        Assert.That(o.DebounceMs, Is.EqualTo(50));
        Assert.That(o.PollSeconds, Is.EqualTo(0.5).Within(1e-9));
        Assert.That(o.SpoolDir, Is.EqualTo("s"));
        Assert.That(o.DbPath, Is.EqualTo("d"));
        Assert.That(o.Server, Is.EqualTo("srv"));
    }

    [Test]
    public void DefaultsMatchTheContract()
    {
        var o = ObserverOptions.Parse(new[] { "status" });
        Assert.That(o.MutexName, Is.EqualTo("Global\\RedoxWorldObserver"));
        Assert.That(o.IdleMinutes, Is.EqualTo(15));
        Assert.That(o.ClientProcess, Is.EqualTo("acclient"));
        Assert.That(o.DebounceMs, Is.EqualTo(5000));
        Assert.That(o.MinAnalysisSeconds, Is.EqualTo(1800));
        Assert.That(o.TimeoutSeconds, Is.EqualTo(600));
        Assert.That(o.PollSeconds, Is.EqualTo(30));
    }

    [TestCase("--bogus")]
    [TestCase("--idle-minutes")]
    [TestCase("--idle-minutes abc")]
    [TestCase("--poll-seconds 0")]
    public void BadOptionsAreUsageErrors(string extra)
    {
        var args = ("run " + extra).Split(' ');
        Assert.Throws<UsageException>(() => ObserverOptions.Parse(args));
    }

    [Test]
    public void NoCommandIsAUsageError()
    {
        Assert.Throws<UsageException>(() => ObserverOptions.Parse(new[] { "--spool", "x" }));
    }

    [Test]
    public void DefaultsWithoutLocalJson()
    {
        var o = Resolved(new[] { "status" });
        Assert.That(o.MonoRoot, Is.EqualTo(_mono));
        Assert.That(o.Server, Is.EqualTo("ilt"));
        Assert.That(o.SpoolDir, Is.EqualTo(Path.GetFullPath(Path.Combine(_sb.Root, "bin", "WorldRecorder", "spool"))));
        Assert.That(o.DbPath, Is.EqualTo(Path.Combine(_mono, "navdata", "learned", "ilt", "observer.db")));
        Assert.That(o.AutoCommit, Is.True);
    }

    [Test]
    public void LocalJsonOverridesDefaults()
    {
        Local("{\"observerSpool\":\"L:/spool\",\"observerDb\":\"L:/db/o.db\",\"observerAutocommit\":false,\"server\":\"zzz\"}");
        var o = Resolved(new[] { "status" });
        Assert.That(o.SpoolDir, Is.EqualTo("L:/spool"));
        Assert.That(o.DbPath, Is.EqualTo("L:/db/o.db"));
        Assert.That(o.AutoCommit, Is.False);
        Assert.That(o.Server, Is.EqualTo("zzz"));
    }

    [Test]
    public void FlagsBeatLocalJson()
    {
        Local("{\"observerSpool\":\"L:/spool\",\"observerDb\":\"L:/db/o.db\",\"server\":\"zzz\"}");
        var o = Resolved(new[] { "status", "--spool", "F:/s", "--db", "F:/d.db", "--server", "flagsrv" });
        Assert.That(o.SpoolDir, Is.EqualTo("F:/s"));
        Assert.That(o.DbPath, Is.EqualTo("F:/d.db"));
        Assert.That(o.Server, Is.EqualTo("flagsrv"));
    }

    [Test]
    public void ServerFromEnvironmentBeatsLocalJsonAndDrivesTheDbPath()
    {
        Local("{\"server\":\"zzz\"}");
        var o = Resolved(new[] { "status" }, name => name == "REDOX_NAV_SERVER" ? "envsrv" : null);
        Assert.That(o.Server, Is.EqualTo("envsrv"));
        Assert.That(o.DbPath, Is.EqualTo(Path.Combine(_mono, "navdata", "learned", "envsrv", "observer.db")));
    }

    [Test]
    public void MonoRootFlagBeatsTheFinder()
    {
        var other = Path.Combine(_sb.Root, "other");
        var o = Resolved(new[] { "status", "--mono-root", other });
        Assert.That(o.MonoRoot, Is.EqualTo(other));
        Assert.That(o.DbPath, Is.EqualTo(Path.Combine(other, "navdata", "learned", "ilt", "observer.db")));
    }

    [Test]
    public void SetMonoRootKeepsOtherKeys()
    {
        var file = Path.Combine(_sb.Root, "WorldRecorder", "Global.json");
        Assert.That(ObserverCommands.SetMonoRoot(file, "X:\\path\\mono"), Is.EqualTo(0));
        Assert.That(File.ReadAllText(file), Does.Contain("monoRoot"));

        File.WriteAllText(file, "{\"enabled\":false,\"classes\":[\"Npc\"],\"observer\":{\"other\":1}}");
        Assert.That(ObserverCommands.SetMonoRoot(file, "Y:\\mono2"), Is.EqualTo(0));
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
        Assert.That((bool)json["enabled"]!, Is.False);
        Assert.That((string)json["classes"]![0]!, Is.EqualTo("Npc"));
        Assert.That((int)json["observer"]!["other"]!, Is.EqualTo(1));
        Assert.That((string)json["observer"]!["monoRoot"]!, Is.EqualTo("Y:\\mono2"));
    }
}
