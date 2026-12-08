using System;
using System.Collections.Generic;

namespace RedoxExtensions.WorldRecording;

/// <summary>
/// Tracks the player's visits.  A visit starts when the landblock changes or the player moves between outdoors and
/// indoors, is written every <see cref="FlushInterval"/> while it lasts (with everything since its start) and once
/// when it ends.  Not thread-safe.
/// </summary>
public sealed class VisitTracker
{
    public static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(60);
    public const double GridMeters = 24.0;

    private bool _open;
    private uint _landblock;
    private bool _indoor;
    private DateTime _enter;
    private DateTime _lastWrite;
    private readonly SortedDictionary<string, bool> _cells = new SortedDictionary<string, bool>(StringComparer.Ordinal);
    private readonly SortedDictionary<long, int[]> _grid = new SortedDictionary<long, int[]>();

    /// <summary>Visits started (this session).</summary>
    public int Started { get; private set; }

    public bool IsOpen => this._open;

    /// <summary>
    /// Feeds one position sample (null when the player has none) and returns the records to write: the ended visit
    /// when the player moved to another, and the periodic record of the open visit.
    /// </summary>
    public List<Dictionary<string, object>> Sample(DateTime utc, Pos pos)
    {
        var records = new List<Dictionary<string, object>>();
        if (pos != null && pos.Cell != 0)
        {
            if (this._open && (pos.Landblock != this._landblock || pos.Indoor != this._indoor))
            {
                records.Add(this.Record(utc, true));
                this._open = false;
            }

            if (!this._open)
                this.Begin(utc, pos);

            this.Add(pos);
        }

        if (this._open && utc - this._lastWrite >= FlushInterval)
        {
            records.Add(this.Record(utc, false));
            this._lastWrite = utc;
        }

        return records;
    }

    /// <summary>Ends the open visit (at portal enter, logout or turning recording off).  Null when none is open.</summary>
    public Dictionary<string, object> End(DateTime utc)
    {
        if (!this._open)
            return null;

        var record = this.Record(utc, true);
        this._open = false;
        return record;
    }

    private void Begin(DateTime utc, Pos pos)
    {
        this._open = true;
        this._landblock = pos.Landblock;
        this._indoor = pos.Indoor;
        this._enter = utc;
        this._lastWrite = utc;
        this._cells.Clear();
        this._grid.Clear();
        this.Started++;
    }

    private void Add(Pos pos)
    {
        if (pos.Indoor)
        {
            this._cells[pos.CellHex] = true;
            return;
        }

        var gx = (int)Math.Floor(pos.X / GridMeters);
        var gy = (int)Math.Floor(pos.Y / GridMeters);
        this._grid[((long)gx << 32) | (uint)gy] = new[] { gx, gy };
    }

    private Dictionary<string, object> Record(DateTime utc, bool ended)
    {
        var cells = this._indoor ? new List<string>(this._cells.Keys) : new List<string>();
        var grid = new List<int[]>();
        if (!this._indoor)
            grid.AddRange(this._grid.Values);

        return WorldRecordJson.Visit(utc, this._landblock.ToString("X4"), this._indoor, this._enter, ended ? utc : (DateTime?)null, cells, grid);
    }
}
