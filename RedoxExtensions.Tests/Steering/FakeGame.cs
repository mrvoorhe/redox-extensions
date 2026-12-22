using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

using RedoxExtensions.AgentCli;
using RedoxExtensions.Nav;

namespace RedoxExtensions.Tests.Steering;

/// <summary>
/// A simulated character on virtual time for <see cref="KeySteerer"/> and <see cref="MeshWalker"/>: a kinematic model
/// (11.5 m/s with a 300 ms speed-up, 130 degrees a second, keys held as leases like the plugin holds them), walls
/// as segments it can't cross (a blocked move is what "stuck" looks like), pose jumps for teleports, portals that
/// teleport on walk-in, on <c>/ub usel &lt;name&gt;</c> or both, doors that open on <c>/ub usel Door</c>, and NPCs and
/// monsters as discs.  It answers <c>world</c> queries and takes <c>exec</c> commands.  World meters, like Pose.WorldX/WorldY.
/// </summary>
internal sealed class FakeGame : IPoseSource, IKeyPresser, IWalkClock, IWorldQuery, IGameCommands
{
    public const string Forward = "DIK_W";
    public const string TurnLeft = "DIK_A";
    public const string TurnRight = "DIK_D";

    public readonly record struct Wall(double X1, double Y1, double X2, double Y2);

    /// <summary>A portal: <c>WalkIn</c> teleports on entering the radius, <c>CanUse</c> on <c>/ub usel Name</c> from within <see cref="UseRange"/>.</summary>
    public readonly record struct Portal(double X, double Y, double Radius, double ToX, double ToY, string Name = "Portal", bool WalkIn = true, bool CanUse = true, uint Id = 0, uint? ToCell = null);

    /// <summary>An NPC or monster (<c>Class</c> Npc or Monster); with a <c>BlockRadius</c> it is a disc the character can't enter.</summary>
    public readonly record struct Thing(string Name, string Class, double X, double Y, double BlockRadius = 0);

    /// <summary>A door that is a wall until <c>/ub usel &lt;Name&gt;</c> from within 5 m; a use on an open door closes it again
    /// (toggle), and with a <c>ResetMs</c> an open door closes by itself that long after it was opened (the real ones, ~30 s).
    /// <c>Id</c> 0 gets one from its place in <see cref="Doors"/> (see <see cref="IdOf"/>).</summary>
    public sealed record Door(double X, double Y, Wall Closes, string Name = "Door", uint Id = 0, int ResetMs = 0);

    /// <summary>The id <c>world</c> shows for a door.</summary>
    public uint IdOf(Door door) => door.Id != 0 ? door.Id : 0x7A000000u + (uint)(this.Doors.IndexOf(door) + 1);

    /// <summary>The door is shut: its wall is in place.</summary>
    public bool IsClosed(Door door) => this.Walls.Contains(door.Closes);

    /// <summary>How near the character must be for a use to reach a portal or door.</summary>
    public double UseRange { get; set; } = 12;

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

    /// <summary>The low half of the landcell when the character is indoors (0x0100 or more); null = outdoor cell 1.</summary>
    public uint? IndoorCell { get; set; }

    /// <summary>Virtual milliseconds.</summary>
    public long Now { get; private set; }

    public double Speed { get; set; } = 11.5;

    public double TurnDegreesPerSecond { get; set; } = 130;

    public int SpeedUpMs { get; set; } = 300;

    public List<Wall> Walls { get; } = new();

    public List<Portal> Portals { get; } = new();

    public List<Thing> Things { get; } = new();

    public List<Door> Doors { get; } = new();

    /// <summary>Every command sent through <see cref="Exec"/>.</summary>
    public List<string> Commands { get; } = new();

    /// <summary>The names of the doors <see cref="Exec"/> was told to use, in order.</summary>
    public List<string> Uses { get; } = new();

    /// <summary>Every <c>world</c> query: the classes and the distance.</summary>
    public List<(string Classes, double Near)> WorldQueries { get; } = new();

    /// <summary>What <see cref="Exec"/> answers.</summary>
    public bool ExecOk { get; set; } = true;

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

    /// <summary>Moves the character now.  <paramref name="cell"/>: 0 = outdoors, else the indoor cell; null leaves it.</summary>
    public void Teleport(double x, double y, uint? cell = null)
    {
        this.X = x;
        this.Y = y;
        if (cell is { } c)
            this.IndoorCell = c == 0 ? null : c;
    }

    private readonly List<(long At, Action Do)> _scheduled = new();

    /// <summary>Runs <paramref name="action"/> once the virtual clock reaches <paramref name="at"/> (a portal that appears, say).</summary>
    public void At(long at, Action action) => this._scheduled.Add((at, action));

    public bool Held => this._leases.Any(l => l.Value > this.Now);

    public void Sleep(int ms) => this.Advance(ms);

    public JsonObject Press(string key, int holdMs)
    {
        this.KeysPressed.Add(key);
        if (this.RefuseWith != null)
            return this.RefuseWith;
        if (!this.Active(key))
            this._dropped.Remove(key);
        this._leases[key] = this.Now + holdMs;
        return null;
    }

    public void Release(IEnumerable<string> keys)
    {
        foreach (var key in keys)
        {
            this._leases.Remove(key);
            this._dropped.Remove(key);
        }
    }

    /// <summary>The game drops the motions of the keys held now, as when it moves him itself: a renewed press does nothing
    /// until the key has been up.</summary>
    public void DropHeldKeys() => this._dropped.UnionWith(this._leases.Keys.Where(this.Active));

    private readonly HashSet<string> _dropped = new();
    private bool Moves(string key) => this.Active(key) && !this._dropped.Contains(key);

    public IReadOnlyList<WorldObject> Query(IReadOnlyList<string> classes, double nearMeters)
    {
        this.WorldQueries.Add((string.Join(",", classes), nearMeters));
        bool Wanted(string cls) => classes.Any(c => string.Equals(c, cls, StringComparison.OrdinalIgnoreCase));
        double Dist(double x, double y) => Math.Sqrt(Math.Pow(x - this.X, 2) + Math.Pow(y - this.Y, 2));
        var all = new List<WorldObject>();
        if (Wanted("Portal"))
            all.AddRange(this.Portals.Select(p => new WorldObject(p.Name, "Portal", new WorldPoint(p.X, p.Y), Dist(p.X, p.Y), p.Id)));
        if (Wanted("Door"))
            all.AddRange(this.Doors.Select(d => new WorldObject(d.Name, "Door", new WorldPoint(d.X, d.Y), Dist(d.X, d.Y), this.IdOf(d))));
        all.AddRange(this.Things.Where(t => Wanted(t.Class)).Select(t => new WorldObject(t.Name, t.Class, new WorldPoint(t.X, t.Y), Dist(t.X, t.Y))));
        return all.Where(o => o.Distance <= nearMeters).OrderBy(o => o.Distance).ToList();
    }

    public bool Exec(string text)
    {
        this.Commands.Add(text);
        if (!this.ExecOk)
            return false;
        var useName = text.StartsWith("/ub usel ", StringComparison.Ordinal) ? text.Substring("/ub usel ".Length) : null;
        if (useName != null && this.Doors.Any(d => d.Name == useName))
        {
            this.Uses.Add(useName);
            var door = this.Doors.Where(d => d.Name == useName)
                .OrderBy(d => Math.Sqrt(Math.Pow(d.X - this.X, 2) + Math.Pow(d.Y - this.Y, 2))).First();
            if (Math.Sqrt(Math.Pow(door.X - this.X, 2) + Math.Pow(door.Y - this.Y, 2)) <= 5)
            {
                if (this.IsClosed(door))
                {
                    this.Walls.Remove(door.Closes);
                    if (door.ResetMs > 0)
                    {
                        this.At(this.Now + door.ResetMs, () =>
                        {
                            if (!this.IsClosed(door))
                                this.Walls.Add(door.Closes);
                        });
                    }
                }
                else
                {
                    this.Walls.Add(door.Closes);
                }
            }
        }
        else if (text.StartsWith("/ub usel ", StringComparison.Ordinal))
        {
            var name = text.Substring("/ub usel ".Length);
            var portal = this.Portals.FirstOrDefault(p => p.CanUse && p.Name == name
                && Math.Sqrt(Math.Pow(p.X - this.X, 2) + Math.Pow(p.Y - this.Y, 2)) <= this.UseRange);
            if (portal != default)
                this.Teleport(portal.ToX, portal.ToY, portal.ToCell);
        }

        return true;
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
        return new Cli.Pose((lbx << 24) | (lby << 16) | (this.IndoorCell ?? 1u), this.X - lbx * 192, this.Y - lby * 192, this.Z, heading);
    }

    public bool Active(string key) => this._leases.TryGetValue(key, out var end) && end > this.Now;

    public void Advance(int ms)
    {
        for (var left = ms; left > 0; left -= SubStepMs)
        {
            var dt = Math.Min(SubStepMs, left);
            foreach (var item in this._scheduled.Where(t => t.At <= this.Now + dt).ToList())
            {
                this._scheduled.Remove(item);
                item.Do();
            }

            foreach (var teleport in this._teleports.Where(t => t.At <= this.Now + dt).ToList())
            {
                this.X = teleport.X;
                this.Y = teleport.Y;
                this._teleports.Remove(teleport);
            }

            var turn = (this.Moves(TurnRight) ? 1 : 0) - (this.Moves(TurnLeft) ? 1 : 0);
            this.Heading += turn * this.TurnDegreesPerSecond * dt / 1000.0;

            if (this.Active(Forward))
            {
                this._forwardMs += dt;
                var speed = this.Speed * Math.Min(1.0, this._forwardMs / (double)Math.Max(1, this.SpeedUpMs));
                var h = this.Heading * Math.PI / 180;
                var nx = this.X + Math.Sin(h) * speed * dt / 1000.0;
                var ny = this.Y + Math.Cos(h) * speed * dt / 1000.0;
                if (this.Walls.Any(w => Crosses(this.X, this.Y, nx, ny, w))
                    || this.Things.Any(t => t.BlockRadius > 0 && Math.Sqrt(Math.Pow(t.X - nx, 2) + Math.Pow(t.Y - ny, 2)) < t.BlockRadius))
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
            var portal = this.Portals.FirstOrDefault(p => p.WalkIn && Math.Sqrt(Math.Pow(p.X - this.X, 2) + Math.Pow(p.Y - this.Y, 2)) <= p.Radius);
            if (portal != default)
                this.Teleport(portal.ToX, portal.ToY, portal.ToCell);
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
