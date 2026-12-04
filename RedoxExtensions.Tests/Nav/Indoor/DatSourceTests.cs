#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using NUnit.Framework;

using RedoxExtensions.Nav;
using RedoxExtensions.Nav.Indoor;

namespace RedoxExtensions.Tests.Nav.Indoor;

/// <summary>Where the dats come from (Plan-NavDataAcquisition §8.2): --ac, REDOX_AC_DATS, local.json acDatsDir, a
/// running client, &lt;mono-root&gt;/../ACDats/&lt;server&gt;, then well-known folders.  No real dats: a folder "holds
/// dats" when it is in the test's set.</summary>
[TestFixture]
[Category("Nav")]
public class DatSourceTests
{
    private string _root = "";
    private string _mono = "";
    private readonly HashSet<string> _holding = new(StringComparer.OrdinalIgnoreCase);

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "redox-datsource-" + Guid.NewGuid().ToString("N"));
        _mono = Path.Combine(_root, "mono");
        Directory.CreateDirectory(Path.Combine(_mono, "navdata"));
        _holding.Clear();
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }

    private string Dats(string name)
    {
        var dir = Path.Combine(_root, name);
        _holding.Add(dir);
        return dir;
    }

    private void LocalJson(string json) => File.WriteAllText(Path.Combine(_mono, "navdata", "local.json"), json);

    private DatLocation Resolve(Dictionary<string, string>? env = null, string? explicitDir = null, IEnumerable<string>? running = null,
        bool windows = false) =>
        DatSource.Resolve(
            new DatSourceOptions
            {
                Explicit = explicitDir, Windows = windows, MonoRoot = _mono, HoldsDats = _holding.Contains,
                RunningClients = () => running ?? Array.Empty<string>(),
            },
            k => env != null && env.TryGetValue(k, out var v) ? v : null);

    [Test]
    public void TheAcFlagWins()
    {
        var cli = Dats("cli");
        var env = Dats("env");
        var loc = Resolve(new() { ["REDOX_AC_DATS"] = env }, cli);
        Assert.That((loc.Dir, loc.Source), Is.EqualTo((cli, "cli")));
    }

    [Test]
    public void AnAcFlagToAFolderWithoutDatsIsAnError()
    {
        Assert.Throws<NavDataException>(() => Resolve(explicitDir: Path.Combine(_root, "nope")));
    }

    [Test]
    public void TheEnvironmentBeatsLocalJson()
    {
        var env = Dats("env");
        LocalJson($"{{\"acDatsDir\": {System.Text.Json.JsonSerializer.Serialize(Dats("local"))}}}");
        var loc = Resolve(new() { ["REDOX_AC_DATS"] = env });
        Assert.That((loc.Dir, loc.Source), Is.EqualTo((env, "env:REDOX_AC_DATS")));
    }

    [Test]
    public void AnEnvironmentFolderWithoutDatsIsSkippedWithANote()
    {
        var local = Dats("local");
        LocalJson($"{{\"acDatsDir\": {System.Text.Json.JsonSerializer.Serialize(local)}}}");
        var loc = Resolve(new() { ["REDOX_AC_DATS"] = Path.Combine(_root, "empty") });
        Assert.That((loc.Dir, loc.Source), Is.EqualTo((local, "local.json")));
        Assert.That(loc.Notes, Has.Some.Contains("REDOX_AC_DATS"));
    }

    [Test]
    public void ARunningClientsFolderIsUsedOnWindows()
    {
        var client = Dats("client");
        var loc = Resolve(running: new[] { Path.Combine(client, "acclient.exe") }, windows: true);
        Assert.That((loc.Dir, loc.Source), Is.EqualTo((client, "running-acclient")));
    }

    [Test]
    public void TheSiblingFolderIsPerServer()
    {
        var sibling = Path.GetFullPath(Path.Combine(_mono, "..", "ACDats", "myserver"));
        _holding.Add(sibling);
        Assert.That(Resolve(new() { ["REDOX_NAV_SERVER"] = "myserver" }).Dir, Is.EqualTo(sibling));
        Assert.That(Resolve().Found, Is.False, "the default server is ilt");
    }

    [Test]
    public void NothingFoundListsWhatWasTried()
    {
        LocalJson($"{{\"acDatsDir\": {System.Text.Json.JsonSerializer.Serialize(Path.Combine(_root, "gone"))}}}");
        var loc = Resolve(new() { ["REDOX_AC_DATS"] = Path.Combine(_root, "empty") });
        Assert.That(loc.Found, Is.False);
        Assert.That(loc.Tried.Select(t => t.Split(':')[0]), Is.SupersetOf(new[] { "env", "local.json", "default-sibling" }));
        Assert.Throws<NavDataException>(() => DatSource.Open(loc));
    }
}
