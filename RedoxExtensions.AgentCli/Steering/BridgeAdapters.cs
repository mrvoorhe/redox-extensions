using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;

using RedoxExtensions.Nav;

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

/// <summary>Lists nearby objects through the bridge's <c>world</c> (the same request as <c>rectl world --class ... --near N</c>).</summary>
internal sealed class BridgeWorld : IWorldQuery
{
    private const int PageSize = 200;
    private const int MaxObjects = 600;
    private readonly BridgeClient _client;

    public BridgeWorld(BridgeClient client) => this._client = client;

    public IReadOnlyList<WorldObject> Query(IReadOnlyList<string> classes, double nearMeters)
    {
        var list = new List<WorldObject>();
        var offset = 0;
        while (true)
        {
            var response = this._client.Send("world", new Dictionary<string, JsonNode>
            {
                ["scope"] = "landscape",
                ["class"] = new JsonArray(classes.Select(c => (JsonNode)c).ToArray()),
                ["maxDistance"] = nearMeters.ToString(CultureInfo.InvariantCulture),
                ["offset"] = offset,
                ["limit"] = PageSize,
            });
            if (!Cli.IsOk(response))
                return null;
            var result = response["result"];
            foreach (var o in result?["objects"]?.AsArray() ?? new JsonArray())
            {
                var nav = o["nav"]?.AsArray();
                double ew, ns, z;
                if (nav is { Count: >= 2 })
                {
                    ew = nav[0].GetValue<double>();
                    ns = nav[1].GetValue<double>();
                    z = nav.Count > 2 ? nav[2].GetValue<double>() : double.NaN;
                }
                else if (o["ew"] != null && o["ns"] != null)
                {
                    ew = o["ew"].GetValue<double>();
                    ns = o["ns"].GetValue<double>();
                    z = double.NaN;
                }
                else
                {
                    continue;
                }

                list.Add(new WorldObject(o["name"]?.GetValue<string>() ?? "", o["class"]?.GetValue<string>() ?? "",
                    WorldPoint.FromNav(ew, ns, z), o["distance"]?.GetValue<double>() ?? 0,
                    o["id"] is JsonValue idv && idv.TryGetValue<long>(out var oid) && oid is >= 0 and <= uint.MaxValue ? (uint)oid : 0u));
            }

            if (result?["nextOffset"] is JsonValue next && list.Count < MaxObjects)
                offset = next.GetValue<int>();
            else
                return list;
        }
    }
}

/// <summary>Sends in-game commands through the bridge's <c>exec</c> (the same request as <c>rectl exec</c>).</summary>
internal sealed class BridgeCommands : IGameCommands
{
    private readonly BridgeClient _client;

    public BridgeCommands(BridgeClient client) => this._client = client;

    public bool Exec(string text) => Cli.IsOk(this._client.Send("exec", new Dictionary<string, JsonNode> { ["text"] = text }));
}
