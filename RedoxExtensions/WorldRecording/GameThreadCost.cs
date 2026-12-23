using System;
using System.Diagnostics;
using System.Globalization;

namespace RedoxExtensions.WorldRecording;

/// <summary>Adds up the time monster recording takes on the game thread, so <c>/re worldrec mobs</c> can say whether it is
/// what slows a client down.  Any thread.</summary>
public sealed class GameThreadCost
{
    private readonly object _lock = new object();
    private readonly double _ticksPerMs;
    private long _calls, _ticks, _worst;

    public GameThreadCost(double ticksPerSecond = 0) => this._ticksPerMs = (ticksPerSecond > 0 ? ticksPerSecond : Stopwatch.Frequency) / 1000.0;

    /// <summary>Counts one call that began at <paramref name="started"/> (<see cref="Stopwatch.GetTimestamp"/>).</summary>
    public void Add(long started, long ended)
    {
        var ticks = Math.Max(0, ended - started);
        lock (this._lock)
        {
            this._calls++;
            this._ticks += ticks;
            this._worst = Math.Max(this._worst, ticks);
        }
    }

    public long Calls { get { lock (this._lock) return this._calls; } }
    public double TotalMs { get { lock (this._lock) return this._ticks / this._ticksPerMs; } }
    public double WorstMs { get { lock (this._lock) return this._worst / this._ticksPerMs; } }

    public string Text() => this.Calls == 0
        ? "none yet"
        : string.Format(CultureInfo.InvariantCulture, "{0:0.0} ms in {1} calls, {2:0.00} ms the longest", this.TotalMs, this.Calls, this.WorstMs);
}
