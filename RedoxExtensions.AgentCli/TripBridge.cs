#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using RedoxExtensions.Nav;
using RedoxExtensions.Nav.Trips;

namespace RedoxExtensions.AgentCli;

public partial class Cli
{
    /// <summary><see cref="ITripGame"/> over one bridge connection.</summary>
    private sealed class TripBridge : ITripGame
    {
        private const int EventsPage = 2000;

        private readonly Cli _cli;
        private readonly BridgeClient _client;
        private readonly Func<TripProfile> _profile;
        private readonly NavAtlas _atlas;

        public TripBridge(Cli cli, BridgeClient client, NavAtlas atlas, Func<TripProfile> profile)
        {
            this._atlas = atlas;
            this._cli = cli;
            this._client = client;
            this._profile = profile;
        }

        public int? Health { get; private set; }

        private JsonNode Result(string cmd, IDictionary<string, JsonNode>? fields = null)
        {
            var response = this._client.Send(cmd, fields);
            if (!IsOk(response) || response["result"] is not { } result)
                throw new IOException(response["error"]?.GetValue<string>() ?? $"{cmd} failed");
            return result;
        }

        public string Mode() => this.Result("ping")["mode"]?.GetValue<string>() ?? "unknown";

        public long LatestSeq() => this.Result("ping")["seq"]?.GetValue<long>() ?? throw new IOException("ping gave no seq");

        public bool TryRead(out Pose pose, out int exit)
        {
            var read = this._cli.TryReadPose(this._client, out pose, out exit, out var health);
            this.Health = health;
            return read;
        }

        public bool Exec(string text) => IsOk(this._client.Send("exec", new Dictionary<string, JsonNode> { ["text"] = text }));

        public IReadOnlyList<string> Lines(long since, out long next)
        {
            var lines = new List<string>();
            next = since;
            while (true)
            {
                var result = this.Result("events", new Dictionary<string, JsonNode>
                {
                    ["since"] = next, ["max"] = EventsPage, ["kinds"] = new JsonArray("chat", "plugin"),
                });
                var page = result["events"]?.AsArray() ?? new JsonArray();
                lines.AddRange(page.Select(e => e?["text"]?.GetValue<string>() ?? ""));
                next = result["next"]?.GetValue<long>() ?? next;
                if (page.Count < EventsPage)
                    return lines;
            }
        }

        public TripProfile Profile() => this._profile();

        public bool? Vitae()
        {
            try
            {
                return TripProfile.Parse(ReadTravelProfile(this._client, this._atlas).ToJsonString()).Vitae;
            }
            catch (Exception e) when (e is TravelProfileException or FormatException)
            {
                return null;
            }
        }

        public string? CarriedItem(string name)
        {
            var items = this._cli.FindInventory(this._client, "^" + Regex.Escape(name) + "$", out var error);
            if (items == null)
                throw new IOException(error?["error"]?.GetValue<string>() ?? "inventory failed");
            return items.Count > 0 ? items[0]["name"]?.GetValue<string>() : null;
        }
    }
}
