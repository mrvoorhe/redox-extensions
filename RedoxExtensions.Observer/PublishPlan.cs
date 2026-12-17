using System.Text.Json.Nodes;

namespace RedoxExtensions.Observer;

/// <summary>
/// The seam between analysis (Plan-WorldObserver.md §5) and publishing (§6).  The analysis builds one of these from
/// the database; the publisher applies the ignore list, writes the files, the report and commits.
///
/// The analysis is a pure function of the ingested spool data: the same data gives the same plan (same ids, same
/// <c>added</c> dates, same order), so <c>rebuild</c> and a restart reproduce the files byte for byte.
/// </summary>
public sealed class PublishPlan
{
    /// <summary>The server layer the files go to (<c>navdata/overlay/&lt;server&gt;/</c>).</summary>
    public string Server { get; init; } = "ilt";

    /// <summary>Everything to publish.  Sorted by <see cref="PlannedItem.File"/> then <see cref="PlannedItem.Id"/>.</summary>
    public List<PlannedItem> Items { get; } = new();

    /// <summary>Door sightings for <c>learned/&lt;server&gt;/doors.jsonl</c>: one object per door, never committed
    /// (§5.2 <c>door</c>).  Shape: <c>{"name", "at": Pos, "wcid", "sightings", "first", "last"}</c>.</summary>
    public List<JsonObject> Doors { get; } = new();

    /// <summary>Entities below their threshold, for <c>learned/&lt;server&gt;/pending.json</c> and <c>explain</c>.</summary>
    public List<JsonObject> Pending { get; } = new();

    /// <summary>Lines for the exceptions report (§6.4).  The publisher adds its own (lint failures, ignore hits).</summary>
    public List<ReportItem> Report { get; } = new();

    /// <summary>Count per verdict code (§5.2), including <c>confirmed</c>, for <c>status</c> and the commit message.</summary>
    public SortedDictionary<string, int> Counts { get; } = new(StringComparer.Ordinal);

    /// <summary>Monster spawn spots for <c>monsters/spawns.observed.json</c> (MonsterRecorder.md §5); null = no monster
    /// data, so no file.</summary>
    public MonsterPlan? Monsters { get; set; }
}

/// <summary>The spawn spots before the ignore list's id rules (its name rules were applied by the analysis).</summary>
public sealed class MonsterPlan
{
    /// <summary>Each spot's JSON, by id.</summary>
    public List<(string Id, System.Text.Json.Nodes.JsonObject Json)> Spots { get; } = new();

    /// <summary>The file's <c>generated</c>: the newest sighting behind it.</summary>
    public DateTime? Generated { get; set; }

    /// <summary>Every spot id given out so far, for <c>learned/&lt;server&gt;/mobspots.anchors.json</c>.</summary>
    public System.Text.Json.Nodes.JsonObject? Anchors { get; set; }
}

/// <param name="File">Path relative to the server layer: <c>atlas/locations.observed.json</c>,
/// <c>atlas/portals.observed.json</c>, <c>atlas/recalls.observed.json</c>, <c>atlas/teleports.observed.json</c> or
/// <c>geometry/avoid.observed.json</c>.</param>
/// <param name="Id">The op / entry id: lower-case kebab, <c>obs-&lt;kind&gt;-&lt;landblock hex lower&gt;-&lt;slug(name)&gt;[-n]</c>,
/// e.g. <c>obs-npc-da55-overseer-oliver</c>, its avoid circle <c>obs-avoid-da55-overseer-oliver</c>.</param>
/// <param name="Json">The complete op (atlas files: <c>{"op","id","entry"|"match"/"set", "source":"observer",
/// "confidence":"observed", "added", "evidence"}</c>) or avoid entry (<c>{"id","kind":"npc","shape":"circle",...}</c>),
/// exactly as it goes in the file.</param>
/// <param name="EntityKey">Groups the items that come from one entity (an NPC's location add and its avoid circle;
/// every spot of a spawn group shares the group key), so an ignore by id drops all of them.</param>
/// <param name="Code">The verdict code that produced it (§5.2), e.g. <c>npc-new</c>.</param>
/// <param name="Type">Atlas type for ignore <c>match</c>: <c>NPC</c>, <c>Vendor</c>, <c>Portal</c>, <c>Lifestone</c>,
/// <c>recall</c>, <c>teleport</c>.</param>
public sealed record PlannedItem(string File, string Id, JsonObject Json, string EntityKey, string Code, string Type,
                                 string Name);

/// <param name="Code">e.g. <c>absent</c>, <c>moved-far</c>, <c>conflict</c>, <c>stuck-below-threshold</c>,
/// <c>off-mesh</c>, <c>lint</c>, <c>ignored</c>.</param>
public sealed record ReportItem(string Code, string Id, string Text);
