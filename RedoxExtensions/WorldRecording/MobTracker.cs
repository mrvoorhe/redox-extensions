using System;
using System.Collections.Generic;

namespace RedoxExtensions.WorldRecording;

/// <summary>A monster the game created, read at <c>CreateObject</c>.</summary>
public sealed class MobInfo
{
    public int Id { get; set; }
    public int Wcid { get; set; }
    public string Name { get; set; }
    public Pos At { get; set; }
    public double? Heading { get; set; }
    public int? Level { get; set; }
    public string Species { get; set; }

    /// <summary>Decal <c>LongValueKey.Behavior</c> (the object description flags), null when unknown.</summary>
    public int? Behavior { get; set; }

    /// <summary>Decal <c>LongValueKey.CreateFlags2</c> (the second weenie header flags), null when unknown.</summary>
    public int? CreateFlags2 { get; set; }

    /// <summary>The in-game hour (0-16) at <c>CreateObject</c>, null when it couldn't be read.</summary>
    public double? GameHour { get; set; }
}

/// <summary>The second read of a monster about 2 s after it was created.</summary>
public sealed class MobRead
{
    public Pos At { get; set; }
    public int? Level { get; set; }
    public string Species { get; set; }
}

/// <summary>
/// Decides which monsters are written as <c>mob</c> records, and when (docs/design/MonsterRecorder.md §3.2 in the mono
/// repo): once per object id per session, after a second position read about <see cref="CheckDelay"/> later says
/// whether it was still standing.  Not thread-safe; the caller serializes every call.
/// </summary>
public sealed class MobTracker
{
    /// <summary>Object description flag: the object can be attacked.</summary>
    public const int AttackableFlag = 0x10;

    /// <summary>Second weenie header flag: the object has a pet owner (a player's pet or summon).</summary>
    public const int PetOwnerFlag = 0x08;

    public const double StillMeters = 0.3;
    public const int MaxPending = 200;
    public const int MaxSeen = 50000;
    public static readonly TimeSpan CheckDelay = TimeSpan.FromSeconds(2);

    private sealed class Pending
    {
        public MobInfo Info;
        public DateTime Created;
        public DateTime Due;
    }

    private readonly Func<DateTime> _utcNow;
    private readonly Action<Dictionary<string, object>> _write;
    private readonly HashSet<int> _seen = new HashSet<int>();
    private readonly Queue<int> _seenOrder = new Queue<int>();
    private readonly Dictionary<int, Pending> _pending = new Dictionary<int, Pending>();
    private readonly List<int> _pendingOrder = new List<int>();
    private readonly Dictionary<string, bool> _names = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

    public MobTracker(Func<DateTime> utcNow, Action<Dictionary<string, object>> write)
    {
        this._utcNow = utcNow;
        this._write = write;
    }

    public int Written { get; private set; }
    public int DistinctNames => this._names.Count;
    public DateTime? LastWriteUtc { get; private set; }
    public int PendingCount => this._pending.Count;
    public int SeenCount => this._seen.Count;

    /// <summary>Why a monster is not recorded, or null when it is.  <paramref name="player"/> is only used with a
    /// <paramref name="near"/> limit above 0.</summary>
    public static string Reject(MobInfo m, string characterName, Pos player, double near)
    {
        if (m == null || string.IsNullOrEmpty(m.Name) || m.At == null)
            return "incomplete";
        if (m.CreateFlags2.HasValue && (m.CreateFlags2.Value & PetOwnerFlag) != 0)
            return "pet";
        if (m.Behavior.HasValue && (m.Behavior.Value & AttackableFlag) == 0)
            return "not attackable";
        if (characterName != null && string.Equals(m.Name, characterName, StringComparison.OrdinalIgnoreCase))
            return "character";
        if (near > 0 && player != null && m.At.DistanceTo(player) > near)
            return "far";
        return null;
    }

    /// <summary>A monster that passed <see cref="Reject"/>.  The first sighting of an id is queued for its second
    /// read; later ones are ignored.  Past <see cref="MaxPending"/> it is written at once without <c>still</c>.</summary>
    public void OnCreate(MobInfo m, DateTime now)
    {
        if (this._seen.Contains(m.Id))
            return;

        this._seen.Add(m.Id);
        this._seenOrder.Enqueue(m.Id);
        while (this._seenOrder.Count > MaxSeen)
            this._seen.Remove(this._seenOrder.Dequeue());

        if (this._pending.Count >= MaxPending)
        {
            this.Write(m, now, null);
            return;
        }

        this._pending[m.Id] = new Pending { Info = m, Created = now, Due = now + CheckDelay };
        this._pendingOrder.Add(m.Id);
    }

    /// <summary>Ids whose second read is due, oldest first.</summary>
    public List<int> Due(DateTime now)
    {
        var due = new List<int>();
        foreach (var id in this._pendingOrder)
        {
            if (this._pending[id].Due <= now)
                due.Add(id);
            else
                break;
        }

        return due;
    }

    /// <summary>The second read of a pending monster: null when the object is gone.  Writes its record.</summary>
    public void Complete(int id, MobRead read)
    {
        if (!this._pending.TryGetValue(id, out var p))
            return;

        this.Remove(id);
        bool? still = null;
        if (read != null && read.At != null)
        {
            var d = read.At.DistanceTo(p.Info.At);
            still = d <= StillMeters;
        }

        if (read != null)
        {
            if (!p.Info.Level.HasValue && read.Level.HasValue)
                p.Info.Level = read.Level;
            if (p.Info.Species == null && read.Species != null)
                p.Info.Species = read.Species;
        }

        this.Write(p.Info, p.Created, still);
    }

    /// <summary>The object was destroyed before its second read: written without <c>still</c>.</summary>
    public void OnRelease(int id) => this.Complete(id, null);

    /// <summary>Writes every pending monster without <c>still</c> (logout, recording off, unload).</summary>
    public void Flush()
    {
        foreach (var id in new List<int>(this._pendingOrder))
            this.Complete(id, null);
    }

    /// <summary>Logout: pending monsters are written and the per-session id set starts over.</summary>
    public void EndSession()
    {
        this.Flush();
        this._seen.Clear();
        this._seenOrder.Clear();
    }

    private void Remove(int id)
    {
        this._pending.Remove(id);
        this._pendingOrder.Remove(id);
    }

    private void Write(MobInfo m, DateTime created, bool? still)
    {
        this.Written++;
        this._names[m.Name] = true;
        this.LastWriteUtc = this._utcNow();
        this._write(WorldRecordJson.Mob(created, m, still));
    }
}
