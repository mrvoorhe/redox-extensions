using System;
using System.Collections.Generic;

namespace RedoxExtensions.WorldRecording;

/// <summary>
/// Tracks the player's visits.  A visit starts when the landblock changes or the player moves between outdoors and
/// indoors, is written (with everything since its start) within <see cref="NewPlaceInterval"/> of reaching a grid
/// square or cell it hadn't written yet, at least every <see cref="FlushInterval"/> while it lasts, and once when it ends.
/// The quick write keeps the Observer's coverage.json (rectl nav scout) up to date while a character walks.
/// Not thread-safe.
/// </summary>
public sealed class VisitTracker
{
    public static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(60);

    /// <summary>A visit that reached a new square or cell is written this long after its last write at the earliest.</summary>
    public static readonly TimeSpan NewPlaceInterval = TimeSpan.FromSeconds(5);
    public const double GridMeters = 24.0;

    private bool _open;
    private uint _landblock;
    private bool _indoor;
    private DateTime _enter;
    private DateTime _lastWrite;
    private bool _unwritten;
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

        var since = utc - this._lastWrite;
        if (this._open && (since >= FlushInterval || (this._unwritten && since >= NewPlaceInterval)))
        {
            records.Add(this.Record(utc, false));
            this._lastWrite = utc;
            this._unwritten = false;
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
        this._unwritten = false;
        this._cells.Clear();
        this._grid.Clear();
        this.Started++;
    }

    private void Add(Pos pos)
    {
        if (pos.Indoor)
        {
            if (!this._cells.ContainsKey(pos.CellHex))
            {
                this._cells[pos.CellHex] = true;
                this._unwritten = true;
            }

            return;
        }

        var gx = (int)Math.Floor(pos.X / GridMeters);
        var gy = (int)Math.Floor(pos.Y / GridMeters);
        var key = ((long)gx << 32) | (uint)gy;
        if (!this._grid.ContainsKey(key))
        {
            this._grid[key] = new[] { gx, gy };
            this._unwritten = true;
        }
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
