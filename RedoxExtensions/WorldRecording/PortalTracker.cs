using System;
using System.Collections.Generic;

namespace RedoxExtensions.WorldRecording;

/// <summary>
/// Pairs ChangePortalMode enter and exit into <c>portal</c> records.  The exit event can arrive late (the character
/// may already have been walked away by then), so the landing is found from position samples taken from the enter on:
/// it is the first sample in another landblock than <c>from</c> or more than <see cref="JumpMeters"/> from it.  It is
/// <c>settled</c> when that sample, or else the next one, stays within <see cref="SettleMeters"/> for
/// <see cref="SettleSampleGap"/>; otherwise <c>settled:false</c> with <c>to</c> still the first jumped sample.  When
/// no jumped sample shows up by <see cref="GiveUpAfter"/> after the exit (a short same-landblock teleport), <c>to</c>
/// is the first sample after the exit, unsettled.  The record is written once it is decided and the exit has been
/// seen.  Not thread-safe.
/// </summary>
public sealed class PortalTracker
{
    public static readonly TimeSpan ViaWindow = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan SettleSampleGap = TimeSpan.FromSeconds(0.5);
    public static readonly TimeSpan GiveUpAfter = TimeSpan.FromSeconds(30);
    /// <summary>Samples come from a 0.5 s timer with jitter, so a little under the gap still counts as 0.5 s.</summary>
    public static readonly TimeSpan MinSettleGap = TimeSpan.FromSeconds(0.4);
    public const double SettleMeters = 0.2;
    public const double JumpMeters = 20.0;

    private Dictionary<string, object> _lastUse;
    private DateTime _lastUseAt;

    private bool _inPortal;       // entered, not yet written
    private DateTime _enter;
    private Pos _from;
    private Dictionary<string, object> _via;

    private bool _exitSeen;
    private DateTime _exit;
    private Pos _firstAfterExit;

    private Pos _landing;
    private Pos _check;
    private DateTime _checkAt;
    private bool _retried;
    private bool _decided;
    private bool _settled;

    /// <summary>True from enter until the portal record is written (so true after the exit event too).</summary>
    public bool Pending => this._inPortal;

    /// <summary>True between the enter and exit events.</summary>
    public bool InPortalSpace => this._inPortal && !this._exitSeen;

    public bool Settling => this._inPortal && this._exitSeen;

    /// <summary>Teleports written (this session).</summary>
    public int Written { get; private set; }

    /// <summary>Remembers a use/useItem/cast record as the possible cause of the next portal.</summary>
    public void NoteUse(DateTime utc, Dictionary<string, object> record)
    {
        this._lastUse = record;
        this._lastUseAt = utc;
    }

    /// <summary>Portal space entered.  Returns the previous teleport if it was still undecided after its exit.</summary>
    public Dictionary<string, object> Enter(DateTime utc, Pos from)
    {
        if (this._inPortal && !this._exitSeen)
            return null;

        var pending = this._inPortal ? this.Finish(utc, false) : null;

        this._inPortal = true;
        this._exitSeen = false;
        this._enter = utc;
        this._from = from;
        this._via = this._lastUse != null && utc - this._lastUseAt <= ViaWindow && utc >= this._lastUseAt
            ? WorldRecordJson.AsVia(this._lastUse)
            : null;
        this._firstAfterExit = null;
        this._landing = null;
        this._check = null;
        this._retried = false;
        this._decided = false;
        this._settled = false;
        return pending;
    }

    /// <summary>Portal space left.  Returns the portal record when the landing was already decided.</summary>
    public Dictionary<string, object> Exit(DateTime utc)
    {
        if (!this._inPortal || this._exitSeen)
            return null;

        this._exitSeen = true;
        this._exit = utc;
        return this._decided ? this.Finish(utc, this._settled) : null;
    }

    /// <summary>One player position sample (also while in portal space).  Returns the portal record when it is complete.</summary>
    public Dictionary<string, object> Sample(DateTime utc, Pos pos)
    {
        if (!this._inPortal)
            return null;

        if (pos != null && pos.Cell != 0)
        {
            if (this._exitSeen && this._firstAfterExit == null)
                this._firstAfterExit = pos;

            if (!this._decided)
                this.Judge(utc, pos);
        }

        if (this._exitSeen)
        {
            if (this._decided)
                return this.Finish(utc, this._settled);
            if (utc - this._exit >= GiveUpAfter)
            {
                this._landing = this._landing ?? this._firstAfterExit;
                this._settled = false;
                this._decided = true;
                return this.Finish(utc, false);
            }
        }

        return null;
    }

    /// <summary>The still-unwritten teleport, unsettled (logout, recording turned off).  Null if none.</summary>
    public Dictionary<string, object> Abandon(DateTime utc)
    {
        if (!this._inPortal)
            return null;

        if (!this._exitSeen)
        {
            // Never came out; nothing landed.
            this._inPortal = false;
            return null;
        }

        return this.Finish(utc, false);
    }

    private void Judge(DateTime utc, Pos pos)
    {
        if (this._landing == null)
        {
            var jumped = this._from != null && (pos.Landblock != this._from.Landblock || pos.DistanceTo(this._from) > JumpMeters);
            if (!jumped)
                return;

            this._landing = pos;
            this._check = pos;
            this._checkAt = utc;
            return;
        }

        if (utc - this._checkAt < MinSettleGap)
            return;

        if (pos.Cell == this._check.Cell && pos.DistanceTo(this._check) <= SettleMeters)
        {
            this._settled = true;
            this._decided = true;
        }
        else if (!this._retried)
        {
            // The landing was still moving: give the next sample a chance to be the stable one.
            this._retried = true;
            this._check = pos;
            this._checkAt = utc;
        }
        else
        {
            this._decided = true;
        }
    }

    private Dictionary<string, object> Finish(DateTime utc, bool settled)
    {
        this._inPortal = false;
        this.Written++;
        var enter = this._enter;
        var exit = this._exitSeen ? this._exit : utc;
        return WorldRecordJson.Portal(utc, enter, exit, settled, this._from, this._landing ?? this._firstAfterExit, this._via);
    }
}
