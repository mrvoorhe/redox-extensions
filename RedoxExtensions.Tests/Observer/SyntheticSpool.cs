#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace RedoxExtensions.Tests.Observer;

/// <summary>
/// Game clients that don't exist: writes the spool files four recording clients would, line by line, on a clock the test
/// moves.  Shaped like the real data of 2026-12: two clients farm one dungeon each (a few spawn points, a respawn about
/// every 2 s), two hunt over a wide area (hundreds of spawn points, some with several monsters), and now and then a client
/// restarts under a new pid.  The same seed gives the same files.
/// </summary>
internal sealed class SyntheticSpool
{
    private sealed record Point(string Cell, string Lb, int Gx, int Gy, double X, double Y, double Z, string[] Names, int Level);

    private sealed class Client
    {
        public int Pid;
        public bool Farm;
        public Point[] Points = Array.Empty<Point>();
        public int At;
        public double Owed;
        public string? Place;
        public string? Path;
        public DateTime Day;
    }

    private static readonly string[] Species = { "Drudge", "Grievver", "Olthoi", "Rabbit", "Tusker", "Mosswart", "Banderling", "Golem" };

    private readonly string _dir;
    private readonly Random _rnd;
    private readonly List<Client> _clients = new();
    private int _nextPid = 1000;
    private int _nextId = 1;

    public DateTime Now { get; private set; }
    public long Mobs { get; private set; }
    public int Files { get; private set; }

    /// <summary>Monsters a minute: about what a farming and a hunting client recorded in game.</summary>
    public double FarmPerMinute { get; init; } = 30;
    public double HuntPerMinute { get; init; } = 40;

    /// <summary>Hours between restarts of one client.</summary>
    public double RestartHours { get; init; } = 8;

    public SyntheticSpool(string dir, DateTime start, int seed = 1, int huntLandblocks = 60)
    {
        _dir = dir;
        Now = start;
        _rnd = new Random(seed);
        foreach (var lb in new[] { 0x5766, 0x01A3 })
            _clients.Add(new Client
            {
                Farm = true,
                Points = Enumerable.Range(0, 12).Select(i => new Point($"{lb:X4}{0x110 + i:X4}", $"{lb:X4}", 0, 0, 10 + i * 15, -20, -6, new[] { "Farm Golem" }, 420)).ToArray(),
            });
        for (var h = 0; h < 2; h++)
        {
            var points = new List<Point>();
            for (var b = 0; b < huntLandblocks; b++)
            {
                var lb = $"{0x40 + b % 8 + h * 32:X2}{0x50 + b / 8:X2}";
                for (var p = 0; p < 30; p++)
                {
                    double x = 6 + p % 6 * 30 + _rnd.NextDouble() * 8, y = 6 + p / 6 * 36 + _rnd.NextDouble() * 8;
                    int gx = (int)(x / 24), gy = (int)(y / 24);
                    var name = Species[_rnd.Next(Species.Length)];
                    points.Add(new Point($"{lb}{gx * 8 + gy + 1:X4}", lb, gx, gy, x, y, 20, _rnd.Next(4) == 0 ? new[] { name, name + " Elder" } : new[] { name }, 60 + b));
                }
            }

            _clients.Add(new Client { Points = points.ToArray() });
        }

        foreach (var c in _clients) c.Pid = _nextPid++;
    }

    private static string T(DateTime t) => t.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
    private static string N(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>Moves the clock and writes what the clients saw in that time.</summary>
    public void Advance(TimeSpan by)
    {
        Now += by;
        foreach (var c in _clients)
        {
            if (_rnd.NextDouble() < by.TotalHours / RestartHours)
            {
                c.Pid = _nextPid++;
                c.Path = null;
                c.Place = null;
            }

            var sb = new StringBuilder();
            if (c.Path == null || c.Day != Now.Date)
            {
                c.Day = Now.Date;
                c.Path = Path.Combine(_dir, $"{Now:yyyy-MM-dd}.{c.Pid}.jsonl");
                c.Place = null;
                Files++;
                sb.Append($"{{\"v\":1,\"type\":\"session\",\"t\":\"{T(Now)}\",\"event\":\"start\",\"recorder\":\"1.1.0\",\"pid\":{c.Pid},\"server\":\"Test\"}}\n");
            }

            c.Owed += (c.Farm ? FarmPerMinute : HuntPerMinute) * by.TotalMinutes;
            for (; c.Owed >= 1; c.Owed--)
            {
                var p = c.Farm ? c.Points[_rnd.Next(c.Points.Length)] : c.Points[c.At++ % c.Points.Length];
                var place = c.Farm ? p.Lb : $"{p.Lb} {p.Gx} {p.Gy}";
                if (place != c.Place)
                {
                    c.Place = place;
                    sb.Append($"{{\"v\":1,\"type\":\"visit\",\"t\":\"{T(Now)}\",\"lb\":\"{p.Lb}\",\"indoor\":{(c.Farm ? "true" : "false")},\"enter\":\"{T(Now)}\",\"leave\":null," +
                              $"\"cells\":[{(c.Farm ? $"\"{p.Cell}\"" : "")}],\"grid\":[{(c.Farm ? "" : $"[{p.Gx},{p.Gy}]")}]}}\n");
                }

                var name = p.Names[p.Names.Length > 1 && _rnd.Next(4) == 0 ? 1 : 0];
                var still = _rnd.Next(4) != 0;
                double Jitter() => (_rnd.NextDouble() - 0.5) * (c.Farm ? 0.02 : 1.0);
                sb.Append($"{{\"v\":2,\"type\":\"mob\",\"t\":\"{T(Now.AddSeconds(-2))}\",\"id\":{_nextId++},\"wcid\":{name.Length * 100},\"name\":\"{name}\"," +
                          $"\"at\":{{\"cell\":\"{p.Cell}\",\"x\":{N(p.X + Jitter())},\"y\":{N(p.Y + Jitter())},\"z\":{N(p.Z)}}},\"heading\":90.0,\"level\":{p.Level}," +
                          $"\"species\":\"{name.Split(' ')[0]}\",\"gameHour\":{N(Now.TimeOfDay.TotalSeconds / 476.25 % 16)},\"still\":{(still ? "true" : "false")}}}\n");
                Mobs++;
            }

            if (sb.Length > 0) Spool.Append(c.Path, sb.ToString());
        }
    }
}
