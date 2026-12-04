using System;
using System.Collections.Generic;
using System.Linq;

using NUnit.Framework;

using RedoxExtensions.AgentCli;
using RedoxExtensions.Nav;
using RedoxExtensions.Tests.Steering;

namespace RedoxExtensions.Tests.Nav;

/// <summary>
/// The mesh walk against a simulated character (<see cref="FakeGame"/>) on made-up worlds baked with
/// <see cref="SyntheticWorld"/>: the walker, the planner and the key steering together, on virtual time.
/// </summary>
[TestFixture]
[Category("Nav")]
public class MeshWalkerTests
{
    private static WorldPoint P(double x, double y) => new(x, y);

    /// <summary>Two 180 m floors with a 40 m bridge between them; the fake game has the void edges as walls.</summary>
    private static SyntheticWorld WallWorld() => SyntheticWorld.Bake(
        SyntheticWorld.Floor(0, 0, 180, 192), SyntheticWorld.Floor(204, 0, 384, 192), SyntheticWorld.Floor(180, 76, 204, 116));

    private static void AddWallWorldWalls(FakeGame game)
    {
        game.Walls.AddRange(new[]
        {
            new FakeGame.Wall(180, 0, 180, 76), new FakeGame.Wall(204, 0, 204, 76), new FakeGame.Wall(180, 76, 204, 76),
            new FakeGame.Wall(180, 116, 180, 192), new FakeGame.Wall(204, 116, 204, 192), new FakeGame.Wall(180, 116, 204, 116),
        });
    }

    private static MeshWalker Walker(NavData data, FakeGame game, MeshWalkOptions options = null, IPathPlanner planner = null)
    {
        var steerer = new KeySteerer(game, FakeGame.Forward, FakeGame.TurnLeft, FakeGame.TurnRight, () => game.Now);
        return new MeshWalker(data, planner ?? data.CreatePlanner(), game, steerer, game, options ?? new MeshWalkOptions());
    }

    private static double Distance(FakeGame game, WorldPoint p) => Math.Sqrt(Math.Pow(game.X - p.X, 2) + Math.Pow(game.Y - p.Y, 2));

    [Test]
    public void ArrivesOnTheWallWorldWithNoStuckEvent()
    {
        using var world = WallWorld();
        using var data = world.Open();
        var game = new FakeGame(50, 20, 0);
        AddWallWorldWalls(game);

        var result = Walker(data, game).Run(new[] { P(330, 20) });

        Assert.That(result.Outcome, Is.Null, string.Join("; ", result.Legs.Select(l => l.Outcome + " " + l.Hint)));
        Assert.That(result.Succeeded, Is.True);
        var leg = result.Legs.Single();
        Assert.That(leg.Outcome, Is.EqualTo("arrived"));
        Assert.That(leg.Blocked, Is.Empty);
        Assert.That(leg.Plan.Status, Is.EqualTo(PathStatus.Ok));
        Assert.That(leg.Plan.Corners.Any(c => c.At.X is > 178 and < 206 && c.At.Y is > 75 and < 117), Is.True, "goes over the bridge");
        Assert.That(Distance(game, P(330, 20)), Is.LessThanOrEqualTo(1.5));
        Assert.That(game.Collisions, Is.Zero, "no scrapes against the walls");
        Assert.That(game.Held, Is.False);
        Assert.That(result.Speed, Is.Not.Null);
    }

    [Test]
    public void ViaPointsArePassedAndTheLastIsArrivedAt()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 180, 192));
        using var data = world.Open();
        var game = new FakeGame(20, 20, 90);

        var result = Walker(data, game).Run(new[] { P(100, 20), P(100, 120) });

        Assert.That(result.Legs.Select(l => l.Outcome), Is.EqualTo(new[] { "passed", "arrived" }));
        Assert.That(Distance(game, P(100, 120)), Is.LessThanOrEqualTo(1.5));
    }

    [Test]
    public void AnUnplannedTeleportEndsPortaled()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 180, 192));
        using var data = world.Open();
        var game = new FakeGame(20, 20, 90);
        game.TeleportAt(2000, 20, 20 + 120);

        var result = Walker(data, game).Run(new[] { P(150, 20) });

        Assert.That(result.Outcome, Is.EqualTo("portaled"));
        Assert.That(result.Succeeded, Is.False);
        Assert.That(game.Held, Is.False, "keys let go");
    }

    [Test]
    public void ARunIntoAPortalIsTeleportedWhenAskedAndPortaledWhenNot()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 180, 192));
        using var data = world.Open();

        var into = new FakeGame(20, 20, 90);
        into.Portals.Add(new FakeGame.Portal(150, 20, 1.5, 20, 170));
        var asked = Walker(data, into, new MeshWalkOptions { IntoPortal = true }).Run(new[] { P(150, 20) });
        Assert.That(asked.Outcome, Is.EqualTo("teleported"));
        Assert.That(asked.Succeeded, Is.True);

        var accident = new FakeGame(20, 20, 90);
        accident.Portals.Add(new FakeGame.Portal(150, 20, 1.5, 20, 170));
        var unasked = Walker(data, accident).Run(new[] { P(150, 20) });
        Assert.That(unasked.Outcome, Is.EqualTo("portaled"));
    }

    [Test]
    public void IntoPortalWithNothingThereEndsPortalNoTeleport()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 180, 192));
        using var data = world.Open();
        var game = new FakeGame(20, 20, 90);

        var result = Walker(data, game, new MeshWalkOptions { IntoPortal = true }).Run(new[] { P(100, 20) });

        Assert.That(result.Outcome, Is.EqualTo("portalNoTeleport"));
    }

    [Test]
    public void NoMeshAtTheGoalWalksStraightWithFallbackStraight()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 100, 100));
        using var data = world.Open();
        var game = new FakeGame(20, 20, 90);

        var result = Walker(data, game).Run(new[] { P(150, 20) });

        Assert.That(result.Outcome, Is.Null);
        var leg = result.Legs.Single();
        Assert.That(leg.Plan.Status, Is.EqualTo(PathStatus.NoMeshAtGoal));
        Assert.That(leg.Fallback, Is.EqualTo("nomesh"));
        Assert.That(Distance(game, P(150, 20)), Is.LessThanOrEqualTo(1.5));
    }

    [Test]
    public void NoMeshAtTheGoalFailsWithFallbackNone()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 100, 100));
        using var data = world.Open();
        var game = new FakeGame(20, 20, 90);

        var result = Walker(data, game, new MeshWalkOptions { FallbackStraight = false }).Run(new[] { P(150, 20) });

        Assert.That(result.Outcome, Is.EqualTo("noMesh"));
        Assert.That(result.Succeeded, Is.False);
        Assert.That(game.KeysPressed, Is.Empty, "never moved");
        Assert.That(result.Legs.Single().Fallback, Is.Null);
    }

    [Test]
    public void ADungeonStartFallsBackStraightAsIndoorOrFailsWithNone()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(50, 50, 60, 60));
        using var data = world.Open();

        var straight = new FakeGame(52, 55, 90);
        var walked = Walker(data, straight).Run(new[] { P(58, 55) });
        Assert.That(walked.Outcome, Is.Null);
        Assert.That(walked.Legs.Single().Fallback, Is.EqualTo("indoor"));

        var refused = new FakeGame(52, 55, 90);
        var none = Walker(data, refused, new MeshWalkOptions { FallbackStraight = false }).Run(new[] { P(58, 55) });
        Assert.That(none.Outcome, Is.EqualTo("indoor"));
        Assert.That(refused.KeysPressed, Is.Empty);
    }

    [Test]
    public void AStuckEventEndsTheWalkWithStuck()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 180, 192));
        using var data = world.Open();
        var game = new FakeGame(20, 20, 90);
        game.Walls.Add(new FakeGame.Wall(100, 0, 100, 192));  // a wall the mesh knows nothing about

        var result = Walker(data, game).Run(new[] { P(150, 20) });

        Assert.That(result.Outcome, Is.EqualTo("stuck"));
        var leg = result.Legs.Single();
        Assert.That(leg.Blocked, Has.Count.EqualTo(1));
        Assert.That(leg.Blocked[0].Why, Does.StartWith("stuck"));
        Assert.That(leg.Blocked[0].At.X, Is.GreaterThan(game.X), "marked ahead of the character");
        Assert.That(game.X, Is.EqualTo(100).Within(1.5));
        Assert.That(game.Collisions, Is.GreaterThan(0));
        Assert.That(game.Now, Is.LessThan(8000 + 1500), "80 m at 11.5 m/s, then noticed within about a second and a half of the wall");
        Assert.That(game.Held, Is.False);
    }

    [Test]
    public void ALegTimesOutOnItsOwnTimeLimit()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 180, 192));
        using var data = world.Open();
        var game = new FakeGame(10, 20, 90);

        var result = Walker(data, game, new MeshWalkOptions { LegTimeoutMs = 3000 }).Run(new[] { P(175, 20) });

        Assert.That(result.Outcome, Is.EqualTo("timeout"));
        Assert.That(game.Now, Is.InRange(3000, 3900));
        Assert.That(game.Held, Is.False);
    }

    [Test]
    public void TheAutomaticLegTimeoutIsAtLeastSixtySeconds()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 180, 192));
        using var data = world.Open();
        var game = new FakeGame(10, 20, 90) { Speed = 2 };  // wading

        var result = Walker(data, game).Run(new[] { P(175, 20) });

        Assert.That(result.Outcome, Is.EqualTo("timeout"));
        Assert.That(game.Now, Is.InRange(60000, 61500));
    }

    [Test]
    public void ANoLandPlanNeverWalks()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 180, 192));
        using var data = world.Open();
        var game = new FakeGame(20, 20, 90);

        var result = Walker(data, game, planner: new CannedPlanner(data.CreatePlanner(), new PathResult { Status = PathStatus.NoLand, Note = "other landmass" }))
            .Run(new[] { P(150, 20) });

        Assert.That(result.Outcome, Is.EqualTo("noLand"));
        Assert.That(game.KeysPressed, Is.Empty);
    }

    [Test]
    public void ADetourGuardPlanFailsUnlessTheDetourIsAllowed()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 180, 192));
        using var data = world.Open();
        var real = data.CreatePlanner();
        var flagged = real.FindPath(P(20, 20), P(120, 20), new PathOptions());
        var canned = new PathResult
        {
            Status = PathStatus.Ok, Corners = flagged.Corners, Length2D = 400, StraightDistance = 100, DetourGuardTripped = true, Mode = "direct",
        };

        var refused = new FakeGame(20, 20, 90);
        var no = Walker(data, refused, planner: new CannedPlanner(real, canned)).Run(new[] { P(120, 20) });
        Assert.That(no.Outcome, Is.EqualTo("detour"));
        Assert.That(refused.KeysPressed, Is.Empty);
        Assert.That(no.Legs.Single().Hint, Does.Contain("400"));

        var allowed = new FakeGame(20, 20, 90);
        var yes = Walker(data, allowed, new MeshWalkOptions { AllowDetour = true }, new CannedPlanner(real, canned)).Run(new[] { P(120, 20) });
        Assert.That(yes.Outcome, Is.Null);
    }

    [Test]
    public void APoseReadFailureEndsTheWalkAsABridgeFailureAndLetsGo()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 180, 192));
        using var data = world.Open();
        var game = new FakeGame(20, 20, 90) { BridgeDiesAt = 1000, ExitOnBridgeFailure = 7 };

        var result = Walker(data, game).Run(new[] { P(150, 20) });

        Assert.That(result.Outcome, Is.EqualTo("bridge"));
        Assert.That(result.BridgeExit, Is.EqualTo(7));
        Assert.That(game.Held, Is.False);
    }

    [Test]
    public void PlanOnlyGivesTheCornersOfTheOfflinePlannerAndMovesNowhere()
    {
        using var world = WallWorld();
        using var data = world.Open();
        var game = new FakeGame(50, 20, 0);
        var goal = P(330, 20);

        var plan = Walker(data, game).PlanOnly(new[] { goal });

        var offline = data.CreatePlanner().FindPath(new WorldPoint(50, 20, 0), goal, new PathOptions());
        Assert.That(plan.PlanOnly, Is.True);
        var leg = plan.Legs.Single();
        Assert.That(leg.Outcome, Is.EqualTo("planned"));
        Assert.That(leg.Plan.Corners.Count, Is.EqualTo(offline.Corners.Count));
        for (var i = 0; i < offline.Corners.Count; i++)
            Assert.That(leg.Plan.Corners[i].At.FlatDistanceTo(offline.Corners[i].At), Is.LessThan(0.1), "corner " + i);
        Assert.That(game.KeysPressed, Is.Empty);
        Assert.That(game.Now, Is.Zero);
    }

    [Test]
    public void TheJsonIsASupersetOfGoTosWithAMeshObject()
    {
        using var world = WallWorld();
        using var data = world.Open();
        var game = new FakeGame(50, 20, 0);
        AddWallWorldWalls(game);
        var result = Walker(data, game).Run(new[] { P(330, 20) });
        var nav = P(330, 20).ToNav();

        var json = Cli.MeshResultJson(result, data, data.Location, new List<(double Ew, double Ns)> { (nav.Ew, nav.Ns) });

        Assert.That(json["arrived"].GetValue<bool>(), Is.True);
        Assert.That(json["points"][0]["outcome"].GetValue<string>(), Is.EqualTo("arrived"));
        Assert.That(json["points"][0]["distance"].GetValue<double>(), Is.LessThanOrEqualTo(1.5));
        Assert.That(json["start"]["landcell"], Is.Not.Null);
        Assert.That(json["end"]["ew"], Is.Not.Null);
        Assert.That(json["ms"], Is.Not.Null);
        Assert.That(json["speed"], Is.Not.Null);
        var leg = json["mesh"]["legs"][0];
        Assert.That(leg["status"].GetValue<string>(), Is.EqualTo("ok"));
        Assert.That(leg["mode"].GetValue<string>(), Is.EqualTo("direct"));
        Assert.That(leg["corners"].AsArray().Count, Is.GreaterThanOrEqualTo(4));
        Assert.That(leg["corners"][0]["kind"].GetValue<string>(), Is.EqualTo("Start"));
        Assert.That(leg["replans"].GetValue<int>(), Is.Zero);
        Assert.That(leg["blocked"].AsArray(), Is.Empty);
        Assert.That(leg["fallback"], Is.Null);
        Assert.That(leg["detourGuard"].GetValue<bool>(), Is.False);
    }

    [Test]
    public void TeleportRuleIsAJumpOverFiftyMetersOrAFarLandblock()
    {
        var a = new Cli.Pose(0x7F7F0001, 10, 10, 0, 0);
        Assert.That(MeshWalker.IsTeleport(a, new Cli.Pose(0x7F7F0001, 40, 10, 0, 0), 50), Is.False);
        Assert.That(MeshWalker.IsTeleport(a, new Cli.Pose(0x7F7F0001, 70, 10, 0, 0), 50), Is.True);
        Assert.That(MeshWalker.IsTeleport(new Cli.Pose(0x7F7F0001, 100, 190, 0, 0), new Cli.Pose(0x7F800001, 100, 3, 0, 0), 50), Is.False, "next landblock over");
        Assert.That(MeshWalker.IsTeleport(a, new Cli.Pose(0x7D7F0001, 190, 10, 0, 0), 50), Is.True, "two landblocks over");
    }

    /// <summary>A planner that answers FindPath with a canned result and everything else with the real one.</summary>
    private sealed class CannedPlanner : IPathPlanner
    {
        private readonly IPathPlanner _real;
        private readonly PathResult _result;

        public CannedPlanner(IPathPlanner real, PathResult result)
        {
            this._real = real;
            this._result = result;
        }

        public PathResult FindPath(WorldPoint from, WorldPoint to, PathOptions options) => this._result;

        public RayResult Raycast(WorldPoint from, WorldPoint to) => this._real.Raycast(from, to);

        public bool WalkableStraight(WorldPoint from, WorldPoint to, IReadOnlyList<AvoidCircle> circles = null) => this._real.WalkableStraight(from, to, circles);

        public bool TrySnap(WorldPoint p, double reach, out WorldPoint ground) => this._real.TrySnap(p, reach, out ground);

        public IReadOnlyList<double> FloorsAt(double x, double y) => this._real.FloorsAt(x, y);

        public double WallDistance(WorldPoint ground, double max) => this._real.WallDistance(ground, max);

        public int TilesRead => this._real.TilesRead;
    }
}
