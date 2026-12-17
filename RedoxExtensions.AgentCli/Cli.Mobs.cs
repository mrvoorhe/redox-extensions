using System;
using System.Linq;

using RedoxExtensions.Nav;

namespace RedoxExtensions.AgentCli;

/// <summary>
/// rectl mobs ...: offline queries on the monster spawn spots (the mono repo's docs/design/MonsterRecorder.md §7).  No
/// game needed, except <c>near --char &lt;Char&gt;</c>, which asks that character's bridge for the position.
/// </summary>
public partial class Cli
{
    /// <summary>The arguments after <c>mobs</c>, as typed: the options are the query's own (see
    /// <see cref="MonsterSpawns.Usage"/>), so rectl's option table doesn't see them.</summary>
    private int Mobs(string[] args)
    {
        if (args.Length == 0 || args[0] is "help" or "-h" or "--help")
        {
            this._out.WriteLine(MonsterSpawns.Usage);
            return args.Length == 0 ? ExitUsage : ExitOk;
        }

        return MonsterSpawns.Run(args, this._out, this._err, name => this._getEnv(name), null, this.CharacterNav);
    }

    private (double Ew, double Ns) CharacterNav(string character)
    {
        var locator = new InstanceLocator(InstanceLocator.ResolveDirectory(null, this._getEnv), this._isAlive);
        var instance = locator.Select(character, null, out var error) ?? throw new ArgumentException(error);
        using var client = Connect(instance, DefaultWaitTimeoutMs);
        if (!this.TryReadPose(client, out var pose, out _))
            throw new NavDataException($"could not read {instance.Character}'s position");
        var nav = WorldPoint.FromCell(pose.Landcell, pose.X, pose.Y, pose.Z).ToNav();
        return (nav.Ew, nav.Ns);
    }
}
