using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

using RedoxExtensions.AgentCli;

namespace RedoxExtensions.Tests.Steering;

/// <summary>
/// A simulated character on virtual time for <see cref="KeySteerer"/> and <see cref="MeshWalker"/>: a kinematic model
/// (11.5 m/s with a 300 ms speed-up, 130 degrees a second, keys held as leases like the plugin holds them), walls
/// as segments it can't cross (a blocked move is what "stuck" looks like), pose jumps for teleports and portals that
/// teleport on walk-in.  World meters, like Pose.WorldX/WorldY.
/// </summary>
internal sealed class FakeGame : IPoseSource, IKeyPresser, IWalkClock
{
    public const string Forward = "DIK_W";
    public const string TurnLeft = "DIK_A";
    public const string TurnRight = "DIK_D";

    public readonly record struct Wall(double X1, double Y1, double X2, double Y2);

    public readonly record struct Portal(double X, double Y, double Radius, double ToX, double ToY);

    private const int SubStepMs = 10;

    private readonly Dictionary<string, long> _leases = new();
    private readonly List<(long At, double X, double Y)> _teleports = new();
    private long _forwardMs;

    public FakeGame(double x, double y, double heading, double z = 0)
    {
        this.X = x;
        this.Y = y;
        this.Heading = heading;
        this.Z = z;
    }

    public double X { get; private set; }

    public double Y { get; private set; }

    public double Z { get; set; }

    public double Heading { get; private set; }

    /// <summary>Virtual milliseconds.</summary>
    public long Now { get; private set; }

    public double Speed { get; set; } = 11.5;

    public double TurnDegreesPerSecond { get; set; } = 130;

    public int SpeedUpMs { get; set; } = 300;

    public List<Wall> Walls { get; } = new();

    public List<Portal> Portals { get; } = new();

    /// <summary>Moves the walls stopped.</summary>
    public int Collisions { get; private set; }

    public double Travelled { get; private set; }

    public List<string> KeysPressed { get; } = new();

    public int Reads { get; private set; }

    /// <summary>When set, the plugin refuses every press with this response.</summary>
    public JsonObject RefuseWith { get; set; }

    /// <summary>Stops answering pose reads (the bridge went away) once the clock passes this.</summary>
    public long? BridgeDiesAt { get; set; }

    public int ExitOnBridgeFailure { get; set; } = 1;

    public void TeleportAt(long at, double x, double y) => this._teleports.Add((at, x, y));

    public bool Held => this._leases.Any(l => l.Value > this.Now);

    public void Sleep(int ms) => this.Advance(ms);

    public JsonObject Press(string key, int holdMs)
    {
        this.KeysPressed.Add(key);
        if (this.RefuseWith != null)
            return this.RefuseWith;
        this._leases[key] = this.Now + holdMs;
        return null;
    }

    public void Release(IEnumerable<string> keys)
    {
        foreach (var key in keys)
            this._leases.Remove(key);
    }

    public bool TryRead(out Cli.Pose pose, out int exit)
    {
        exit = 0;
        pose = null;
        if (this.BridgeDiesAt is { } dies && this.Now >= dies)
        {
            exit = this.ExitOnBridgeFailure;
            return false;
        }

        this.Reads++;
        pose = this.Pose();
        return true;
    }

    public Cli.Pose Pose()
    {
        var lbx = (uint)Math.Floor(this.X / 192);
        var lby = (uint)Math.Floor(this.Y / 192);
        var heading = ((this.Heading % 360) + 360) % 360;
        return new Cli.Pose((lbx << 24) | (lby << 16) | 1, this.X - lbx * 192, this.Y - lby * 192, this.Z, heading);
    }

    public bool Active(string key) => this._leases.TryGetValue(key, out var end) && end > this.Now;

    public void Advance(int ms)
    {
        for (var left = ms; left > 0; left -= SubStepMs)
        {
            var dt = Math.Min(SubStepMs, left);
            foreach (var teleport in this._teleports.Where(t => t.At <= this.Now + dt).ToList())
            {
                this.X = teleport.X;
                this.Y = teleport.Y;
                this._teleports.Remove(teleport);
            }

            var turn = (this.Active(TurnRight) ? 1 : 0) - (this.Active(TurnLeft) ? 1 : 0);
            this.Heading += turn * this.TurnDegreesPerSecond * dt / 1000.0;

            if (this.Active(Forward))
            {
                this._forwardMs += dt;
                var speed = this.Speed * Math.Min(1.0, this._forwardMs / (double)Math.Max(1, this.SpeedUpMs));
                var h = this.Heading * Math.PI / 180;
                var nx = this.X + Math.Sin(h) * speed * dt / 1000.0;
                var ny = this.Y + Math.Cos(h) * speed * dt / 1000.0;
                if (this.Walls.Any(w => Crosses(this.X, this.Y, nx, ny, w)))
                {
                    this.Collisions++;
                }
                else
                {
                    this.Travelled += Math.Sqrt((nx - this.X) * (nx - this.X) + (ny - this.Y) * (ny - this.Y));
                    this.X = nx;
                    this.Y = ny;
                }
            }
            else
            {
                this._forwardMs = 0;
            }

            this.Now += dt;
            var portal = this.Portals.FirstOrDefault(p => Math.Sqrt(Math.Pow(p.X - this.X, 2) + Math.Pow(p.Y - this.Y, 2)) <= p.Radius);
            if (portal != default)
            {
                this.X = portal.ToX;
                this.Y = portal.ToY;
            }
        }
    }

    private static bool Crosses(double ax, double ay, double bx, double by, Wall w)
    {
        static double Cross(double ux, double uy, double vx, double vy) => ux * vy - uy * vx;
        var rx = bx - ax;
        var ry = by - ay;
        var sx = w.X2 - w.X1;
        var sy = w.Y2 - w.Y1;
        var denom = Cross(rx, ry, sx, sy);
        if (Math.Abs(denom) < 1e-12)
            return false;
        var t = Cross(w.X1 - ax, w.Y1 - ay, sx, sy) / denom;
        var u = Cross(w.X1 - ax, w.Y1 - ay, rx, ry) / denom;
        return t is >= 0 and <= 1 && u is >= 0 and <= 1;
    }
}
