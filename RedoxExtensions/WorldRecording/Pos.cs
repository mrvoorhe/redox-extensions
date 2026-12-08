using System;
using System.Collections.Generic;
using System.Globalization;

namespace RedoxExtensions.WorldRecording;

/// <summary>A position as the spool records it: the full landcell and landblock-local metres.</summary>
public sealed class Pos
{
    public Pos(uint cell, double x, double y, double z)
    {
        this.Cell = cell;
        this.X = x;
        this.Y = y;
        this.Z = z;
    }

    public uint Cell { get; }
    public double X { get; }
    public double Y { get; }
    public double Z { get; }

    public uint Landblock => this.Cell >> 16;

    /// <summary>Indoor means the cell's low word is at least 0x0100 (a building or dungeon cell).</summary>
    public bool Indoor => (this.Cell & 0xFFFF) >= 0x0100;

    public static Pos FromLandcell(int landcell, double x, double y, double z) => new Pos(unchecked((uint)landcell), x, y, z);

    public string CellHex => this.Cell.ToString("X8", CultureInfo.InvariantCulture);

    public string LandblockHex => this.Landblock.ToString("X4", CultureInfo.InvariantCulture);

    /// <summary>Metres between two positions, or <see cref="double.MaxValue"/> when they are in different landblocks.</summary>
    public double DistanceTo(Pos other)
    {
        if (other == null || other.Landblock != this.Landblock)
            return double.MaxValue;

        var dx = this.X - other.X;
        var dy = this.Y - other.Y;
        var dz = this.Z - other.Z;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    public static double Round2(double value)
    {
        var r = Math.Round(value, 2, MidpointRounding.AwayFromZero);
        return r == 0 ? 0.0 : r;
    }

    public Dictionary<string, object> ToJson() => new Dictionary<string, object>
    {
        ["cell"] = this.CellHex,
        ["x"] = Round2(this.X),
        ["y"] = Round2(this.Y),
        ["z"] = Round2(this.Z),
    };
}
