#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

using RedoxExtensions.Nav;

namespace RedoxExtensions.AgentCli;

/// <summary>The character's travel profile couldn't be read; the message is meant for the user.</summary>
internal sealed class TravelProfileException : Exception
{
    public TravelProfileException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// rectl travel: the character travel profile of the trip planner (Plan-TripPlanner §6).
/// </summary>
public partial class Cli
{
    internal const string TravelProfileSchema = "redox-travel-profile/1";

    private static readonly string[] TravelProfileFields = { "level", "pkStatus", "olthoi", "vitae", "spells", "gems" };

    private int Travel(BridgeInstance instance, Arguments parsed)
    {
        if (parsed.Positionals.Count > 0)
        {
            this._err.WriteLine("Usage: rectl -c <Char> travel [--out <file>]");
            return ExitUsage;
        }

        try
        {
            var atlas = this.NavLoadAtlas(parsed);
            using var client = Connect(instance, DefaultWaitTimeoutMs);
            var profile = ReadTravelProfile(client, atlas);

            if (parsed.Get("out") is not { } path)
            {
                this.WriteJson(profile);
                return ExitOk;
            }

            File.WriteAllText(path, profile.ToJsonString(PrettyJson) + "\n");
            this.WriteJson(new JsonObject { ["path"] = Path.GetFullPath(path) });
            return ExitOk;
        }
        catch (NavDataException e)
        {
            this._err.WriteLine(e.Message);
            return ExitNoData;
        }
        catch (Exception e) when (e is TravelProfileException or UnauthorizedAccessException)
        {
            this._err.WriteLine(e.Message);
            return ExitFailed;
        }
    }

    /// <summary>
    /// Asks the client for the profile, sending the recall spells and gem items the Atlas knows.  Throws
    /// <see cref="TravelProfileException"/> when the plugin refuses or is too old.
    /// </summary>
    internal static JsonObject ReadTravelProfile(BridgeClient client, NavAtlas atlas)
    {
        var spells = atlas.Recalls.Select(r => r.Spell).Where(s => s > 0).Distinct().OrderBy(s => s);
        var gems = atlas.Teleports
            .Where(t => t.Kind.Equals("gem", StringComparison.OrdinalIgnoreCase))
            .Select(GemItemName)
            .Where(n => n.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase);

        var response = client.Send("travel", new Dictionary<string, JsonNode>
        {
            ["spells"] = new JsonArray(spells.Select(s => (JsonNode)JsonValue.Create(s)).ToArray()),
            ["gems"] = new JsonArray(gems.Select(g => (JsonNode)JsonValue.Create(g)!).ToArray()),
        });

        if (!IsOk(response))
        {
            var error = response["error"]?.GetValue<string>() ?? response.ToJsonString();
            if (error.StartsWith("Unknown cmd 'travel'", StringComparison.Ordinal))
                error = "The plugin in this client doesn't know 'travel': it is older than this rectl, or unloaded.  " +
                        "Update it (rectl dev) and try again.\n" + error;
            throw new TravelProfileException(error);
        }

        if (response["result"] is not JsonObject result || TravelProfileFields.Any(f => !result.ContainsKey(f)))
            throw new TravelProfileException("Unexpected travel response: " + response.ToJsonString());

        var profile = new JsonObject { ["schema"] = TravelProfileSchema };
        foreach (var field in TravelProfileFields)
            profile[field] = result[field]?.DeepClone();
        return profile;
    }

    /// <summary>The item a gem teleport is used with (its trigger's item), which need not be the record's name.</summary>
    private static string GemItemName(MapTeleport teleport) =>
        teleport.Record["trigger"] is JsonObject trigger && trigger["item"] is JsonValue item && item.TryGetValue<string>(out var name)
            ? name
            : teleport.Name;
}
