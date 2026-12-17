using RedoxExtensions.Nav;

namespace RedoxExtensions.Observer.Analysis;

/// <summary>One <c>sight</c> row.</summary>
public sealed record Obs(string File, string T, DateTime Time, long ObjId, long? Wcid, string Name, string Class, CellPos At)
{
    public string Date => T.Length >= 10 ? T[..10] : T;
}

/// <summary>One settled landing of a teleport, with what triggered it.</summary>
public sealed record Landing(string File, string T, DateTime Time, CellPos To, CellPos? Via)
{
    public string Date => T.Length >= 10 ? T[..10] : T;
}

/// <summary>One <c>visit</c> row (the latest record of a visit).</summary>
public sealed record VisitInfo(string File, ushort Landblock, bool Indoor, string Enter, DateTime EnterTime,
                               IReadOnlyList<uint> Cells, IReadOnlyList<(int X, int Y)> Grid)
{
    public string Date => Enter.Length >= 10 ? Enter[..10] : Enter;
}

public sealed record TeleportRow(string File, string T, DateTime Time, bool Settled, CellPos From, CellPos To,
                                 string? ViaKind, long? ViaId, long? ViaWcid, string? ViaName, string? ViaClass,
                                 CellPos? ViaAt, long? ViaSpell, string? ViaSpellName);

/// <summary>A group of sightings of one world object (Plan-WorldObserver.md §5.1).</summary>
public sealed class EntityInfo
{
    public int Index { get; init; }

    /// <summary><c>npc</c>, <c>vendor</c>, <c>portal</c>, <c>lifestone</c>, <c>bindstone</c> or <c>door</c>.</summary>
    public string Kind { get; init; } = "";

    /// <summary>The atlas type: NPC, Vendor, Portal, Lifestone, Bindstone, Door.</summary>
    public string Type { get; init; } = "";

    public string Name { get; init; } = "";
    public long? Wcid { get; init; }
    public CellPos Pos { get; init; }
    public double Spread { get; init; }
    public bool Roaming { get; init; }
    public bool Fixed { get; init; }
    public IReadOnlyList<Obs> Sightings { get; init; } = Array.Empty<Obs>();
    public int Days { get; init; }
    public string FirstDate { get; init; } = "";
    public string LastDate { get; init; } = "";

    /// <summary>The id the entity's items carry (<c>obs-npc-da55-overseer-oliver</c>), unique over all entities.</summary>
    public string StableId { get; set; } = "";

    public string? GroupId { get; set; }
    public List<Landing> Landings { get; } = new();
    public List<string> Codes { get; } = new();
    public string? Note { get; set; }
}

public sealed record VerdictInfo(EntityInfo? Entity, string? AtlasId, string Code, string Evidence, string First, string Last,
                                 string? PublishedId);

/// <summary>An atlas record that was never seen, with the visits that covered its spot.</summary>
public sealed record AbsentCandidate(string Id, string Name, string Type, string Layer, string? OpId, CellPos Pos,
                                     IReadOnlyList<VisitInfo> Visits, bool Met);

public sealed class AnalysisResult
{
    public PublishPlan Plan { get; init; } = new();
    public List<EntityInfo> Entities { get; } = new();
    public List<VerdictInfo> Verdicts { get; } = new();
    public List<AbsentCandidate> Absent { get; } = new();
    public List<TeleportRow> Teleports { get; } = new();
    public List<VisitInfo> Visits { get; } = new();

    /// <summary>Monster spawn spots (MonsterRecorder.md §4); null when there are no monster sightings.</summary>
    public MobResult? Mobs { get; set; }

    /// <summary>Every monster sighting, after the ignore list's name rules.</summary>
    public List<MobSighting> MobSightings { get; } = new();
}
