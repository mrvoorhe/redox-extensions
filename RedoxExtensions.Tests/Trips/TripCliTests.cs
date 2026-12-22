#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

using NUnit.Framework;

using RedoxExtensions.AgentCli;
using RedoxExtensions.Tests.Nav;
using RedoxExtensions.Wrapper.AgentBridge;

namespace RedoxExtensions.Tests.Trips;

/// <summary>rectl go trip against a real bridge server on loopback, on a baked square with an empty Atlas.</summary>
[TestFixture]
[Category("Nav")]
public class TripCliTests
{
    private const string Character = "Rexford";

    /// <summary>World (50, 50) and (100, 100) as <c>ew,ns</c>.</summary>
    private const string Here = "-101.74167,-101.74167";

    private const string There = "-101.53333,-101.53333";

    private SyntheticWorld _world = null!;
    private string _root = null!;
    private AgentBridgeServer? _server;
    private FakeHost _host = null!;
    private int _keys;

    [SetUp]
    public void SetUp()
    {
        this._world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 180, 192));
        File.WriteAllText(Path.Combine(this._world.Dir, "navdata.id"), "synthetic");
        File.WriteAllText(Path.Combine(this._world.Dir, "locations.json"), "{\"locations\": []}");
        this._root = Path.Combine(Path.GetTempPath(), "rectl-trip-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(this._root);
        File.WriteAllText(Path.Combine(this._root, "keys.keymap"),
            "MovementCommands\n[\n" + string.Concat(new[] { ("Forward", "W"), ("TurnLeft", "A"), ("TurnRight", "D") }
                .Select(k => $"  Movement{k.Item1} [ \"\" [ 0 DIK_{k.Item2} ] ]\n")) + "]\n");
        this._keys = 0;
    }

    [TearDown]
    public void TearDown()
    {
        this._server?.Dispose();
        this._server = null;
        this._world.Dispose();
        Directory.Delete(this._root, true);
    }

    [Test]
    public void PlanOnlyPrintsThePlanAndSendsNothing()
    {
        this.StartBridge(AgentMode.ReadOnly);

        var (exit, output, error) = this.Run("go", "trip", There, "--plan-only");

        Assert.That(exit, Is.EqualTo(Cli.ExitOk), error);
        var json = JsonNode.Parse(output)!;
        Assert.That(json["schema"]!.GetValue<string>(), Is.EqualTo("redox-trip/1"));
        Assert.That(json["steps"]!.AsArray().Single()!["kind"]!.GetValue<string>(), Is.EqualTo("walk"));
        Assert.That(this._host.Executed, Is.Empty, "no command");
        Assert.That(this._keys, Is.Zero, "no key");
    }

    [Test]
    public void DrivingToWhereHeStandsArrivesAndPrintsTheRun()
    {
        this.StartBridge(AgentMode.ReadWrite);

        var (exit, output, error) = this.Run("go", "trip", Here, "--stop-vt");

        Assert.That(exit, Is.EqualTo(Cli.ExitOk), output + error);
        var json = JsonNode.Parse(output)!;
        Assert.That(json["schema"]!.GetValue<string>(), Is.EqualTo("redox-trip-run/1"));
        Assert.That(json["outcome"]!.GetValue<string>(), Is.EqualTo("arrived"));
        Assert.That(this._host.Executed, Is.EqualTo(new[] { "/ub mexec isportaling[]", "/vt stop" }));
        Assert.That(error, Does.Contain("trip: arrived"));
    }

    [Test]
    public void AReadOnlyBridgeRefusesTheDrive()
    {
        this.StartBridge(AgentMode.ReadOnly);

        var (exit, output, error) = this.Run("go", "trip", There);

        Assert.That(exit, Is.EqualTo(Cli.ExitFailed), error);
        Assert.That(JsonNode.Parse(output)!["outcome"]!.GetValue<string>(), Is.EqualTo("refused"));
        Assert.That(this._host.Executed, Is.Empty);
    }

    [Test]
    public void TripWithoutADestinationIsAUsageError()
    {
        this.StartBridge(AgentMode.ReadWrite);

        var (exit, _, error) = this.Run("go", "trip");

        Assert.That(exit, Is.EqualTo(Cli.ExitUsage));
        Assert.That(error, Does.Contain("go trip <to>"));
    }

    [Test]
    public void HelpListsGoTrip()
    {
        var (_, output, _) = this.Run("help");

        Assert.That(output, Does.Contain("go trip <to>"));
    }

    private void StartBridge(AgentMode mode)
    {
        const int pid = 100;
        var token = Guid.NewGuid().ToString("N");
        var journal = new EventJournal(100);
        this._host = new FakeHost(journal);
        var handlers = new AgentHandlerRegistry();
        handlers.Register("state", _ => new Dictionary<string, object>
        {
            ["location"] = new Dictionary<string, object> { ["landcell"] = 0x00000013, ["x"] = 50.0, ["y"] = 50.0, ["z"] = 0.0, ["heading"] = 45.0 },
            ["vitals"] = new Dictionary<string, object> { ["health"] = 100 },
        });
        handlers.Register("travel", _ => new Dictionary<string, object?>
        {
            ["level"] = 275, ["pkStatus"] = 2, ["olthoi"] = false, ["vitae"] = false,
            ["spells"] = new List<object>(), ["gems"] = new List<object>(),
        });
        handlers.Register("key", _ =>
        {
            this._keys++;
            return new Dictionary<string, object>();
        });
        var processor = new AgentRequestProcessor(this._host, new AgentPolicy { Mode = mode }, journal, handlers, token);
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
        var all = new[] { "-c", Character }.Concat(args).Concat(new[]
        {
            "--dir", Path.Combine(this._root, "discovery"), "--navdata", this._world.Dir, "--server", "ilt", "--no-learned",
            "--overlay", Path.Combine(this._root, "overlay"), "--keymap", Path.Combine(this._root, "keys.keymap"),
        }).ToArray();
        var exit = new Cli(output, error, _ => null, pid => pid == 100).Run(all);
        return (exit, output.ToString(), error.ToString());
    }

    private sealed class FakeHost : IAgentBridgeHost
    {
        private readonly EventJournal _journal;

        public FakeHost(EventJournal journal) => this._journal = journal;

        public List<string> Executed { get; } = new();

        public object InvokeOnGameThread(Func<object> func) => func();

        public void Exec(string commandText)
        {
            this.Executed.Add(commandText);
            this._journal.Publish(EventJournal.KindPlugin,
                commandText == "/vt stop" ? "[VTank] Macro stopped." : "[UB] Result: [number] 0");
        }

        public void Reload()
        {
        }

        public Dictionary<string, object> Describe() => new();
    }
}
