using System;
using System.Collections.Generic;
using System.Linq;

namespace RedoxExtensions.AgentBridge;

/// <summary>One inventory item as the 'travel' request sees it.  Plain data so it can be tested without Decal.</summary>
internal sealed class TravelItem
{
    public string Name { get; set; }
    public int StackCount { get; set; }
    public bool HasIdData { get; set; }

    /// <summary>PropertyBool 63 (UnlimitedUse), or null when the client has no value for it.</summary>
    public bool? UnlimitedUses { get; set; }

    /// <summary>PropertyInt 92 (uses remaining), or null when the client has no value for it.</summary>
    public int? UsesRemaining { get; set; }

    /// <summary>The most a stack of it holds; more than 1 = it is used up one at a time.  0 when not known.</summary>
    public int StackMax { get; set; }
}

/// <summary>
/// Parameters of a 'travel' request and everything about its answer that doesn't need the game: what the character
/// travel profile of the trip planner is made from.
/// </summary>
internal sealed class TravelQuery
{
    // PlayerKillerStatus values (PropertyInt 134): NPK, PK, free PK, PK lite.
    private const int StatusNpk = 0x02;
    private const int StatusPk = 0x04;
    private const int StatusFree = 0x20;
    private const int StatusPkLite = 0x40;

    // Object description flags (WorldObject.Behavior).
    private const uint BfPlayer = 0x8;
    private const uint BfPlayerKiller = 0x20;
    private const uint BfFreePk = 0x200000;
    private const uint BfPkLite = 0x2000000;

    // HeritageGroup: 1-11 are the other heritages, 12 Olthoi, 13 OlthoiAcid.
    private const int HeritageOlthoi = 12;
    private const int HeritageOlthoiAcid = 13;

    /// <summary>Starts of the other heritages' names, however CharacterFilter.Race spells the rest.</summary>
    private static readonly string[] OtherRaces =
    {
        "Aluvian", "Gharu", "Sho", "Viamontian", "Shadow", "Umbra", "Penumbra", "Gear", "Tumerok", "Lugian", "Empyrean", "Undead",
    };

    public List<int> Spells { get; } = new();

    public HashSet<string> Gems { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Throws <see cref="ArgumentException"/> with a message meant for the caller.</summary>
    public static TravelQuery Parse(IDictionary<string, object> request)
    {
        var query = new TravelQuery();

        foreach (var spell in ListOf(request, "spells"))
        {
            // MiniJson numbers are doubles.
            if (spell is not double id || id < 1 || id > int.MaxValue || id != Math.Floor(id))
                throw new ArgumentException($"spells must be a list of spell ids, not '{spell}'");
            if (!query.Spells.Contains((int)id))
                query.Spells.Add((int)id);
        }

        foreach (var gem in ListOf(request, "gems"))
        {
            if (gem is not string name)
                throw new ArgumentException($"gems must be a list of item names, not '{gem}'");
            if (name.Length > 0)
                query.Gems.Add(name);
        }

        return query;
    }

    /// <summary>What the route recorder takes for a portal gem: an inventory item whose name ends in "Gem".</summary>
    public static bool IsPortalGemName(string name) => name != null && name.EndsWith("Gem", StringComparison.OrdinalIgnoreCase);

    public bool Wants(string itemName) => itemName != null && (this.Gems.Contains(itemName) || IsPortalGemName(itemName));

    /// <summary>
    /// The character's PK status, 0 when not known.  <paramref name="property"/> is PropertyInt 134; Decal doesn't
    /// always have it, so the description flags of the character's own object are the fallback.
    /// </summary>
    public static int PkStatus(int property, int? behavior)
    {
        if (property is StatusNpk or StatusPk or StatusFree or StatusPkLite)
            return property;

        var flags = unchecked((uint)(behavior ?? 0));
        if ((flags & BfPlayer) == 0)
            return 0;
        if ((flags & BfPkLite) != 0)
            return StatusPkLite;
        if ((flags & BfPlayerKiller) != 0)
            return StatusPk;
        return (flags & BfFreePk) != 0 ? StatusFree : StatusNpk;
    }

    /// <summary>Null when neither the race name nor the heritage (PropertyInt 188) says.</summary>
    public static bool? Olthoi(string race, int heritage)
    {
        if (heritage is HeritageOlthoi or HeritageOlthoiAcid || race?.IndexOf("Olthoi", StringComparison.OrdinalIgnoreCase) >= 0)
            return true;
        if (heritage >= 1 && heritage < HeritageOlthoi)
            return false;
        return race != null && OtherRaces.Any(r => race.StartsWith(r, StringComparison.OrdinalIgnoreCase)) ? false : null;
    }

    /// <summary>
    /// CharacterFilter.Vitae as a yes or no.  Between 0 and 100 means weakened whether it counts the penalty (0 =
    /// none) or what is left (100 = none); which of the two it is hasn't been checked in game.
    /// </summary>
    public static bool Vitae(int vitae) => vitae > 0 && vitae < 100;

    /// <summary>
    /// Whether using the item consumes it, or uses up one of its charges.  Read the way the client's examine window
    /// words it: UnlimitedUse means unlimited, else a uses remaining number counts down.  A stackable item has
    /// neither and is consumed one at a time (checked in game).  Null when the item isn't identified or has none of these.
    /// </summary>
    public static bool? UsedUp(TravelItem item)
    {
        if (item.HasIdData && item.UnlimitedUses.HasValue)
            return !item.UnlimitedUses.Value;
        if (item.HasIdData && item.UsesRemaining.HasValue)
            return true;
        return item.StackMax > 1 ? true : null;
    }

    /// <summary>
    /// The response.  <paramref name="inventory"/> is filtered to the wanted items and grouped by name; usedUp is
    /// null when the items of one name don't agree.
    /// </summary>
    public Dictionary<string, object> Apply(int level, int pkStatus, bool? olthoi, bool vitae,
        Func<int, bool> isSpellKnown, IEnumerable<TravelItem> inventory)
    {
        var gems = inventory
            .Where(item => this.Wants(item.Name))
            .GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                // Items of one name are the same kind, so one identified item speaks for those that aren't.
                var verdicts = group.Select(UsedUp).Where(v => v.HasValue).Distinct().ToList();
                return (object)new Dictionary<string, object>
                {
                    ["name"] = group.First().Name,
                    ["count"] = group.Sum(item => Math.Max(item.StackCount, 1)),
                    ["usedUp"] = verdicts.Count == 1 ? verdicts[0] : null,
                };
            })
            .ToList();

        return new Dictionary<string, object>
        {
            ["level"] = level,
            ["pkStatus"] = pkStatus,
            ["olthoi"] = olthoi,
            ["vitae"] = vitae,
            ["spells"] = this.Spells.Where(isSpellKnown).Cast<object>().ToList(),
            ["gems"] = gems,
        };
    }

    private static IEnumerable<object> ListOf(IDictionary<string, object> request, string key)
    {
        if (!request.TryGetValue(key, out var value) || value == null)
            return Enumerable.Empty<object>();
        return value as List<object> ?? throw new ArgumentException($"{key} must be a list");
    }
}
