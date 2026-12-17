using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace RedoxExtensions.WorldRecording;

/// <summary>An object the game created, already read from the game.</summary>
public sealed class WorldObjectInfo
{
    public int Id { get; set; }
    public int Wcid { get; set; }
    public string Name { get; set; }
    public string Class { get; set; }
    public Pos At { get; set; }
    public double? Heading { get; set; }
}

/// <summary>
/// The recorder's decisions without Decal or files: game facts go in, spool lines come out through <c>emit</c>.
/// Not thread-safe; the caller serializes every call.
/// </summary>
public sealed class WorldRecorderCore
{
    private static readonly Regex WatchedSpell = new Regex("Recall|Portal|Summon|Gateway|Lifestone", RegexOptions.IgnoreCase);

    private readonly Func<DateTime> _utcNow;
    private readonly Func<WorldRecorderSettings> _settings;
    private readonly int _pid;
    private readonly string _server;
    private readonly Action<string, bool> _emit;

    private readonly SightingFilter _sightings;
    private readonly Func<string> _characterName;
    private readonly MobTracker _mobs;
    private readonly VisitTracker _visits = new VisitTracker();
    private readonly PortalTracker _portals = new PortalTracker();
    private Pos _lastPlayer;

    /// <param name="emit">Receives each finished line and whether it is a session start.</param>
    public WorldRecorderCore(Func<DateTime> utcNow, Func<WorldRecorderSettings> settings, Func<string> characterName, int pid, string server, Action<string, bool> emit)
    {
        this._utcNow = utcNow;
        this._settings = settings;
        this._pid = pid;
        this._server = server;
        this._emit = emit;
        this._sightings = new SightingFilter(settings, characterName);
        this._characterName = characterName;
        this._mobs = new MobTracker(utcNow, record => this.Emit(record, false));
    }

    public bool Enabled { get; private set; }
    public int SightingsWritten { get; private set; }
    public int MobsWritten => this._mobs.Written;
    public int MobNames => this._mobs.DistinctNames;
    public DateTime? LastMobWriteUtc => this._mobs.LastWriteUtc;
    public int MobsPending => this._mobs.PendingCount;

    /// <summary>Monster recording is on: recording on and <c>mobs</c> not off.</summary>
    public bool MobsEnabled => this.Enabled && this._settings().Mobs;
    public int VisitsStarted => this._visits.Started;
    public int TeleportsWritten => this._portals.Written;
    public bool InPortalSpace => this._portals.InPortalSpace;

    /// <summary>Begins recording (the plugin starting, or recording turned on again).</summary>
    public void Start()
    {
        if (this.Enabled)
            return;

        this.Enabled = true;
        this.Emit(WorldRecordJson.Session(this._utcNow(), "start", this._pid, this._server), true);
    }

    /// <summary>Recording off or the plugin unloading: closes the open visit and teleport, then writes <c>stop</c>.</summary>
    public void Stop()
    {
        if (!this.Enabled)
            return;

        this.CloseOpen();
        this._mobs.Flush();
        this.Enabled = false;
        this.Emit(WorldRecordJson.Session(this._utcNow(), "stop", this._pid, this._server), false);
    }

    public void ApplyEnabled(bool enabled)
    {
        if (enabled)
            this.Start();
        else
            this.Stop();
    }

    public void Login()
    {
        if (this.Enabled)
            this.Emit(WorldRecordJson.Session(this._utcNow(), "login", this._pid, this._server), false);
    }

    public void Logout()
    {
        if (!this.Enabled)
            return;

        this.CloseOpen();
        this._mobs.EndSession();
        this.Emit(WorldRecordJson.Session(this._utcNow(), "logout", this._pid, this._server), false);
    }

    /// <summary>A monster's <c>CreateObject</c>.  Filtered (MonsterRecorder.md §3.2), then queued for its second read.</summary>
    public void OnMobCreate(MobInfo m)
    {
        if (!this.MobsEnabled || m == null)
            return;
        if (MobTracker.Reject(m, this._characterName(), this._lastPlayer, this._settings().MobsNear) != null)
            return;
        this._mobs.OnCreate(m, this._utcNow());
    }

    /// <summary>Ids whose second read is due now.</summary>
    public List<int> MobsDue() => this._mobs.Due(this._utcNow());

    /// <summary>The second read of a monster (null = it's gone).  Writes its <c>mob</c> record.</summary>
    public void OnMobRead(int id, MobRead read)
    {
        if (this.Enabled)
            this._mobs.Complete(id, read);
    }

    /// <summary>An object was destroyed.  A monster still waiting for its second read is written without <c>still</c>.</summary>
    public void OnRelease(int id)
    {
        if (this.Enabled)
            this._mobs.OnRelease(id);
    }

    /// <summary>Settings were reread: <c>mobs</c> turned off writes the monsters still waiting.</summary>
    public void ApplyMobs()
    {
        if (this.Enabled && !this._settings().Mobs)
            this._mobs.Flush();
    }

    /// <summary>Cheap pre-check so the caller can skip reading an object's values.</summary>
    public bool IsWatchedClass(string objectClass) => this.Enabled && this._sightings.IsWatchedClass(objectClass);

    public void OnCreate(WorldObjectInfo o)
    {
        if (!this.Enabled || o == null || !this._sightings.Accept(o.Id, o.Name, o.Class, o.At))
            return;

        this.SightingsWritten++;
        this.Emit(WorldRecordJson.Sight(this._utcNow(), o.Id, o.Wcid, o.Name, o.Class, o.At, o.Heading), false);
    }

    /// <summary>An outgoing Use of an object.  Players are never written.</summary>
    public void OnUse(WorldObjectInfo o, bool inInventory)
    {
        if (!this.Enabled || o == null || o.Class == "Player")
            return;

        var now = this._utcNow();
        var record = inInventory
            ? WorldRecordJson.UseItem(now, o.Id, o.Wcid, o.Name)
            : WorldRecordJson.Use(now, o.Id, o.Wcid, o.Name, o.Class, o.At);
        this._portals.NoteUse(now, record);
        this.Emit(record, false);
    }

    public void OnCast(int spellId, string spellName, int target)
    {
        if (!this.Enabled || spellName == null || !WatchedSpell.IsMatch(spellName))
            return;

        var now = this._utcNow();
        var record = WorldRecordJson.Cast(now, spellId, spellName, target);
        this._portals.NoteUse(now, record);
        this.Emit(record, false);
    }

    /// <param name="current">The player's position as read at the event, null if unknown (the last sample is used).</param>
    public void OnPortalEnter(Pos current)
    {
        if (!this.Enabled)
            return;

        var now = this._utcNow();
        var from = current != null && current.Cell != 0 ? current : this._lastPlayer;
        this.WriteVisit(this._visits.End(now));
        this.WriteIfAny(this._portals.Enter(now, from));
    }

    public void OnPortalExit()
    {
        if (this.Enabled)
            this.WriteIfAny(this._portals.Exit(this._utcNow()));
    }

    /// <summary>One position sample of the player, null when it can't be read.  In portal space only the portal tracker uses it.</summary>
    public void Sample(Pos player)
    {
        if (!this.Enabled)
            return;

        var now = this._utcNow();
        // The portal tracker needs samples in portal space too: the exit event can come after the character landed.
        this.WriteIfAny(this._portals.Sample(now, player));
        if (this._portals.InPortalSpace)
            return;

        if (player != null && player.Cell != 0)
            this._lastPlayer = player;
        foreach (var record in this._visits.Sample(now, player))
            this.Emit(record, false);
    }

    private void CloseOpen()
    {
        var now = this._utcNow();
        this.WriteVisit(this._visits.End(now));
        this.WriteIfAny(this._portals.Abandon(now));
    }

    private void WriteVisit(Dictionary<string, object> record)
    {
        if (record != null)
            this.Emit(record, false);
    }

    private void WriteIfAny(Dictionary<string, object> record)
    {
        if (record != null)
            this.Emit(record, false);
    }

    private void Emit(Dictionary<string, object> record, bool isStart) => this._emit(WorldRecordJson.Line(record), isStart);
}
