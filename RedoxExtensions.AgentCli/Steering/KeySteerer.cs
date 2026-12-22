using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;

using RedoxExtensions.Nav;

namespace RedoxExtensions.AgentCli;

/// <summary>Presses and lets go of movement keys.  The bridge in rectl, a kinematic fake in the tests.</summary>
internal interface IKeyPresser
{
    /// <summary>Presses a key for a lease.  Returns the plugin's response if it refused, else null.</summary>
    JsonObject Press(string key, int holdMs);

    /// <summary>Lets go of keys now, best effort: the plugin's lease lets go of them anyway.</summary>
    void Release(IEnumerable<string> keys);
}

/// <summary>Reads where the character is.  On failure, <c>exit</c> is the exit code to end with.</summary>
internal interface IPoseSource
{
    bool TryRead(out Cli.Pose pose, out int exit);
}

internal enum SteerKind
{
    /// <summary>Keys are set for this poll: stuck-check, sleep one poll, read the pose, <see cref="KeySteerer.Observe"/>.</summary>
    Continue,

    /// <summary>Within the radius: a point before the last is passed, the last has stopped.</summary>
    Arrived,

    /// <summary>The last point is within the radius and the keys are up: let the character come to rest, read the pose, step again.</summary>
    Settle,

    /// <summary>The deadline passed.</summary>
    Timeout,

    /// <summary>The plugin refused a key; <see cref="SteerStep.Refusal"/> is its response.</summary>
    Refused,
}

/// <param name="Kind">What the caller does next.</param>
/// <param name="WantRun">The forward key was (re)pressed this poll: the stuck window only counts then.</param>
/// <param name="ForwardStarted">Forward went down this poll after being up: restart the stuck anchor.</param>
/// <param name="At">The clock reading the step used.</param>
/// <param name="Distance">Flat meters to the target from the pose given.</param>
/// <param name="Off">Degrees the target is off the heading, -180..180 (positive right).</param>
internal readonly record struct SteerStep(SteerKind Kind, bool WantRun, bool ForwardStarted, long At, double Distance, double Off,
    JsonObject Refusal = null);

/// <summary>
/// The key-lease steering of rectl go to, pulled out of it: every poll it decides which keys it wants down and presses
/// them for a lease sized to what's left, a turn for the degrees still off (at the measured turn rate), forward for the
/// meters left to the last point (at the measured speed).  The plugin lets go when a lease ends, so the stop lands
/// between polls rather than on the next one.  It runs while the target is within <see cref="Cli.RunMaxOffDegrees"/>
/// of the heading and turns in place past that.  The caller owns the poll loop: the sleep between polls, the pose read,
/// cancellation and stuck detection (<see cref="StuckWatch"/>).
/// </summary>
internal sealed class KeySteerer
{
    private readonly IKeyPresser _keys;
    private readonly string _forward;
    private readonly string _turnLeft;
    private readonly string _turnRight;
    private readonly Func<long> _now;
    private readonly Dictionary<string, long> _leases = new();  // key -> when its lease ends, on the clock
    private long _forwardSince = -1;
    private long _turnSince = -1;

    /// <summary>A turn key held this long without turning the character by 3 degrees is let go for a poll.  The plugin
    /// renews a held key without a new key down, so a turn the game has dropped (a use of a portal still pending took
    /// over his movement) would never start again.</summary>
    private const int DeadTurnMs = 700;
    private double _turnAnchor;
    private long _turnAnchorAt;

    public KeySteerer(IKeyPresser keys, string forward, string turnLeft, string turnRight, Stopwatch clock)
        : this(keys, forward, turnLeft, turnRight, () => clock.ElapsedMilliseconds)
    {
    }

    public KeySteerer(IKeyPresser keys, string forward, string turnLeft, string turnRight, Func<long> now)
    {
        this._keys = keys;
        this._forward = forward;
        this._turnLeft = turnLeft;
        this._turnRight = turnRight;
        this._now = now;
    }

    /// <summary>Meters a millisecond, measured while running; null until it has been.</summary>
    public double? Speed { get; private set; }

    /// <summary>Degrees a millisecond, measured while turning; null until it has been.</summary>
    public double? TurnRate { get; private set; }

    /// <summary>The forward lease is active.</summary>
    public bool Running => this.Active(this._forward);

    /// <summary>The heading the character had when forward was last pressed.</summary>
    public double LastDriveHeading { get; private set; }

    private bool Active(string key) => this._leases.TryGetValue(key, out var end) && end > this._now();

    private void Release(string key)
    {
        if (this._leases.Remove(key))
            this._keys.Release(new[] { key });
    }

    /// <summary>
    /// One poll: press and release keys toward <paramref name="target"/> (flat).  <paramref name="isLast"/> stops
    /// within <paramref name="radius"/>; before the last it runs through.  Arrived is within the radius plus what a poll
    /// of running covers (<paramref name="useLead"/>), or, for the last point, settled there.
    /// </summary>
    /// <param name="deadlineAt">Timeout once the clock passes this, checked after the arrival tests.</param>
    /// <param name="maxRunOff">Runs only while the target is within this many degrees of the heading; default today's
    /// 30, or 15 within 8 m of the last point.</param>
    public SteerStep Step(Cli.Pose pose, WorldPoint target, bool isLast, double radius, long deadlineAt = long.MaxValue,
        double? maxRunOff = null, bool useLead = true)
    {
        var now = this._now();
        var dx = target.X - pose.WorldX;
        var dy = target.Y - pose.WorldY;
        var distance = Math.Sqrt(dx * dx + dy * dy);
        var off = Cli.SignedAngle(Math.Atan2(dx, dy) * 180 / Math.PI - pose.Heading);
        var running = this.Active(this._forward);
        var lead = running && useLead ? (this.Speed ?? Cli.AssumedRunSpeed) * Cli.MovePollMs : 0;

        if (!isLast && distance <= radius + lead)
            return new SteerStep(SteerKind.Arrived, false, false, now, distance, off);
        if (isLast && distance <= radius + lead)
        {
            if (!running && !this._leases.Keys.Any(this.Active))
                return new SteerStep(SteerKind.Arrived, false, false, now, distance, off);
            foreach (var key in this._leases.Keys.ToList())
                this.Release(key);
            this._forwardSince = this._turnSince = -1;
            return new SteerStep(SteerKind.Settle, false, false, now, distance, off);
        }
        if (now > deadlineAt)
            return new SteerStep(SteerKind.Timeout, false, false, now, distance, off);

        // Turn: toward the target, for a lease that ends about when it faces it.
        var runLimit = maxRunOff ?? (isLast && distance < Cli.CloseMeters ? Cli.CloseRunMaxOffDegrees : Cli.RunMaxOffDegrees);
        var wantRun = Math.Abs(off) <= runLimit;
        var tolerance = wantRun ? Cli.SteerDegrees : Cli.TurnToleranceDegrees;
        var turnKey = Math.Abs(off) > tolerance ? (off > 0 ? this._turnRight : this._turnLeft) : null;
        foreach (var key in new[] { this._turnLeft, this._turnRight })
        {
            if (key != turnKey && this._leases.ContainsKey(key))
            {
                this.Release(key);
                this._turnSince = -1;
            }
        }
        if (turnKey == null || !this.Active(turnKey) || Math.Abs(Cli.SignedAngle(pose.Heading - this._turnAnchor)) >= 3)
        {
            this._turnAnchor = pose.Heading;
            this._turnAnchorAt = now;
        }
        else if (now - this._turnAnchorAt >= DeadTurnMs)
        {
            this.Release(turnKey);
            this._turnSince = -1;
            turnKey = null;
        }

        if (turnKey != null)
        {
            var lease = Math.Clamp((int)Math.Round((Math.Abs(off) - tolerance / 2) / (this.TurnRate ?? Cli.AssumedTurnRate)), Cli.MinLeaseMs, Cli.MoveLeaseMs);
            if (!this.Active(turnKey))
                this._turnSince = now;
            var response = this._keys.Press(turnKey, lease);
            if (response != null)
                return new SteerStep(SteerKind.Refused, wantRun, false, now, distance, off, response);
            this._leases[turnKey] = now + lease;
        }

        // Run: on through a point before the last, up to about the radius of the last.
        var forwardStarted = false;
        if (wantRun)
        {
            var lease = isLast ? (int)Math.Round((distance - radius / 2) / (this.Speed ?? Cli.AssumedRunSpeed)) : Cli.MoveLeaseMs;
            lease = Math.Clamp(lease, Cli.MinLeaseMs, Cli.MoveLeaseMs);
            if (!running)
            {
                this._forwardSince = now;
                forwardStarted = true;
            }
            this.LastDriveHeading = pose.Heading;
            var response = this._keys.Press(this._forward, lease);
            if (response != null)
                return new SteerStep(SteerKind.Refused, wantRun, forwardStarted, now, distance, off, response);
            this._leases[this._forward] = now + lease;
        }
        else if (this._leases.ContainsKey(this._forward))
        {
            this.Release(this._forward);
            this._forwardSince = -1;
        }

        return new SteerStep(SteerKind.Continue, wantRun, forwardStarted, now, distance, off);
    }

    /// <summary>Learns run speed and turn rate from two pose reads, once a key has been down past the speed-up.</summary>
    public void Observe(Cli.Pose before, long beforeAt, Cli.Pose after, long afterAt)
    {
        var dt = afterAt - beforeAt;
        if (dt > 0 && this._forwardSince >= 0 && beforeAt - this._forwardSince >= Cli.MeasureAfterMs && this.Active(this._forward))
        {
            var v = before.DistanceTo(after) / dt;
            if (v > 0.0005)
                this.Speed = this.Speed == null ? v : (this.Speed.Value + v) / 2;
        }
        if (dt > 0 && this._turnSince >= 0 && beforeAt - this._turnSince >= Cli.MeasureAfterMs
            && (this.Active(this._turnLeft) || this.Active(this._turnRight)))
        {
            var r = Math.Abs(Cli.SignedAngle(after.Heading - before.Heading)) / dt;
            if (r > 0.005)
                this.TurnRate = this.TurnRate == null ? r : (this.TurnRate.Value + r) / 2;
        }
    }

    /// <summary>Lets go of every key it holds.</summary>
    public void ReleaseAll()
    {
        if (this._leases.Count == 0)
            return;
        var keys = this._leases.Keys.ToList();
        this._leases.Clear();
        this._forwardSince = this._turnSince = -1;
        this._keys.Release(keys);
    }
}

/// <summary>Stuck: the character should be running but moved under <c>meters</c> in <c>windowMs</c>.</summary>
internal sealed class StuckWatch
{
    private readonly double _meters;
    private readonly int _windowMs;
    private Cli.Pose _anchor;
    private long _anchorAt;

    public StuckWatch(double meters, int windowMs)
    {
        this._meters = meters;
        this._windowMs = windowMs;
    }

    /// <summary>The pose it's measuring from; null while not running.</summary>
    public Cli.Pose Anchor => this._anchor;

    public int WindowMs => this._windowMs;

    /// <summary>Starts over, e.g. after a replan.</summary>
    public void Reset() => this._anchor = null;

    /// <summary>Returns true once running (<paramref name="wantRun"/>) has moved the character under the distance for the whole window.</summary>
    public bool Update(Cli.Pose pose, long now, bool wantRun, bool forwardStarted)
    {
        if (forwardStarted)
            this._anchor = null;
        if (!wantRun)
        {
            this._anchor = null;
            return false;
        }
        if (this._anchor == null || this._anchor.DistanceTo(pose) >= this._meters)
        {
            this._anchor = pose;
            this._anchorAt = now;
            return false;
        }
        return now - this._anchorAt > this._windowMs;
    }

    /// <summary>Meters moved since the anchor.</summary>
    public double Moved(Cli.Pose pose) => this._anchor?.DistanceTo(pose) ?? 0;
}
