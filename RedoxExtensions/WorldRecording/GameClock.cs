using System;
using System.Runtime.InteropServices;

namespace RedoxExtensions.WorldRecording;

/// <summary>
/// The in-game time of day.  An AC day has 16 hours of 476.25 game ticks (seconds) each: 7620 s, about 2 h 7 min of
/// real time.  The client keeps the current tick count as a double at 0x008379A8 (UtilityBelt's DerethTime tool reads
/// the same address); tick 0 is 8 hours and 210 ticks into a day.  Hours 4 to 12 (Dawnsong to Warmtide-and-Half) are
/// day, the rest night, as UtilityBelt's <c>IsDay</c>.
/// </summary>
public static class GameClock
{
    public const double TicksPerHour = 476.25;
    public const double HoursPerDay = 16;
    public const double TicksPerDay = TicksPerHour * HoursPerDay;

    private const int TicksAddress = 0x008379A8;

    /// <summary>The hour of the day, 0 up to (not including) 16, for a game tick count.</summary>
    public static double HourOf(double ticks)
    {
        var t = (ticks - 210 + TicksPerHour * 8) % TicksPerDay;
        if (t < 0)
            t += TicksPerDay;
        return t / TicksPerHour;
    }

    /// <summary>The hour rounded down to one decimal (never 16.0), as the <c>mob</c> record writes it.</summary>
    public static double Round(double hour) => Math.Min(Math.Floor(hour * 10) / 10, 15.9);

    /// <summary>The current hour from the client's memory, or null when it can't be read (game thread or any).</summary>
    public static double? CurrentHour()
    {
        try
        {
            var ticks = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(new IntPtr(TicksAddress)));
            if (double.IsNaN(ticks) || double.IsInfinity(ticks) || ticks <= 0)
                return null;
            return Round(HourOf(ticks));
        }
        catch (Exception)
        {
            return null;
        }
    }
}
