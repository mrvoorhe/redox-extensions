using System.Text.Json;
using System.Text.Json.Nodes;
using RynthCore.Plugin.RynthNav;
using RynthNav.Routing;

namespace RedoxExtensions.Nav.Trips;

public sealed record CarriedGem(string Name, int Count, bool? UsedUp);

/// <summary>What the character can use (<c>redox-travel-profile/1</c>, Plan-TripPlanner §6).</summary>
public sealed class TripProfile
{
    public const string Schema = "redox-travel-profile/1";

    public static TripProfile Unknown { get; } = new();

    public int Level { get; init; }

    public uint PkStatus { get; init; }

    public bool Olthoi { get; init; }

    public bool? Vitae { get; init; }

    public IReadOnlySet<int> Spells { get; init; } = new HashSet<int>();

    public IReadOnlyList<CarriedGem> Gems { get; init; } = Array.Empty<CarriedGem>();

    /// <summary>False for <see cref="Unknown"/>: no profile was given.</summary>
    public bool Known { get; init; }

    public Traveller Traveller => new(Level, PkStatus, Olthoi, Vitae);

    public CarriedGem? Gem(string item)
    {
        var key = PlaceSearch.Key(item);
        return Gems.FirstOrDefault(g => g.Count > 0 && PlaceSearch.Key(g.Name) == key);
    }

    /// <summary>Whether taking the link may cost the item: what the item says, else what the overlay says, else yes.</summary>
    public bool UsesUp(TravelLink link) =>
        link.Kind == LinkKind.Gem && (Gem(link.Item!)?.UsedUp ?? !(link.Reusable ?? false));

    /// <exception cref="FormatException">Not a profile, with what is wrong.</exception>
    public static TripProfile Parse(string text)
    {
        JsonObject root;
        try
        {
            root = JsonNode.Parse(text) as JsonObject ?? throw new FormatException("profile: not a JSON object");
        }
        catch (JsonException e)
        {
            throw new FormatException("profile: " + e.Message);
        }

        if (NavOverlay.Str(root["schema"]) != Schema)
            throw new FormatException($"profile: \"schema\" must be \"{Schema}\"");
        try
        {
            return new TripProfile
            {
                Known = true,
                Level = (int)(NavOverlay.Num(root["level"]) ?? 0),
                PkStatus = (uint)(NavOverlay.Num(root["pkStatus"]) ?? 0),
                Olthoi = root["olthoi"]?.GetValue<bool>() ?? false,
                Vitae = root["vitae"]?.GetValue<bool>(),
                Spells = (root["spells"]?.AsArray() ?? new JsonArray()).Select(s => (int)s!.GetValue<double>()).ToHashSet(),
                Gems = (root["gems"]?.AsArray() ?? new JsonArray()).Select(g => new CarriedGem(
                    NavOverlay.Str(g!["name"]) ?? throw new FormatException("profile: a gem has no name"),
                    (int)(NavOverlay.Num(g["count"]) ?? 1), g["usedUp"]?.GetValue<bool>())).ToList(),
            };
        }
        catch (Exception e) when (e is InvalidOperationException)
        {
            throw new FormatException("profile: " + e.Message);
        }
    }
}

public sealed class TripRules
{
    public TripProfile Profile { get; init; } = TripProfile.Unknown;

    public bool AllowQuest { get; init; }

    /// <summary>Link ids or names.</summary>
    public IReadOnlyList<string> Avoid { get; init; } = Array.Empty<string>();

    public bool NoGems { get; init; }

    public bool NoRecalls { get; init; }

    public bool NoNpcs { get; init; }

    public bool NoTownNet { get; init; }

    public bool NoPortals { get; init; }

    /// <summary>Why this character, with these options, may not use the link; null when he may (§3.3).</summary>
    public string? Refusal(TravelLink link, IReadOnlySet<ushort> townNet)
    {
        if (link.Closed)
            return "closed";
        if (IsDestroyed(link))
            return "destroyed";
        if (link.Kind == LinkKind.Portal && NoPortals)
            return "--no-portals";
        if (link.Kind == LinkKind.Gem && NoGems)
            return "--no-gems";
        if (link.Kind == LinkKind.Recall && NoRecalls)
            return "--no-recalls";
        if (link.Kind == LinkKind.Npc && NoNpcs)
            return "--no-npcs";
        if (NoTownNet && link.Kind == LinkKind.Portal
            && (link.From is { } f && townNet.Contains(Cells.Landblock(f.Cell)) || townNet.Contains(Cells.Landblock(link.Land.Cell))))
            return "--no-townnet";
        if (Avoid.Any(a => a.Equals(link.Id, StringComparison.OrdinalIgnoreCase) || PlaceSearch.Key(a) == PlaceSearch.Key(link.Name)))
            return "--avoid";
        if (link.Quest && !AllowQuest)
            return "needs a quest (--allow-quest if you have it)";
        var rules = PortalRules.Refusal(link.MinLevel, link.MaxLevel,
            PortalRules.Unrestricted | (link.NoOlthoi ? PortalRules.NoOlthoi : 0), Profile.Traveller);
        if (rules.Length > 0)
            return rules;
        if (link.Kind == LinkKind.Recall && !Profile.Spells.Contains(link.SpellId ?? 0))
            return Profile.Known ? $"you don't know spell {link.SpellId}" : "no profile: which recalls you know isn't known";
        if (link.Kind == LinkKind.Gem && Profile.Gem(link.Item!) == null)
            return Profile.Known ? "you aren't carrying it" : "no profile: which gems you carry isn't known";
        return null;
    }

    public static bool IsDestroyed(TravelLink link) => Entrance.IsDestroyed(link.Name);
}
