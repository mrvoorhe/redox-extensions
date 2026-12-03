using System.Globalization;
using RynthCore.Plugin.RynthNav;

namespace RedoxExtensions.Nav;

public readonly record struct NavPoint(double Ew, double Ns, double ZNav = double.NaN)
{
    public WorldPoint ToWorld() => WorldPoint.FromNav(Ew, Ns, ZNav);

    public string Format() => NavCoords.Fmt(Ns, Ew);

    public static bool TryParse(string s, out NavPoint p)
    {
        p = default;
        if (string.IsNullOrWhiteSpace(s))
            return false;

        if (s.IndexOfAny(new[] { 'N', 'S', 'E', 'W', 'n', 's', 'e', 'w' }) >= 0)
        {
            if (!NavCoords.TryParseLoc(s, out var ns, out var ew))
                return false;
            p = new NavPoint(ew, ns);
            return true;
        }

        var parts = s.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2
            || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var e)
            || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
            return false;
        p = new NavPoint(e, n);
        return true;
    }
}

public readonly record struct WorldPoint(double X, double Y, double Z = double.NaN)
{
    public const double MetersPerNavUnit = 240.0;
    public const double Origin = 24468.0;
    public const double LandblockMeters = 192.0;

    public static WorldPoint FromNav(double ew, double ns, double zNav = double.NaN) =>
        new(ew * MetersPerNavUnit + Origin, ns * MetersPerNavUnit + Origin, zNav * MetersPerNavUnit);

    public static WorldPoint FromCell(uint landcell, double x, double y, double z) =>
        new(((landcell >> 24) & 0xFF) * LandblockMeters + x, ((landcell >> 16) & 0xFF) * LandblockMeters + y, z);

    public CellPos ToOutdoorCell()
    {
        var lb = Landblock;
        var x = X - (lb >> 8) * LandblockMeters;
        var y = Y - (lb & 0xFF) * LandblockMeters;
        var cell = (int)(x / 24.0) * 8 + (int)(y / 24.0) + 1;
        return new CellPos(((uint)lb << 16) | (uint)cell, x, y, Z);
    }

    public NavPoint ToNav() => new((X - Origin) / MetersPerNavUnit, (Y - Origin) / MetersPerNavUnit, Z / MetersPerNavUnit);

    public bool HasZ => !double.IsNaN(Z);

    public ushort Landblock
    {
        get
        {
            var lx = (int)Math.Floor(X / LandblockMeters);
            var ly = (int)Math.Floor(Y / LandblockMeters);
            return lx is >= 0 and <= 255 && ly is >= 0 and <= 255 ? (ushort)((lx << 8) | ly) : (ushort)0xFFFF;
        }
    }

    public double FlatDistanceTo(WorldPoint o) => Math.Sqrt((X - o.X) * (X - o.X) + (Y - o.Y) * (Y - o.Y));

    public double DistanceTo(WorldPoint o)
    {
        var flat = FlatDistanceTo(o);
        return HasZ && o.HasZ ? Math.Sqrt(flat * flat + (Z - o.Z) * (Z - o.Z)) : flat;
    }

    public WorldPoint Offset(double headingDeg, double meters)
    {
        var h = headingDeg * Math.PI / 180.0;
        return this with { X = X + Math.Sin(h) * meters, Y = Y + Math.Cos(h) * meters };
    }
}

public readonly record struct CellPos(uint Landcell, double X, double Y, double Z)
{
    public bool IsIndoor => Cells.IsIndoor(Landcell);

    public ushort Landblock => Cells.Landblock(Landcell);

    public WorldPoint ToWorld() => WorldPoint.FromCell(Landcell, X, Y, Z);

    public NavPoint ToNav() => ToWorld().ToNav();

    public string Format() => string.Create(CultureInfo.InvariantCulture, $"{Landcell:X8} {X:F2} {Y:F2} {Z:F2}");
}

public static class Cells
{
    public static bool IsIndoor(uint landcell) => (landcell & 0xFFFF) >= 0x100;

    public static ushort Landblock(uint landcell) => (ushort)(landcell >> 16);
}
