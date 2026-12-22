using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

using NUnit.Framework;

using RedoxExtensions.AgentBridge;
using RedoxExtensions.AgentCli;
using RedoxExtensions.Wrapper.AgentBridge;

namespace RedoxExtensions.Tests.AgentBridge;

/// <summary>
/// rectl travel against a real bridge server on loopback: the handler answers with the plugin's TravelQuery from a
/// made up character, and the Atlas is a small one on disk.
/// </summary>
[TestFixture]
public class TravelCliTests
{
    private const string Character = "Rexford";

    private string _root;
    private AgentBridgeServer _server;
    private FakeHost _host;
    private AgentHandlerRegistry _handlers;
    private IDictionary<string, object> _request;

    [SetUp]
    public void SetUp()
    {
        this._root = Path.Combine(Path.GetTempPath(), "rectl-travel-tests-" + Guid.NewGuid().ToString("N"));
        Write("navdata/navdata.id", "synthetic");
        Write("navdata/locations.json", """
            {"locations": [], "recalls": [
              {"spell": 5175, "name": "Recall Two", "cell": "00000001", "ns": -101.0, "ew": -101.0},
              {"spell": 2931, "name": "Recall One", "cell": "00000001", "ns": -101.0, "ew": -101.0}]}
            """);
        Write("overlay/ilt/atlas/teleports.observed.json", """
            {"schema":"redox-navoverlay/teleports/1","server":"ilt","ops":[
              {"op":"add","id":"g1","entry":{"kind":"gem","trigger":{"item":"Town Network Sending Gem"},"from":"anywhere",
               "to":{"cell":"00070145","x":70,"y":-80,"z":0},"perCharacter":false}},
              {"op":"add","id":"g2","entry":{"kind":"gem","name":"Wexley's Charm","trigger":{"item":"Valdor Token"},"from":"anywhere",
               "to":{"cell":"00070145","x":1,"y":2,"z":0},"perCharacter":false}},
              {"op":"add","id":"n1","entry":{"kind":"npc","trigger":{"npc":"Cobble"},
               "to":{"cell":"00070145","x":1,"y":2,"z":0},"perCharacter":false}}]}
            """);
    }

    [TearDown]
    public void TearDown()
    {
        this._server?.Dispose();
        this._server = null;
        Directory.Delete(this._root, true);
    }

    [Test]
    public void SendsTheAtlasIdsAndPrintsTheProfileOnAReadOnlyBridge()
    {
        this.StartBridge(AgentMode.ReadOnly, this.TravelHandler);

        var (exit, output, error) = this.Run("-c", Character, "travel");

        Assert.That(exit, Is.EqualTo(Cli.ExitOk), error);
        Assert.That(MiniJson.GetStringList(this._request, "spells"), Is.EqualTo(new[] { "2931", "5175" }));
        Assert.That(MiniJson.GetStringList(this._request, "gems"), Is.EqualTo(new[] { "Town Network Sending Gem", "Valdor Token" }));
        var profile = JsonNode.Parse(output).AsObject();
        Assert.That(profile.Select(p => p.Key), Is.EqualTo(new[] { "schema", "level", "pkStatus", "olthoi", "vitae", "spells", "gems" }));
        Assert.That(profile["schema"].GetValue<string>(), Is.EqualTo("redox-travel-profile/1"));
        Assert.That(profile["level"].GetValue<int>(), Is.EqualTo(275));
        Assert.That(profile["spells"].AsArray().Select(s => s.GetValue<int>()), Is.EqualTo(new[] { 2931 }));
        var gem = profile["gems"].AsArray().Single();
        Assert.That(gem["name"].GetValue<string>(), Is.EqualTo("Valdor Token"));
        Assert.That(gem.AsObject().ContainsKey("usedUp"), Is.True);
        Assert.That(gem["usedUp"], Is.Null);
        Assert.That(output, Does.Not.Contain(Character));
        Assert.That(this._host.Executed, Is.Empty, "reads only");
    }

    [Test]
    public void OutWritesTheProfileToAFile()
    {
        this.StartBridge(AgentMode.ReadOnly, this.TravelHandler);
        var path = Path.Combine(this._root, "profile.json");

        var (exit, output, error) = this.Run("-c", Character, "travel", "--out", path);

        Assert.That(exit, Is.EqualTo(Cli.ExitOk), error);
        Assert.That(JsonNode.Parse(output)["path"].GetValue<string>(), Is.EqualTo(path));
        Assert.That(JsonNode.Parse(File.ReadAllText(path))["level"].GetValue<int>(), Is.EqualTo(275));
    }

    [Test]
    public void AnOlderPluginGetsAClearMessage()
    {
        this.StartBridge(AgentMode.ReadOnly, null);

        var (exit, output, error) = this.Run("-c", Character, "travel");

        Assert.That(exit, Is.EqualTo(Cli.ExitFailed));
        Assert.That(output, Is.Empty);
        Assert.That(error, Does.Contain("doesn't know 'travel'").And.Contain("rectl dev"));
    }

    [Test]
    public void AHandlerErrorIsReported()
    {
        this.StartBridge(AgentMode.ReadOnly, _ => throw new InvalidOperationException("not logged in"));

        var (exit, _, error) = this.Run("-c", Character, "travel");

        Assert.That(exit, Is.EqualTo(Cli.ExitFailed));
        Assert.That(error, Does.Contain("not logged in"));
    }

    [Test]
    public void AnUnexpectedResultIsReported()
    {
        this.StartBridge(AgentMode.ReadOnly, _ => new Dictionary<string, object> { ["level"] = 1 });

        var (exit, _, error) = this.Run("-c", Character, "travel");

        Assert.That(exit, Is.EqualTo(Cli.ExitFailed));
        Assert.That(error, Does.Contain("Unexpected travel response"));
    }

    [Test]
    public void ABridgeThatIsOffRefuses()
    {
        this.StartBridge(AgentMode.Off, this.TravelHandler);

        var (exit, _, error) = this.Run("-c", Character, "travel");

        Assert.That(exit, Is.EqualTo(Cli.ExitUsage));
        Assert.That(error, Does.Contain("No client with agent bridge enabled"));
        Assert.That(this._request, Is.Null);
    }

    [Test]
    public void PositionalsAreAUsageError()
    {
        this.StartBridge(AgentMode.ReadOnly, this.TravelHandler);

        var (exit, _, error) = this.Run("-c", Character, "travel", "now");

        Assert.That(exit, Is.EqualTo(Cli.ExitUsage));
        Assert.That(error, Does.Contain("travel [--out <file>]"));
    }

    [Test]
    public void HelpListsTravel()
    {
        var (_, output, _) = this.Run("help");

        Assert.That(output, Does.Contain("travel [--out <file>]"));
    }

    private object TravelHandler(IDictionary<string, object> request)
    {
        this._request = request;
        var items = new[] { new TravelItem { Name = "Valdor Token" }, new TravelItem { Name = "Sword" } };
        return TravelQuery.Parse(request).Apply(275, 2, false, false, id => id == 2931, items);
    }

    private void Write(string relative, string text)
    {
        var path = Path.Combine(this._root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private void StartBridge(AgentMode mode, AgentRequestHandler travel)
    {
        const int pid = 100;
        var token = Guid.NewGuid().ToString("N");
        this._request = null;
        this._host = new FakeHost();
        this._handlers = new AgentHandlerRegistry();
        this._handlers.Register("state", _ => null);
        if (travel != null)
            this._handlers.Register("travel", travel);
        var processor = new AgentRequestProcessor(this._host, new AgentPolicy { Mode = mode }, new EventJournal(10), this._handlers, token);
        this._server = new AgentBridgeServer(processor.Process, null);
        this._server.Start();
        var discovery = Path.Combine(this._root, "discovery");
        Directory.CreateDirectory(discovery);
        AgentDiscovery.Write(discovery, pid, Character, "TestServer", this._server.Port, token, mode, DateTime.UtcNow);
    }

    private (int Exit, string Out, string Err) Run(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var all = args.Concat(new[]
        {
            "--dir", Path.Combine(this._root, "discovery"), "--navdata", Path.Combine(this._root, "navdata"),
            "--overlay", Path.Combine(this._root, "overlay"), "--server", "ilt", "--no-learned",
        }).ToArray();
        var exit = new Cli(output, error, _ => null, pid => pid == 100).Run(all);
        return (exit, output.ToString(), error.ToString());
    }

    private class FakeHost : IAgentBridgeHost
    {
        public List<string> Executed { get; } = new();

        public object InvokeOnGameThread(Func<object> func) => func();

        public void Exec(string commandText) => this.Executed.Add(commandText);

        public void Reload()
        {
        }

        public Dictionary<string, object> Describe() => new();
    }
}
