using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

using NUnit.Framework;

using RedoxExtensions.Nav;
using RedoxExtensions.Tests.TestUtilities;

namespace RedoxExtensions.Tests.Nav;

[TestFixture]
[Category("Nav")]
public class NavDataLocatorTests : TemporaryDirectoryPerTestTestSuite
{
    private string _mono;

    [SetUp]
    public void MakeMonoRoot()
    {
        _mono = Path.Combine(this.TestTemporaryDirectory, "mono");
        Directory.CreateDirectory(Path.Combine(_mono, "navdata"));
        Directory.CreateDirectory(Path.Combine(_mono, "meta-tools"));
    }

    private string Install(string name, string id = "aaaa", string mode = null)
    {
        var dir = Path.Combine(this.TestTemporaryDirectory, name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "navgraph.bin"), "x");
        if (id != null)
            File.WriteAllText(Path.Combine(dir, "navdata.id"), id + "\n");
        if (mode != null)
            File.WriteAllText(Path.Combine(dir, "redox-navdata.json"), $"{{\"mode\":\"{mode}\",\"landblocks\":[\"A9B4\"]}}");
        return dir;
    }

    private void WriteLocal(string text) => File.WriteAllText(Path.Combine(_mono, "navdata", "local.json"), text);

    private void WriteLock(string id) =>
        File.WriteAllText(Path.Combine(_mono, "navdata", "navdata.lock.json"), new JsonObject { ["navdata"] = new JsonObject { ["id"] = id } }.ToJsonString());

    private NavDataLocation Resolve(NavDataOptions options, Dictionary<string, string> env, out string why)
    {
        var withRoot = new NavDataOptions
        {
            NavDataDir = options.NavDataDir, OverlayDir = options.OverlayDir, Server = options.Server,
            UseLearned = options.UseLearned, StrictLock = options.StrictLock, Windows = options.Windows,
            MonoRoot = options.MonoRoot ?? _mono,
            DirExists = options.DirExists ?? (p => !UnderRynthCoreDefault(p) && Directory.Exists(p)),
            FileExists = options.FileExists ?? (p => !UnderRynthCoreDefault(p) && File.Exists(p)),
        };
        return NavDataLocator.Resolve(withRoot, name => env.TryGetValue(name, out var v) ? v : null, out why);
    }

    // A real RynthCore install on the test machine must not leak into the results.
    private static bool UnderRynthCoreDefault(string path) =>
        path.StartsWith("C:\\Games\\RynthCore", StringComparison.OrdinalIgnoreCase);

    private NavDataLocation Resolve(Dictionary<string, string> env = null) =>
        this.Resolve(new NavDataOptions(), env ?? new Dictionary<string, string>(), out _);

    [Test]
    public void CliFlagWinsOverEverything()
    {
        var cli = Install("cli");
        var env = Install("env");
        var location = this.Resolve(new NavDataOptions { NavDataDir = cli }, new() { ["REDOX_NAVDATA"] = env }, out _);
        Assert.That((location.Dir, location.Source), Is.EqualTo((cli, "cli")));
    }

    [Test]
    public void CliFlagToAMissingDirIsAnError()
    {
        Assert.Throws<NavDataException>(() => this.Resolve(new NavDataOptions { NavDataDir = Path.Combine(this.TestTemporaryDirectory, "nope") }, new(), out _));
    }

    [Test]
    public void RedoxEnvBeatsRynthNavEnv()
    {
        var a = Install("a");
        var b = Install("b");
        var location = this.Resolve(new() { ["REDOX_NAVDATA"] = a, ["RYNTHNAV_NAVDATA"] = b });
        Assert.That((location.Dir, location.Source), Is.EqualTo((a, "env:REDOX_NAVDATA")));
    }

    [Test]
    public void RynthNavEnvIsUsedWhenRedoxIsUnset()
    {
        var b = Install("b");
        var location = this.Resolve(new() { ["RYNTHNAV_NAVDATA"] = b });
        Assert.That((location.Dir, location.Source), Is.EqualTo((b, "env:RYNTHNAV_NAVDATA")));
    }

    [Test]
    public void RelativeEnvPathIsIgnoredWithANote()
    {
        var b = Install("b");
        var location = this.Resolve(new() { ["REDOX_NAVDATA"] = "relative/dir", ["RYNTHNAV_NAVDATA"] = b });
        Assert.That(location.Source, Is.EqualTo("env:RYNTHNAV_NAVDATA"));
        Assert.That(location.Warnings, Has.Some.Contains("not fully qualified"));
    }

    [Test]
    public void EnvPathThatDoesNotExistIsAnError()
    {
        Assert.Throws<NavDataException>(() => this.Resolve(new() { ["REDOX_NAVDATA"] = Path.Combine(this.TestTemporaryDirectory, "gone") }));
    }

    [Test]
    public void LocalJsonIsUsedWithCommentsTrailingCommasAndAnyKeyCase()
    {
        var dir = Install("local");
        this.WriteLocal($"// per machine\n{{ \"NavDataDir\": {JsonValue.Create(dir).ToJsonString()}, }}");
        var location = this.Resolve();
        Assert.That((location.Dir, location.Source), Is.EqualTo((dir, "local.json")));
    }

    [Test]
    public void EnvBeatsLocalJson()
    {
        var local = Install("local");
        var env = Install("env");
        this.WriteLocal($"{{\"navDataDir\": {JsonValue.Create(local).ToJsonString()}}}");
        Assert.That(this.Resolve(new() { ["REDOX_NAVDATA"] = env }).Source, Is.EqualTo("env:REDOX_NAVDATA"));
    }

    [Test]
    public void LocalJsonRelativePathIsIgnored()
    {
        this.WriteLocal("{\"navDataDir\": \"relative\"}");
        var location = this.Resolve();
        Assert.That(location.Source, Is.EqualTo("default-sibling"));
        Assert.That(location.Warnings, Has.Some.Contains("local.json is not fully qualified"));
    }

    [Test]
    public void InvalidLocalJsonIsIgnoredWithAWarning()
    {
        this.WriteLocal("{\"navDataDir\": \"C:\\Games\\RynthNavData\"}");
        var location = this.Resolve();
        Assert.That(location.Source, Is.EqualTo("default-sibling"));
        Assert.That(location.Warnings, Has.Some.Contains("local.json is not valid JSON"));
    }

    [Test]
    public void SiblingDefaultIsProbed()
    {
        var sibling = Path.GetFullPath(Path.Combine(_mono, "..", "RynthNavData", "NavData"));
        Directory.CreateDirectory(sibling);
        Assert.That(this.Resolve().State, Is.EqualTo(NavDataState.NotInstalled));
        File.WriteAllText(Path.Combine(sibling, "navgraph.bin"), "x");
        var location = this.Resolve();
        Assert.That((location.Dir, location.Source, location.State), Is.EqualTo((sibling, "default-sibling", NavDataState.Ok)));
    }

    [Test]
    public void MissingSiblingIsNotInstalledWithAHint()
    {
        var location = this.Resolve(new NavDataOptions(), new(), out var why);
        Assert.That(location.State, Is.EqualTo(NavDataState.NotInstalled));
        Assert.That(location.Warnings, Has.Some.Contains("navdata.py install"));
        Assert.That(why, Does.Contain("REDOX_NAVDATA not set").And.Contain("missing"));
    }

    [Test]
    public void WindowsUsesRynthNavJsonThenTheDefaultFolder()
    {
        var appData = Path.Combine(this.TestTemporaryDirectory, "appdata");
        Directory.CreateDirectory(Path.Combine(appData, "RynthCore"));
        var configured = "D:\\Rynth\\NavData";
        File.WriteAllText(Path.Combine(appData, "RynthCore", "rynthnav.json"), "{ /* c */ \"NavDataDir\": \"D:\\\\Rynth\\\\NavData\" }");
        var dirs = new HashSet<string> { configured, "C:\\Games\\RynthCore\\NavData" };
        var files = new HashSet<string> { Path.Combine(configured, "navgraph.bin"), Path.Combine("C:\\Games\\RynthCore\\NavData", "navgraph.bin") };
        var options = new NavDataOptions
        {
            Windows = true,
            DirExists = p => dirs.Contains(p) || (!UnderRynthCoreDefault(p) && Directory.Exists(p)),
            FileExists = p => files.Contains(p) || (!UnderRynthCoreDefault(p) && File.Exists(p)),
        };
        var env = new Dictionary<string, string> { ["APPDATA"] = appData };

        Assert.That(this.Resolve(options, env, out _).Source, Is.EqualTo("rynthnav.json"));

        files.Remove(Path.Combine(configured, "navgraph.bin"));
        var fallback = this.Resolve(options, env, out _);
        Assert.That((fallback.Dir, fallback.Source), Is.EqualTo(("C:\\Games\\RynthCore\\NavData", "default-rynthcore")));
    }

    [Test]
    public void NonWindowsIgnoresRynthNavJson()
    {
        var appData = Path.Combine(this.TestTemporaryDirectory, "appdata");
        Directory.CreateDirectory(Path.Combine(appData, "RynthCore"));
        File.WriteAllText(Path.Combine(appData, "RynthCore", "rynthnav.json"), "{\"navDataDir\": \"/x\"}");
        var location = this.Resolve(new NavDataOptions { Windows = false }, new() { ["APPDATA"] = appData }, out _);
        Assert.That(location.Source, Is.EqualTo("default-sibling"));
    }

    [Test]
    public void ServerAndOverlayAndLayersFollowTheirOrders()
    {
        var overlayFromLocal = Path.Combine(this.TestTemporaryDirectory, "ov-local");
        var overlayFromEnv = Path.Combine(this.TestTemporaryDirectory, "ov-env");
        this.WriteLocal($"{{\"server\": \"local-srv\", \"overlayDir\": {JsonValue.Create(overlayFromLocal).ToJsonString()}, \"useLearned\": false}}");

        var fromLocal = this.Resolve();
        Assert.That((fromLocal.Server, fromLocal.OverlayDir), Is.EqualTo(("local-srv", overlayFromLocal)));
        Assert.That(fromLocal.Layers.Select(l => l.Name), Is.EqualTo(new[] { "common", "local-srv" }));

        var env = new Dictionary<string, string> { ["REDOX_NAV_SERVER"] = "env-srv", ["REDOX_NAVOVERLAY"] = overlayFromEnv };
        var fromEnv = this.Resolve(env);
        Assert.That((fromEnv.Server, fromEnv.OverlayDir), Is.EqualTo(("env-srv", overlayFromEnv)));

        var fromCli = this.Resolve(new NavDataOptions { Server = "cli-srv", OverlayDir = "/cli/overlay" }, env, out _);
        Assert.That((fromCli.Server, fromCli.OverlayDir), Is.EqualTo(("cli-srv", "/cli/overlay")));
    }

    [Test]
    public void DefaultServerIsIltAndLearnedIsOnUnlessTurnedOff()
    {
        Directory.CreateDirectory(Path.Combine(_mono, "navdata", "overlay"));
        var on = this.Resolve();
        Assert.That(on.Server, Is.EqualTo("ilt"));
        Assert.That(on.OverlayDir, Is.EqualTo(Path.Combine(_mono, "navdata", "overlay")));
        Assert.That(on.Layers.Select(l => l.Name), Is.EqualTo(new[] { "common", "ilt", "learned" }));

        var off = this.Resolve(new NavDataOptions { UseLearned = false }, new(), out _);
        Assert.That(off.Layers.Select(l => l.Name), Is.EqualTo(new[] { "common", "ilt" }));
    }

    [Test]
    public void MissingOverlayDirWarns()
    {
        Assert.That(this.Resolve().Warnings, Has.Some.Contains("no overlay dir"));
    }

    [Test]
    public void LockMismatchWarnsAndStrictThrows()
    {
        var dir = Install("set", "aaaa");
        this.WriteLock("bbbb");
        var env = new Dictionary<string, string> { ["REDOX_NAVDATA"] = dir };

        var location = this.Resolve(env);
        Assert.That(location.State, Is.EqualTo(NavDataState.IdMismatch));
        Assert.That((location.NavDataId, location.LockId), Is.EqualTo(("aaaa", "bbbb")));

        Assert.Throws<NavDataException>(() => this.Resolve(new NavDataOptions { StrictLock = true }, env, out _));
        env["REDOX_NAVDATA_STRICT"] = "1";
        Assert.Throws<NavDataException>(() => this.Resolve(env));
    }

    [Test]
    public void MatchingLockIsOk()
    {
        var dir = Install("set", "aaaa");
        this.WriteLock("aaaa");
        Assert.That(this.Resolve(new() { ["REDOX_NAVDATA"] = dir }).State, Is.EqualTo(NavDataState.Ok));
    }

    [Test]
    public void SubsetModeComesFromTheProvenanceFile()
    {
        var dir = Install("sub", "aaaa", "subset");
        var location = this.Resolve(new() { ["REDOX_NAVDATA"] = dir });
        Assert.That((location.State, location.Mode), Is.EqualTo((NavDataState.Subset, "subset")));
        Assert.That(location.Landblocks, Is.EqualTo(new[] { "A9B4" }));
    }

    [Test]
    public void ADirWithoutAnyNavDataFileIsNotInstalled()
    {
        var empty = Path.Combine(this.TestTemporaryDirectory, "empty");
        Directory.CreateDirectory(empty);
        Assert.That(this.Resolve(new() { ["REDOX_NAVDATA"] = empty }).State, Is.EqualTo(NavDataState.NotInstalled));
    }

    [Test]
    public void WhereJsonHasTheSharedShape()
    {
        var dir = Install("set", "aaaa");
        var json = this.Resolve(new() { ["REDOX_NAVDATA"] = dir }).ToJson();
        Assert.That(json.Select(p => p.Key), Is.EqualTo(new[]
        {
            "navDataDir", "source", "navDataId", "lockId", "state", "mode", "server", "overlayDir", "layers", "overlayCounts", "warnings",
        }));
        Assert.That((string)json["state"], Is.EqualTo("ok"));
        Assert.That(json["layers"].AsArray().Select(n => (string)n), Is.EqualTo(new[] { "base", "common", "ilt", "learned" }));
        Assert.That(json["overlayCounts"].AsObject().Select(p => p.Key), Is.EqualTo(new[] { "avoid", "links", "locations", "portals", "recalls", "townnet", "teleports" }));
    }
}
