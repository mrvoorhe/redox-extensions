using System.Collections.Generic;
using System.Text.Json.Nodes;

namespace RedoxExtensions.AgentCli;

/// <summary>Presses keys through the agent bridge.</summary>
internal sealed class BridgeKeys : IKeyPresser
{
    private readonly BridgeClient _client;

    public BridgeKeys(BridgeClient client) => this._client = client;

    public JsonObject Press(string key, int holdMs)
    {
        var response = this._client.Send("key", new Dictionary<string, JsonNode> { ["key"] = key, ["holdMs"] = holdMs });
        return Cli.IsOk(response) ? null : response;
    }

    public void Release(IEnumerable<string> keys) => Cli.ReleaseKeys(this._client, keys);
}

/// <summary>Reads the pose from the bridge's <c>state</c>.</summary>
internal sealed class BridgePoses : IPoseSource
{
    private readonly Cli _cli;
    private readonly BridgeClient _client;

    public BridgePoses(Cli cli, BridgeClient client)
    {
        this._cli = cli;
        this._client = client;
    }

    public bool TryRead(out Cli.Pose pose, out int exit) => this._cli.TryReadPose(this._client, out pose, out exit);
}

/// <summary>The real clock for <see cref="MeshWalker"/>.</summary>
internal sealed class RealWalkClock : IWalkClock
{
    private readonly System.Diagnostics.Stopwatch _clock;

    public RealWalkClock(System.Diagnostics.Stopwatch clock) => this._clock = clock;

    public long Now => this._clock.ElapsedMilliseconds;

    public void Sleep(int ms) => System.Threading.Thread.Sleep(ms);
}
