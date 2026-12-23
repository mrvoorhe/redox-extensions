using System;
using System.Collections.Generic;
using System.Globalization;

namespace RedoxExtensions.WorldRecording;

/// <summary>What <c>/re worldrec status</c> and the bridge's <c>worldrec</c> request report.</summary>
public sealed class WorldRecStatus
{
    public bool Enabled { get; set; }
    public string SpoolFile { get; set; }
    public int Sightings { get; set; }
    public int Visits { get; set; }
    public int Teleports { get; set; }

    /// <summary><c>mobs</c> in Global.json (monster recording); it records only while <see cref="Enabled"/> too.</summary>
    public bool Mobs { get; set; } = true;
    public double MobsNear { get; set; }
    public int MobRecords { get; set; }
    public int MobNames { get; set; }
    public int MobsPending { get; set; }
    public DateTime? LastMobWriteUtc { get; set; }

    /// <summary>What reading monsters cost the game thread; null when not measured.</summary>
    public GameThreadCost MobCost { get; set; }
    public DateTime? LastWriteUtc { get; set; }
    public bool ObserverRunning { get; set; }
    public bool MonoRootSet { get; set; }
    public DateTime? LastStartedUtc { get; set; }
    public int LastStartedPid { get; set; }
    public string LastLaunchError { get; set; }
    public double BackoffSeconds { get; set; }
    public DateTime? NextTryUtc { get; set; }
    public string Warning { get; set; }
    public ObserverLag Lag { get; set; }
    public DateTime NowUtc { get; set; } = DateTime.UtcNow;

    public Dictionary<string, object> ToDictionary() => new Dictionary<string, object>
    {
        ["enabled"] = this.Enabled,
        ["spoolFile"] = this.SpoolFile,
        ["sightings"] = this.Sightings,
        ["visits"] = this.Visits,
        ["teleports"] = this.Teleports,
        ["mobs"] = this.MobsDictionary(),
        ["lastWrite"] = this.LastWriteUtc.HasValue ? WorldRecordJson.Iso(this.LastWriteUtc.Value) : null,
        ["observerRunning"] = this.ObserverRunning,
        ["observerConfigured"] = this.MonoRootSet,
        ["observerStartedByThisClient"] = this.LastStartedUtc.HasValue ? WorldRecordJson.Iso(this.LastStartedUtc.Value) : null,
        ["observerStartedPid"] = this.LastStartedUtc.HasValue ? (object)this.LastStartedPid : null,
        ["launchError"] = this.LastLaunchError,
        ["backoffSeconds"] = this.BackoffSeconds,
        ["nextLaunchTry"] = this.NextTryUtc.HasValue ? WorldRecordJson.Iso(this.NextTryUtc.Value) : null,
        ["warning"] = this.Warning,
        ["observerLag"] = this.Lag == null ? null : new Dictionary<string, object>
        {
            ["state"] = this.Lag.State,
            ["unreadBytes"] = this.Lag.UnreadBytes,
            ["observerUpdated"] = this.Lag.ObserverUpdatedUtc.HasValue ? WorldRecordJson.Iso(this.Lag.ObserverUpdatedUtc.Value) : null,
            ["lastFileWrite"] = this.Lag.LastFileWrite,
        },
    };

    /// <summary>The <c>mobs</c> object of the bridge reply.  <c>recording</c> is whether monsters are written now.</summary>
    public Dictionary<string, object> MobsDictionary() => new Dictionary<string, object>
    {
        ["on"] = this.Mobs,
        ["recording"] = this.Mobs && this.Enabled,
        ["near"] = this.MobsNear,
        ["records"] = this.MobRecords,
        ["names"] = this.MobNames,
        ["pending"] = this.MobsPending,
        ["lastWrite"] = this.LastMobWriteUtc.HasValue ? WorldRecordJson.Iso(this.LastMobWriteUtc.Value) : null,
        ["gameThreadMs"] = this.MobCost == null ? null : (object)Math.Round(this.MobCost.TotalMs, 1),
        ["gameThreadCalls"] = this.MobCost == null ? null : (object)this.MobCost.Calls,
        ["gameThreadWorstMs"] = this.MobCost == null ? null : (object)Math.Round(this.MobCost.WorstMs, 2),
    };

    /// <summary>The one status line about monsters.</summary>
    public string MobsLine() => "mobs: " + (this.Mobs ? "on" : "off") + (this.Mobs && !this.Enabled ? " (but recording is off)" : string.Empty)
                                + ", " + this.MobRecords + " this session";

    /// <summary>What <c>/re worldrec mobs</c> prints.</summary>
    public List<string> ToMobLines()
    {
        var lines = new List<string>
        {
            "monster recording " + (this.Mobs ? "on" : "off") + (this.Mobs && !this.Enabled ? " (but recording is off)" : string.Empty)
            + " (all clients on this machine; /re worldrec mobs on|off)",
            "  this session : " + this.MobRecords + " mob records, " + this.MobNames + " distinct names" + (this.MobsPending > 0 ? ", " + this.MobsPending + " waiting for their second read" : string.Empty),
            "  last mob write : " + (this.LastMobWriteUtc.HasValue ? this.LastMobWriteUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "never"),
        };
        if (this.MobCost != null)
            lines.Add("  game thread time : " + this.MobCost.Text());
        if (this.MobsNear > 0)
            lines.Add("  only within " + this.MobsNear.ToString("0.#", CultureInfo.InvariantCulture) + " m of the player (mobsNear)");
        return lines;
    }

    public List<string> ToLines()
    {
        var lines = new List<string>
        {
            "recording " + (this.Enabled ? "on" : "off") + " (all clients on this machine; /re worldrec on|off)",
            "  spool file : " + (this.SpoolFile ?? "none written yet"),
            "  this session : " + this.Sightings + " sightings, " + this.Visits + " visits, " + this.Teleports + " teleports",
            "  " + this.MobsLine(),
            "  last write : " + (this.LastWriteUtc.HasValue ? this.LastWriteUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "never"),
        };

        var observer = this.ObserverRunning ? "running" : "not running";
        if (!this.MonoRootSet)
            observer += " (observer.monoRoot isn't set in Global.json, so this client won't start it)";
        lines.Add("  observer : " + observer);
        if (this.Lag != null)
        {
            lines.Add("  observer lag : " + this.Lag.Text(this.NowUtc));
            lines.Add("  atlas files written : " + (this.Lag.LastFileWrite ?? "never"));
        }

        lines.Add("  observer started by this client : " + (this.LastStartedUtc.HasValue
            ? this.LastStartedUtc.Value.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture) + ", pid " + this.LastStartedPid
            : "never"));
        if (this.LastLaunchError != null)
            lines.Add("  last launch error : " + this.LastLaunchError);
        lines.Add("  launch back-off : " + (this.BackoffSeconds > 0
            ? TimeSpan.FromSeconds(this.BackoffSeconds).TotalMinutes.ToString("0.#", CultureInfo.InvariantCulture) + " min" + (this.NextTryUtc.HasValue ? ", next try " + this.NextTryUtc.Value.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture) : string.Empty)
            : "none"));
        if (this.Warning != null)
            lines.Add("  warning : " + this.Warning);
        return lines;
    }
}
