using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;

using Decal.Adapter;
using Decal.Adapter.Wrappers;
using Decal.Filters;

using RedoxExtensions.WorldRecording;
using RedoxExtensions.Wrapper;

namespace RedoxExtensions.Listeners.Monitors;

/// <summary>
/// Records the world this client sees (objects, visits, teleports, uses and casts) to a spool file for the World
/// Observer.  See docs/design/Feature-WorldRecorder.md.  The decisions live in <see cref="WorldRecorderCore"/>; this
/// class wires it to Decal, the clock and the files.
///
/// Game events are cheap: they read the object, queue a line and return.  A timer thread writes the queue to the
/// spool, rereads Global.json every <see cref="ReloadInterval"/>, checks the Observer and asks the game thread for
/// the player's position twice a second.
/// </summary>
public class WorldRecorder : IWorldRecControl, IDisposable
{
    private const string Prefix = "[RE] WorldRecorder : ";
    private const int GameActionMessageType = 0xF7B1;
    private const int UseAction = 0x0036;
    private const int CastUntargetedAction = 0x0048;
    private const int CastTargetedAction = 0x004A;
    private const int MaxQueuedLines = 5000;

    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ReloadInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ObserveInterval = TimeSpan.FromSeconds(5);

    private readonly object _lock = new();
    private readonly object _ioLock = new();
    private readonly string _installDirectory;
    private readonly string _settingsPath;
    private readonly string _spoolDirectory;
    private readonly WorldRecorderCore _core;
    private readonly SpoolWriter _spool;
    private readonly ObserverLauncher _launcher;
    private readonly List<string> _outbox = new();
    private readonly Timer _timer;
    private readonly GameThreadCost _mobCost = new();

    private bool _outboxStartsSession;
    private WorldRecorderSettings _settings = new();
    private DateTime _nextReload = DateTime.MinValue;
    private DateTime _nextObserve = DateTime.MinValue;
    private int _samplePending;
    private int _mobReadPending;
    private bool _disposed;
    private Dictionary<int, string> _spellNames;

    public WorldRecorder()
    {
        var pid = Process.GetCurrentProcess().Id;
        this._installDirectory = WrapperUtilities.RedoxExtensionsBinDirectory;
        this._settingsPath = WorldRecorderSettings.PathFor(this._installDirectory);
        this._spoolDirectory = Path.Combine(Path.Combine(this._installDirectory, "WorldRecorder"), "spool");
        var server = REPlugin.Instance.CharacterFilter.Server;
        var exe = ObserverProcess.ExePath(this._installDirectory);

        this._core = new WorldRecorderCore(() => DateTime.UtcNow, () => this._settings, () => REPlugin.Instance.CharacterFilter.Name, pid, server, this.Enqueue);
        this._spool = new SpoolWriter(this._spoolDirectory, pid, () => DateTime.UtcNow,
            now => WorldRecordJson.Line(WorldRecordJson.Session(now, "start", pid, server)));
        this._launcher = new ObserverLauncher(
            () => DateTime.UtcNow,
            () => ObserverProcess.IsObserverRunning(),
            monoRoot => ObserverProcess.Start(exe, this._spoolDirectory, monoRoot),
            ObserverProcess.IsAlive,
            () => File.Exists(exe));

        this._settings = WorldRecorderSettings.Load(this._settingsPath);
        this._core.ApplyEnabled(this._settings.Enabled);
        this._core.Login();

        REPlugin.Instance.Events.Decal.CreateObject += this.Decal_CreateObject;
        REPlugin.Instance.Events.Decal.ChangePortalMode += this.Decal_ChangePortalMode;
        REPlugin.Instance.Events.Decal.ClientDispatch += this.Decal_ClientDispatch;
        REPlugin.Instance.CharacterFilter.Logoff += this.CharacterFilter_Logoff;
        REPlugin.Instance.CoreManager.WorldFilter.ReleaseObject += this.WorldFilter_ReleaseObject;

        this._timer = new Timer(this.Tick, null, TimeSpan.FromSeconds(2), TickInterval);
    }

    public void Dispose()
    {
        lock (this._lock)
        {
            if (this._disposed)
                return;
            this._disposed = true;
        }

        try
        {
            REPlugin.Instance.Events.Decal.CreateObject -= this.Decal_CreateObject;
            REPlugin.Instance.Events.Decal.ChangePortalMode -= this.Decal_ChangePortalMode;
            REPlugin.Instance.Events.Decal.ClientDispatch -= this.Decal_ClientDispatch;
            REPlugin.Instance.CharacterFilter.Logoff -= this.CharacterFilter_Logoff;
            REPlugin.Instance.CoreManager.WorldFilter.ReleaseObject -= this.WorldFilter_ReleaseObject;
        }
        catch (Exception)
        {
            // Already torn down.
        }

        this._timer?.Dispose();
        lock (this._lock)
            this._core.Stop();
        this.Drain();
    }

    #region IWorldRecControl

    public void Status()
    {
        this.Say("recording " + (this.Settings().Enabled ? "on" : "off") + " (all clients on this machine; /re worldrec on|off)");
        var lines = this.GetStatus().ToLines();
        for (var i = 1; i < lines.Count; i++)
            REPlugin.Instance.Chat.WriteLine("{0}", Prefix + lines[i].TrimStart());
    }

    public void SetEnabled(bool enabled)
    {
        try
        {
            WorldRecorderSettings.SetEnabled(this._settingsPath, enabled);
        }
        catch (Exception e)
        {
            this.Say("can't write " + this._settingsPath + " : " + e.Message);
            return;
        }

        this.Reload();
        this.Say("recording " + (enabled ? "on" : "off") + " on every client on this machine (clients pick it up within 30 s)");
    }

    public void MobsStatus()
    {
        foreach (var line in this.GetStatus().ToMobLines())
            this.Say(line.TrimStart());
    }

    public void SetMobs(bool mobs)
    {
        try
        {
            WorldRecorderSettings.SetMobs(this._settingsPath, mobs);
        }
        catch (Exception e)
        {
            this.Say("can't write " + this._settingsPath + " : " + e.Message);
            return;
        }

        this.Reload();
        var note = mobs && !this.Settings().Enabled ? " (recording itself is off: /re worldrec on)" : string.Empty;
        this.Say("monster recording " + (mobs ? "on" : "off") + " on every client on this machine (clients pick it up within 30 s)" + note);
    }

    #endregion

    /// <summary>Any thread.</summary>
    public WorldRecStatus GetStatus()
    {
        var settings = this.Settings();
        var status = new WorldRecStatus
        {
            Enabled = settings.Enabled,
            MonoRootSet = !WorldRecorderSettings.IsBlank(settings.MonoRoot),
            ObserverRunning = ObserverProcess.IsObserverRunning(),
            Warning = settings.Warning,
            Mobs = settings.Mobs,
            MobsNear = settings.MobsNear,
            MobCost = this._mobCost,
        };

        lock (this._lock)
        {
            status.Sightings = this._core.SightingsWritten;
            status.MobRecords = this._core.MobsWritten;
            status.MobNames = this._core.MobNames;
            status.MobsPending = this._core.MobsPending;
            status.LastMobWriteUtc = this._core.LastMobWriteUtc;
            status.Visits = this._core.VisitsStarted;
            status.Teleports = this._core.TeleportsWritten;
            status.LastStartedUtc = this._launcher.LastStartedAt;
            status.LastStartedPid = this._launcher.LastPid;
            status.LastLaunchError = this._launcher.LastError;
            status.BackoffSeconds = this._launcher.Backoff.TotalSeconds;
            status.NextTryUtc = this._launcher.NextTryAt;
        }

        lock (this._ioLock)
        {
            status.SpoolFile = this._spool.CurrentFile;
            status.LastWriteUtc = this._spool.LastWriteUtc;
        }

        status.Lag = ObserverLag.Read(this._spoolDirectory, status.SpoolFile);

        return status;
    }

    private WorldRecorderSettings Settings()
    {
        lock (this._lock)
            return this._settings;
    }

    private void Enqueue(string line, bool isStart)
    {
        // Called with this._lock held (every core call is).
        lock (this._outbox)
        {
            if (this._outbox.Count == 0)
                this._outboxStartsSession = isStart;
            if (this._outbox.Count < MaxQueuedLines)
                this._outbox.Add(line);
        }
    }

    private void Drain()
    {
        lock (this._ioLock)
        {
            string[] lines;
            bool startsSession;
            lock (this._outbox)
            {
                if (this._outbox.Count == 0)
                    return;
                lines = this._outbox.ToArray();
                startsSession = this._outboxStartsSession;
                this._outbox.Clear();
            }

            try
            {
                this._spool.Append(lines, startsSession);
            }
            catch (Exception)
            {
                // Disk full, file held open by someone: put the lines back and try next tick.
                lock (this._outbox)
                {
                    this._outbox.InsertRange(0, lines);
                    this._outboxStartsSession = startsSession;
                    if (this._outbox.Count > MaxQueuedLines)
                        this._outbox.RemoveRange(MaxQueuedLines, this._outbox.Count - MaxQueuedLines);
                }
            }
        }
    }

    private void Tick(object unused)
    {
        try
        {
            if (this._disposed)
                return;

            var now = DateTime.UtcNow;
            this.Drain();

            if (now >= this._nextObserve)
            {
                this._nextObserve = now + ObserveInterval;
                lock (this._lock)
                    this._launcher.Observe();
            }

            if (now >= this._nextReload)
            {
                this._nextReload = now + ReloadInterval;
                this.Reload();
            }

            this.QueueSample();
            this.QueueMobReads();
        }
        catch (Exception e)
        {
            REPlugin.Instance?.Error?.LogError(e);
        }
    }

    private void Reload()
    {
        var settings = WorldRecorderSettings.Load(this._settingsPath);
        lock (this._lock)
        {
            if (this._disposed)
                return;
            this._settings = settings;
            this._core.ApplyEnabled(settings.Enabled);
            this._core.ApplyMobs();
        }

        this.CheckObserver(settings);
    }

    private void CheckObserver(WorldRecorderSettings settings)
    {
        LaunchOutcome outcome;
        string error;
        int pid;
        lock (this._lock)
        {
            outcome = this._launcher.Check(settings.Enabled, settings.MonoRoot);
            error = this._launcher.LastError;
            pid = this._launcher.LastPid;
        }

        if (outcome == LaunchOutcome.Launched)
            this.Say("started the World Observer (pid " + pid + ")");
        else if (outcome == LaunchOutcome.Failed)
            this.Say("couldn't start the World Observer : " + error);
    }

    private void QueueSample()
    {
        if (Interlocked.Exchange(ref this._samplePending, 1) == 1)
            return;

        REPlugin.Instance.Dispatch.LegacyGameThread.QueueAction(new Dispatching.Legacy.DispatchedActionDelegate(() =>
        {
            try
            {
                var pos = this.PlayerPosition();
                lock (this._lock)
                {
                    if (!this._disposed)
                        this._core.Sample(pos);
                }
            }
            catch (Exception e)
            {
                REPlugin.Instance?.Error?.LogError(e);
            }
            finally
            {
                Interlocked.Exchange(ref this._samplePending, 0);
            }
        }));
    }

    /// <summary>The second read of the monsters whose 2 s are up, on the game thread (MonsterRecorder.md §3.2).</summary>
    private void QueueMobReads()
    {
        List<int> due;
        lock (this._lock)
            due = this._core.MobsDue();
        if (due.Count == 0 || Interlocked.Exchange(ref this._mobReadPending, 1) == 1)
            return;

        REPlugin.Instance.Dispatch.LegacyGameThread.QueueAction(new Dispatching.Legacy.DispatchedActionDelegate(() =>
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                foreach (var id in due)
                {
                    var wo = REPlugin.Instance.WorldFilter[id];
                    var read = wo == null ? null : ReadMobAgain(wo);
                    lock (this._lock)
                    {
                        if (!this._disposed)
                            this._core.OnMobRead(id, read);
                    }
                }
            }
            catch (Exception e)
            {
                REPlugin.Instance?.Error?.LogError(e);
            }
            finally
            {
                this._mobCost.Add(started, Stopwatch.GetTimestamp());
                Interlocked.Exchange(ref this._mobReadPending, 0);
            }
        }));
    }

    private Pos PlayerPosition()
    {
        var actions = REPlugin.Instance.Actions;
        var cell = actions.Landcell;
        return cell == 0 ? null : Pos.FromLandcell(cell, actions.LocationX, actions.LocationY, actions.LocationZ);
    }

    private void Say(string text)
    {
        REPlugin.Instance.Dispatch.LegacyGameThread.QueueAction(new Dispatching.Legacy.DispatchedActionDelegate(() => REPlugin.Instance.Chat.WriteLine("{0}", Prefix + text)));
    }

    #region Game events (game thread)

    private void Decal_CreateObject(object sender, CreateObjectEventArgs e)
    {
        try
        {
            var wo = e.New;
            if (wo == null)
                return;

            if (wo.ObjectClass == ObjectClass.Monster)
            {
                lock (this._lock)
                {
                    if (!this._core.MobsEnabled)
                        return;
                }

                var started = Stopwatch.GetTimestamp();
                var mob = ReadMob(wo);
                lock (this._lock)
                    this._core.OnMobCreate(mob);
                this._mobCost.Add(started, Stopwatch.GetTimestamp());
                return;
            }

            var objectClass = wo.ObjectClass.ToString();
            lock (this._lock)
            {
                if (!this._core.IsWatchedClass(objectClass))
                    return;
            }

            var info = ReadObject(wo);
            lock (this._lock)
                this._core.OnCreate(info);
        }
        catch (Exception ex)
        {
            REPlugin.Instance?.Error?.LogError(ex);
        }
    }

    private void Decal_ChangePortalMode(object sender, ChangePortalModeEventArgs e)
    {
        try
        {
            if (e.Type == PortalEventType.EnterPortal)
            {
                Pos current = null;
                try
                {
                    current = this.PlayerPosition();
                }
                catch (Exception)
                {
                    // Falls back to the last sample.
                }

                lock (this._lock)
                    this._core.OnPortalEnter(current);
            }
            else
            {
                lock (this._lock)
                    this._core.OnPortalExit();
            }
        }
        catch (Exception ex)
        {
            REPlugin.Instance?.Error?.LogError(ex);
        }
    }

    private void Decal_ClientDispatch(object sender, NetworkMessageEventArgs e)
    {
        try
        {
            if (e.Message.Type != GameActionMessageType)
                return;

            switch (Convert.ToInt32(e.Message["action"]))
            {
                case UseAction:
                    this.OnUse(AsInt(e.Message["object"]));
                    break;
                case CastUntargetedAction:
                    this.OnCast(AsInt(e.Message["spell"]), 0);
                    break;
                case CastTargetedAction:
                    this.OnCast(AsInt(e.Message["spell"]), AsInt(e.Message["target"]));
                    break;
            }
        }
        catch (Exception ex)
        {
            REPlugin.Instance?.Error?.LogError(ex);
        }
    }

    private void WorldFilter_ReleaseObject(object sender, ReleaseObjectEventArgs e)
    {
        try
        {
            var wo = e.Released;
            if (wo == null || wo.ObjectClass != ObjectClass.Monster)
                return;

            lock (this._lock)
                this._core.OnRelease(wo.Id);
        }
        catch (Exception ex)
        {
            REPlugin.Instance?.Error?.LogError(ex);
        }
    }

    private void CharacterFilter_Logoff(object sender, LogoffEventArgs e)
    {
        try
        {
            lock (this._lock)
                this._core.Logout();
            this.Drain();
        }
        catch (Exception ex)
        {
            REPlugin.Instance?.Error?.LogError(ex);
        }
    }

    private void OnUse(int objectId)
    {
        var wo = REPlugin.Instance.WorldFilter[objectId];
        if (wo == null || wo.ObjectClass == ObjectClass.Player)
            return;

        var info = ReadObject(wo);
        var inventory = IsInOwnInventory(wo);
        lock (this._lock)
            this._core.OnUse(info, inventory);
    }

    private void OnCast(int spellId, int target)
    {
        lock (this._lock)
        {
            if (!this._core.Enabled)
                return;
        }

        var name = this.SpellName(spellId);
        lock (this._lock)
            this._core.OnCast(spellId, name, target);
    }

    #endregion

    private static int AsInt(object value) => unchecked((int)Convert.ToInt64(value));

    private static WorldObjectInfo ReadObject(WorldObject wo)
    {
        var info = new WorldObjectInfo
        {
            Id = wo.Id,
            Wcid = wo.Type,
            Name = wo.Name,
            Class = wo.ObjectClass.ToString(),
        };

        var landcell = wo.Values(LongValueKey.Landblock);
        if (landcell != 0)
        {
            var raw = wo.RawCoordinates();
            info.At = Pos.FromLandcell(landcell, raw.X, raw.Y, raw.Z);
        }

        var heading = wo.Values(DoubleValueKey.Heading, double.NaN);
        if (!double.IsNaN(heading))
            info.Heading = heading;

        return info;
    }

    /// <summary>A monster at <c>CreateObject</c>.  Level and species are usually there only after an appraisal (the
    /// recorder never asks for one); 0 means unknown.</summary>
    private static MobInfo ReadMob(WorldObject wo)
    {
        var info = new MobInfo
        {
            Id = wo.Id,
            Wcid = wo.Type,
            Name = wo.Name,
            GameHour = GameClock.CurrentHour(),
        };

        // 0 = Decal has no value: unknown, not "no flags".
        var behavior = wo.Values(LongValueKey.Behavior, 0);
        if (behavior != 0)
            info.Behavior = behavior;
        info.CreateFlags2 = wo.Values(LongValueKey.CreateFlags2, 0);

        var landcell = wo.Values(LongValueKey.Landblock);
        if (landcell != 0)
        {
            var raw = wo.RawCoordinates();
            info.At = Pos.FromLandcell(landcell, raw.X, raw.Y, raw.Z);
        }

        var heading = wo.Values(DoubleValueKey.Heading, double.NaN);
        if (!double.IsNaN(heading))
            info.Heading = heading;

        var level = wo.Values(LongValueKey.CreatureLevel, 0);
        if (level > 0)
            info.Level = level;
        info.Species = CreatureSpecies.Name(wo.Values(LongValueKey.Species, 0));
        return info;
    }

    /// <summary>The second read: position, and level/species if an appraisal has come in meanwhile.</summary>
    private static MobRead ReadMobAgain(WorldObject wo)
    {
        var read = new MobRead();
        var landcell = wo.Values(LongValueKey.Landblock);
        if (landcell != 0)
        {
            var raw = wo.RawCoordinates();
            read.At = Pos.FromLandcell(landcell, raw.X, raw.Y, raw.Z);
        }

        var level = wo.Values(LongValueKey.CreatureLevel, 0);
        if (level > 0)
            read.Level = level;
        read.Species = CreatureSpecies.Name(wo.Values(LongValueKey.Species, 0));
        return read;
    }

    /// <summary>In the character's main pack or one of its side packs.</summary>
    private static bool IsInOwnInventory(WorldObject wo)
    {
        var selfId = REPlugin.Instance.CharacterFilter.Id;
        if (wo.Container == selfId)
            return true;

        var container = wo.Container == 0 ? null : REPlugin.Instance.WorldFilter[wo.Container];
        return container != null && container.Container == selfId;
    }

    private string SpellName(int spellId)
    {
        if (this._spellNames == null)
        {
            var names = new Dictionary<int, string>();
            var service = REPlugin.Instance.CoreManager.Filter<FileService>();
            for (var i = 0; i < service.SpellTable.Length; i++)
            {
                var spell = service.SpellTable[i];
                names[spell.Id] = spell.Name;
            }

            this._spellNames = names;
        }

        return this._spellNames.TryGetValue(spellId, out var name) ? name : null;
    }
}
