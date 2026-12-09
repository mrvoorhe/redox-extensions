using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

using RedoxExtensions.Nav;

namespace RedoxExtensions.AgentCli;

/// <summary>One object from the bridge's <c>world</c> command; <c>Id</c> is its object id (a number in the JSON), 0 when unknown.</summary>
internal sealed record WorldObject(string Name, string Class, WorldPoint At, double Distance, uint Id = 0);

/// <summary>Lists the objects around the character (<c>world --class ... --near N</c>).  The bridge in rectl, a fake in the tests.</summary>
internal interface IWorldQuery
{
    /// <summary>Objects of the given <c>ObjectClass</c> names within <paramref name="nearMeters"/>, closest first; null when the bridge failed.</summary>
    IReadOnlyList<WorldObject> Query(IReadOnlyList<string> classes, double nearMeters);
}

/// <summary>Sends one in-game command through the bridge's <c>exec</c> (<c>rectl exec</c>).  A fake in the tests.</summary>
internal interface IGameCommands
{
    /// <summary>True when the bridge accepted the command.</summary>
    bool Exec(string text);
}

/// <summary>What <see cref="WorldObstacles"/> found around the character.</summary>
internal sealed class WorldSnapshot
{
    public List<AvoidCircle> Hard { get; } = new();

    public List<AvoidCircle> Soft { get; } = new();

    public List<WorldObject> Portals { get; } = new();

    /// <summary>The height of each soft circle's object, where the bridge gave one (indoor keep-outs need it: a
    /// dungeon has floors above each other).</summary>
    public Dictionary<AvoidCircle, double> Z { get; } = new();
}

/// <summary>
/// Turns <c>world</c> results into circles to plan round (Plan-MeshWalking 6.6): live portals are hard circles of
/// <see cref="PortalRadius"/> (not the <c>--into-portal</c> target), NPCs are soft circles (bend only), monsters are
/// soft circles only when <c>--obstacles</c> lists Monster.  An overlay avoid entry's <c>Names</c> is a template: a live
/// object with one of those names gets a circle of that entry's radius and hardness.
/// </summary>
internal sealed class WorldObstacles
{
    public const double PortalRadius = 4.0;
    public const double NpcRadius = 1.2;
    public const double MonsterRadius = 1.5;
    public const double OwnPortalMeters = 15.0;

    private readonly IWorldQuery _world;
    private readonly NavData _data;
    private readonly HashSet<string> _classes;

    public WorldObstacles(IWorldQuery world, NavData data, IEnumerable<string> classes)
    {
        this._world = world;
        this._data = data;
        this._classes = new HashSet<string>(classes.Where(c => c.Length > 0), StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsName(string name, params string[] names) => names.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>One <c>world</c> request around <paramref name="at"/>; null when it failed (keep what you had).</summary>
    public WorldSnapshot Fetch(WorldPoint at, WorldPoint? intoPortal, double radius = 120)
    {
        var templates = this._data.StaticAvoids.Where(a => a.Names.Count > 0).ToList();
        var classes = new List<string> { "Portal" };
        foreach (var c in this._classes)
            classes.Add(c);
        if (templates.Count > 0)
            foreach (var c in new[] { "Npc", "Monster" })
                if (!classes.Contains(c, StringComparer.OrdinalIgnoreCase))
                    classes.Add(c);

        var objects = this._world.Query(classes, radius);
        if (objects == null)
            return null;

        var snapshot = new WorldSnapshot();
        foreach (var o in objects)
        {
            var templated = false;
            foreach (var area in templates)
            {
                if (!area.Names.Any(n => string.Equals(n, o.Name, StringComparison.OrdinalIgnoreCase)))
                    continue;
                templated = true;
                (area.Hard ? snapshot.Hard : snapshot.Soft).Add(new AvoidCircle(o.At.X, o.At.Y, area.Radius, AvoidKind.Static, o.Name, area.Hard));
            }

            if (IsName(o.Class, "Portal"))
            {
                snapshot.Portals.Add(o);
                if (intoPortal is { } goal && o.At.FlatDistanceTo(goal) <= OwnPortalMeters)
                    continue;
                snapshot.Hard.Add(new AvoidCircle(o.At.X, o.At.Y, PortalRadius, AvoidKind.Portal, o.Name, true));
            }
            else if (!templated && IsName(o.Class, "Npc") && this._classes.Contains("Npc"))
            {
                var circle = new AvoidCircle(o.At.X, o.At.Y, NpcRadius, AvoidKind.Npc, o.Name, false);
                snapshot.Soft.Add(circle);
                if (o.At.HasZ)
                    snapshot.Z[circle] = o.At.Z;
            }
            else if (!templated && IsName(o.Class, "Monster") && this._classes.Contains("Monster"))
            {
                var circle = new AvoidCircle(o.At.X, o.At.Y, MonsterRadius, AvoidKind.Monster, o.Name, false);
                snapshot.Soft.Add(circle);
                if (o.At.HasZ)
                    snapshot.Z[circle] = o.At.Z;
            }
        }

        return snapshot;
    }

    /// <summary>The nearest world object of class Portal within <paramref name="meters"/> of <paramref name="goal"/>.</summary>
    public static WorldObject PortalAt(IEnumerable<WorldObject> objects, WorldPoint goal, double meters = 5) =>
        objects.Where(o => IsName(o.Class, "Portal") && o.At.FlatDistanceTo(goal) <= meters)
            .OrderBy(o => o.At.FlatDistanceTo(goal)).FirstOrDefault();

    /// <summary>A key for telling circles apart between two fetches.</summary>
    public static string Key(AvoidCircle c) => $"{c.Kind}|{c.Label}|{Math.Round(c.X)}|{Math.Round(c.Y)}";
}
