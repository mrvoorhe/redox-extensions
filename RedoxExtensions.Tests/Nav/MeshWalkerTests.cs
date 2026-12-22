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
        return new MeshWalker(data, planner ?? data.CreatePlanner(), game, steerer, game, options ?? new MeshWalkOptions(), null, game, game);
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

        var above = Walker(data, new FakeGame(52, 55, 90), new MeshWalkOptions { GoalZ = -12 }).Run(new[] { P(58, 55) });
        Assert.That(above.Outcome, Is.EqualTo("wrongFloor"), "over the goal's floor is not at the goal");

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

        var result = Walker(data, game, new MeshWalkOptions { Replans = 0 }).Run(new[] { P(150, 20) });

        Assert.That(result.Outcome, Is.EqualTo("stuck"));
        var leg = result.Legs.Single();
        Assert.That(leg.Hint, Does.StartWith("stuck at ew"));
        Assert.That(leg.Hint, Does.Contain("moved"));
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
        Assert.That(leg.Distance, Is.EqualTo(280).Within(0.1), "how far the goal is from where he stands");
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

    // ---- Stuck handling (6.3) ----

    private static SyntheticWorld OpenWorld() => SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 180, 192));

    /// <summary>The wall world with a 12 m bridge, so a portal circle across it leaves no way round.</summary>
    private static SyntheticWorld NarrowBridgeWorld() => SyntheticWorld.Bake(
        SyntheticWorld.Floor(0, 0, 180, 192), SyntheticWorld.Floor(204, 0, 384, 192), SyntheticWorld.Floor(180, 90, 204, 102));

    private static void AddNarrowBridgeWalls(FakeGame game)
    {
        game.Walls.AddRange(new[]
        {
            new FakeGame.Wall(180, 0, 180, 90), new FakeGame.Wall(204, 0, 204, 90), new FakeGame.Wall(180, 90, 204, 90),
            new FakeGame.Wall(180, 102, 180, 192), new FakeGame.Wall(204, 102, 204, 192), new FakeGame.Wall(180, 102, 204, 102),
        });
    }

    private static string Describe(MeshWalkResult result) => string.Join("; ", result.Legs.Select(l => $"{l.Outcome} {l.Hint} blocked={l.Blocked.Count} tries={l.Tries}"));

    [Test]
    public void AHiddenWallGivesAStuckEventABlockedSpotAnUnstickAndAReplanThenArrives()
    {
        using var world = OpenWorld();
        using var data = world.Open();
        var game = new FakeGame(20, 20, 90);
        game.Walls.Add(new FakeGame.Wall(100, 18, 100, 22));  // a 4 m fence the mesh knows nothing about

        var result = Walker(data, game).Run(new[] { P(150, 20) });

        var leg = result.Legs.Single();
        Assert.That(result.Outcome, Is.Null, Describe(result));
        Assert.That(leg.Outcome, Is.EqualTo("arrived"));
        Assert.That(game.Collisions, Is.GreaterThan(0), "it did meet the fence");
        Assert.That(leg.Blocked, Has.Count.InRange(1, 2));
        Assert.That(leg.Blocked[0].Kind, Is.EqualTo("blocked"));
        Assert.That(leg.Blocked[0].At.X, Is.GreaterThan(98), "marked ahead of the character");
        Assert.That(leg.Tries, Is.InRange(1, 2));
        Assert.That(leg.Replans, Is.InRange(1, 2));
        Assert.That(game.Commands, Is.Empty);
        Assert.That(Distance(game, P(150, 20)), Is.LessThanOrEqualTo(1.5));
    }

    [Test]
    public void AStuckStraightFallbackStepsAsideAndGoesStraightOnAgain()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 100, 100));
        using var data = world.Open();
        var game = new FakeGame(20, 20, 90);
        game.Walls.Add(new FakeGame.Wall(125, 18, 125, 22));  // off the mesh, in the straight walk's way

        var result = Walker(data, game).Run(new[] { P(160, 20) });

        var leg = result.Legs.Single();
        Assert.That(leg.Outcome, Is.EqualTo("arrived"), Describe(result));
        Assert.That(leg.Fallback, Is.EqualTo("nomesh"));
        Assert.That(leg.Blocked, Has.Count.InRange(1, 2));
        Assert.That(leg.Replans, Is.Zero, "no mesh to plan on: straight again, not a replan");
    }

    [Test]
    public void AClosedDoorGetsOneExecAndThenItArrives()
    {
        using var world = OpenWorld();
        using var data = world.Open();
        var game = new FakeGame(20, 20, 90);
        var wall = new FakeGame.Wall(100, 0, 100, 192);
        game.Walls.Add(wall);
        game.Doors.Add(new FakeGame.Door(100, 20, wall));

        var result = Walker(data, game).Run(new[] { P(150, 20) });

        var leg = result.Legs.Single();
        Assert.That(leg.Outcome, Is.EqualTo("arrived"), Describe(result));
        Assert.That(game.Commands, Is.EqualTo(new[] { "/ub usel Door" }));
        Assert.That(leg.DoorsUsed, Is.EqualTo(1));
        Assert.That(leg.Blocked, Is.Empty, "a door is not marked");
        Assert.That(leg.Tries, Is.Zero, "and is not a try");
        Assert.That(leg.Replans, Is.Zero);
    }

    [Test]
    public void ADoorThatDoesNotOpenIsTriedTwiceThenMarked()
    {
        using var world = OpenWorld();
        using var data = world.Open();
        var wall = new FakeGame.Wall(100, 0, 100, 192);
        var locked = new FakeGame(20, 20, 90) { ExecOk = false };  // a locked door: the wall stays
        locked.Walls.Add(wall);
        locked.Doors.Add(new FakeGame.Door(100, 20, wall));

        var result = Walker(data, locked).Run(new[] { P(150, 20) });

        var leg = result.Legs.Single();
        Assert.That(result.Outcome, Is.EqualTo("stuck"), Describe(result));
        Assert.That(locked.Commands.Count(c => c == "/ub usel Door"), Is.EqualTo(2), "at most two door tries on the leg");
        Assert.That(leg.DoorsUsed, Is.EqualTo(2));
        Assert.That(leg.Blocked[0].Why, Is.EqualTo("door didn't open"));
    }

    [Test]
    public void DoorsOffNeverSendsTheDoorCommand()
    {
        using var world = OpenWorld();
        using var data = world.Open();
        var game = new FakeGame(20, 20, 90);
        var wall = new FakeGame.Wall(100, 0, 100, 192);
        game.Walls.Add(wall);
        game.Doors.Add(new FakeGame.Door(100, 20, wall));

        var result = Walker(data, game, new MeshWalkOptions { Doors = false }).Run(new[] { P(150, 20) });

        Assert.That(result.Outcome, Is.EqualTo("stuck"));
        Assert.That(game.Commands, Is.Empty);
    }

    [Test]
    public void APermanentBlockEndsStuckAfterFourTriesWithNoMoreThanFourBlockedSpots()
    {
        using var world = OpenWorld();
        using var data = world.Open();
        var game = new FakeGame(20, 20, 90);
        game.Walls.Add(new FakeGame.Wall(100, 0, 100, 192));

        var result = Walker(data, game).Run(new[] { P(150, 20) });

        var leg = result.Legs.Single();
        Assert.That(result.Outcome, Is.EqualTo("stuck"), Describe(result));
        Assert.That(leg.Tries, Is.EqualTo(4));
        Assert.That(leg.Blocked, Has.Count.LessThanOrEqualTo(4));
        Assert.That(leg.Hint, Does.Contain("stuck at ew").And.Contain("4 tries used").And.Contain("last blocked"));
        Assert.That(game.Held, Is.False);
        Assert.That(game.Now, Is.LessThan(60000), "gives up rather than flailing");
    }

    [Test]
    public void ReplansIsConfigurable()
    {
        using var world = OpenWorld();
        using var data = world.Open();
        var game = new FakeGame(20, 20, 90);
        game.Walls.Add(new FakeGame.Wall(100, 0, 100, 192));

        var result = Walker(data, game, new MeshWalkOptions { Replans = 2 }).Run(new[] { P(150, 20) });

        Assert.That(result.Outcome, Is.EqualTo("stuck"));
        Assert.That(result.Legs.Single().Tries, Is.EqualTo(2));
        Assert.That(result.Legs.Single().Blocked, Has.Count.EqualTo(2));
    }

    /// <summary>A line of body-blockers across the open world at x = 100.</summary>
    private static void AddMonsterLine(FakeGame game, string cls)
    {
        for (var y = 0.0; y <= 192; y += 2)
            game.Things.Add(new FakeGame.Thing("Desert Corpse", cls, 100, y, 1.2));
    }

    [Test]
    public void MonstersBodyBlockingEndWithTheHintAndNoFlailing()
    {
        using var world = OpenWorld();
        using var data = world.Open();
        var game = new FakeGame(20, 20, 90);
        AddMonsterLine(game, "Monster");

        var result = Walker(data, game).Run(new[] { P(150, 20) });

        var leg = result.Legs.Single();
        Assert.That(result.Outcome, Is.EqualTo("stuck"), Describe(result));
        Assert.That(result.Succeeded, Is.False);
        Assert.That(leg.Hint, Does.Contain("monsters body-blocking; turn combat on"));
        Assert.That(leg.Tries, Is.LessThanOrEqualTo(4));
        Assert.That(leg.Blocked, Is.Not.Empty);
        Assert.That(leg.Blocked.All(b => b.Kind == "monster"), Is.True);
        Assert.That(game.Commands, Is.Empty, "rectl never turns combat on itself");
        var json = Cli.MeshResultJson(result, data, data.Location, new List<(double Ew, double Ns)> { (0, 0) });
        Assert.That(json["hint"].GetValue<string>(), Does.Contain("turn combat on"));
    }

    [Test]
    public void AMonsterBlockExpiresAfterTwentySeconds()
    {
        using var world = OpenWorld();
        using var data = world.Open();
        var game = new FakeGame(20, 20, 90);
        AddMonsterLine(game, "Monster");

        var walker = Walker(data, game, new MeshWalkOptions { Replans = 1 });
        var result = walker.Run(new[] { P(150, 20) });

        Assert.That(result.Outcome, Is.EqualTo("stuck"));
        var spot = result.Legs.Single().Blocked.Single();
        Assert.That(spot.Kind, Is.EqualTo("monster"));
        game.Advance(21000);
        var again = walker.PlanOnly(new[] { P(150, 20) });
        Assert.That(again.Legs.Single().Plan.Status, Is.EqualTo(PathStatus.Ok), "plans once the spot has expired");
        Assert.That(again.Legs.Single().Corners.Count, Is.EqualTo(2), "straight: nothing is marked any more");
    }

    [Test]
    public void ANpcIsASoftObstacleByDefaultAndTheWalkGoesRoundIt()
    {
        using var world = OpenWorld();
        using var data = world.Open();
        var game = new FakeGame(20, 20, 90);
        game.Things.Add(new FakeGame.Thing("Town Crier", "Npc", 100, 20, 0.8));

        var result = Walker(data, game).Run(new[] { P(150, 20) });

        var leg = result.Legs.Single();
        Assert.That(leg.Outcome, Is.EqualTo("arrived"), Describe(result));
        Assert.That(game.Collisions, Is.Zero, "bent round the NPC from the start");
        Assert.That(leg.Replans, Is.Zero);
        Assert.That(leg.Blocked, Is.Empty);
        Assert.That(game.WorldQueries.First().Classes, Is.EqualTo("Portal,Npc"));
        Assert.That(leg.Corners.Count, Is.GreaterThan(2));
    }

    [Test]
    public void MonstersAreIgnoredByDefaultAndAvoidedWhenAsked()
    {
        using var world = OpenWorld();
        using var data = world.Open();

        var ignored = new FakeGame(20, 20, 90);
        ignored.Things.Add(new FakeGame.Thing("Drudge", "Monster", 100, 20, 0.8));
        var no = Walker(data, ignored).Run(new[] { P(150, 20) });
        Assert.That(no.Legs.Single().Corners.Count, Is.EqualTo(2), "a straight path: the monster is not planned round");
        Assert.That(ignored.WorldQueries.First().Classes, Is.EqualTo("Portal,Npc"));

        var asked = new FakeGame(20, 20, 90);
        asked.Things.Add(new FakeGame.Thing("Drudge", "Monster", 100, 20, 0.8));
        var yes = Walker(data, asked, new MeshWalkOptions { Obstacles = new[] { "Npc", "Monster" } }).Run(new[] { P(150, 20) });
        Assert.That(yes.Outcome, Is.Null, Describe(yes));
        Assert.That(asked.Collisions, Is.Zero);
        Assert.That(yes.Legs.Single().Corners.Count, Is.GreaterThan(2));
        Assert.That(asked.WorldQueries.First().Classes, Is.EqualTo("Portal,Npc,Monster"));
    }

    [Test]
    public void ANpcThatBlocksIsMarkedAsNpcAndBecomesASoftObstacle()
    {
        using var world = OpenWorld();
        using var data = world.Open();
        var game = new FakeGame(20, 20, 90);
        game.Things.Add(new FakeGame.Thing("Town Crier", "Npc", 100, 20, 0.8));

        var result = Walker(data, game, new MeshWalkOptions { Obstacles = Array.Empty<string>() }).Run(new[] { P(150, 20) });

        var leg = result.Legs.Single();
        Assert.That(leg.Outcome, Is.EqualTo("arrived"), Describe(result));
        Assert.That(leg.Blocked[0].Kind, Is.EqualTo("npc"));
        Assert.That(leg.Tries, Is.InRange(1, 2));
    }

    // ---- Dynamic obstacles (6.6) and the portal policy (7) ----

    [Test]
    public void ALivePortalIsAHardCircleThePlanGoesRound()
    {
        using var world = OpenWorld();
        using var data = world.Open();
        var game = new FakeGame(20, 20, 90);
        game.Portals.Add(new FakeGame.Portal(100, 20, 1.5, 100, 170, "Lugian Portal", WalkIn: false, CanUse: false));

        var result = Walker(data, game).Run(new[] { P(150, 20) });

        var leg = result.Legs.Single();
        Assert.That(leg.Outcome, Is.EqualTo("arrived"), Describe(result));
        Assert.That(leg.Corners.Count, Is.GreaterThan(2));
        Assert.That(leg.Corners.All(c => c.At.FlatDistanceTo(new WorldPoint(100, 20)) >= 3.5), Is.True);
    }

    [Test]
    public void ANewPortalNearTheRestOfThePathPlansAgain()
    {
        using var world = OpenWorld();
        using var data = world.Open();
        var game = new FakeGame(20, 20, 90);
        game.At(2500, () => game.Portals.Add(new FakeGame.Portal(110, 20, 1.5, 100, 170, "Lugian Portal", WalkIn: false, CanUse: false)));

        var result = Walker(data, game).Run(new[] { P(150, 20) });

        var leg = result.Legs.Single();
        Assert.That(leg.Outcome, Is.EqualTo("arrived"), Describe(result));
        Assert.That(leg.Replans, Is.GreaterThanOrEqualTo(1));
        Assert.That(leg.Corners.All(c => c.At.FlatDistanceTo(new WorldPoint(110, 20)) >= 3.5), Is.True);
        Assert.That(game.WorldQueries.Count, Is.GreaterThanOrEqualTo(2));
    }

    [Test]
    public void NoWayRoundALivePortalFallsBackAndIsReportedOrIsRefusedWhenStrict()
    {
        using var world = NarrowBridgeWorld();
        using var data = world.Open();

        var avoid = new FakeGame(120, 96, 90);
        AddNarrowBridgeWalls(avoid);
        avoid.Portals.Add(new FakeGame.Portal(192, 96, 1.5, 100, 170, "Bridge Portal", WalkIn: false, CanUse: false));
        var walked = Walker(data, avoid).Run(new[] { P(330, 96) });
        Assert.That(walked.Legs.Single().PortalFellBack, Is.True, Describe(walked));
        Assert.That(walked.Legs.Single().Plan.FellBack, Is.True);
        var json = Cli.MeshResultJson(walked, data, data.Location, new List<(double Ew, double Ns)> { (0, 0) });
        Assert.That(json["portalFellBack"].GetValue<bool>(), Is.True);
        Assert.That(json["mesh"]["legs"][0]["portalFellBack"].GetValue<bool>(), Is.True);

        var strict = new FakeGame(120, 96, 90);
        AddNarrowBridgeWalls(strict);
        strict.Portals.Add(new FakeGame.Portal(192, 96, 1.5, 100, 170, "Bridge Portal", WalkIn: false, CanUse: false));
        var refused = Walker(data, strict, new MeshWalkOptions { Portals = PortalPolicy.Strict }).Run(new[] { P(330, 96) });
        Assert.That(refused.Outcome, Is.EqualTo("noMesh"), Describe(refused));
        Assert.That(refused.Legs.Single().Hint, Does.Contain("portal"));
        Assert.That(strict.KeysPressed, Is.Empty, "never walks a straight line through it");
    }

    [Test]
    public void PortalPolicyOffIgnoresLivePortals()
    {
        using var world = OpenWorld();
        using var data = world.Open();
        var game = new FakeGame(20, 20, 90);
        game.Portals.Add(new FakeGame.Portal(100, 20, 1.5, 100, 170, "Lugian Portal", WalkIn: false, CanUse: false));

        var result = Walker(data, game, new MeshWalkOptions { Portals = PortalPolicy.Off }).Run(new[] { P(150, 20) });

        Assert.That(result.Legs.Single().Corners.Count, Is.EqualTo(2));
    }

    private static MeshWalkResult IntoPortal(NavData data, FakeGame game, PortalUse use, int? replans = null)
    {
        var options = new MeshWalkOptions { IntoPortal = true, PortalUse = use };
        return Walker(data, game, options).Run(new[] { P(150, 20) });
    }

    private static FakeGame PortalGame(bool walkIn, bool canUse, double startX = 20)
    {
        var game = new FakeGame(startX, 20, 90);
        game.Portals.Add(new FakeGame.Portal(150, 20, 1.2, 20, 170, "Test Gate", walkIn, canUse));
        return game;
    }

    [Test]
    public void IntoPortalWalkInTeleportsWithNoUse()
    {
        using var world = OpenWorld();
        using var data = world.Open();
        var game = PortalGame(walkIn: true, canUse: true);

        var result = IntoPortal(data, game, PortalUse.Auto);

        Assert.That(result.Outcome, Is.EqualTo("teleported"), Describe(result));
        Assert.That(result.Succeeded, Is.True);
        var leg = result.Legs.Single();
        Assert.That(leg.PortalEntry, Is.EqualTo("walk"));
        Assert.That(leg.PortalUses, Is.Zero);
        Assert.That(game.Commands, Is.Empty);
    }

    [Test]
    public void IntoPortalWalkThenUseWhenWalkingInDoesNotTrigger()
    {
        using var world = OpenWorld();
        using var data = world.Open();
        var game = PortalGame(walkIn: false, canUse: true);

        var result = IntoPortal(data, game, PortalUse.Auto);

        Assert.That(result.Outcome, Is.EqualTo("teleported"), Describe(result));
        var leg = result.Legs.Single();
        Assert.That(leg.PortalEntry, Is.EqualTo("walk+use"));
        Assert.That(leg.PortalUses, Is.EqualTo(1));
        Assert.That(game.Commands, Is.EqualTo(new[] { "/ub usel Test Gate" }), "the portal's exact name");
        Assert.That(game.WorldQueries.Any(q => q.Classes == "Portal" && q.Near == 15), Is.True);
    }

    [Test]
    public void IntoPortalUseFirstStopsWithinTwoMetersAndUsesIt()
    {
        using var world = OpenWorld();
        using var data = world.Open();
        var game = PortalGame(walkIn: true, canUse: true);  // walking in would work too, but it must stop at 2 m first
        game.UseRange = 3;

        var result = IntoPortal(data, game, PortalUse.First);

        Assert.That(result.Outcome, Is.EqualTo("teleported"), Describe(result));
        var leg = result.Legs.Single();
        Assert.That(leg.PortalEntry, Is.EqualTo("use"));
        Assert.That(leg.PortalUses, Is.EqualTo(1));
        Assert.That(game.Commands, Is.EqualTo(new[] { "/ub usel Test Gate" }));
    }

    [Test]
    public void IntoPortalUseRetriesOnceThenPortalNoTeleport()
    {
        using var world = OpenWorld();
        using var data = world.Open();
        var game = new FakeGame(20, 20, 90);  // no portal there at all

        var result = IntoPortal(data, game, PortalUse.First);

        Assert.That(result.Outcome, Is.EqualTo("portalNoTeleport"));
        Assert.That(result.Succeeded, Is.False);
        Assert.That(result.Legs.Single().PortalUses, Is.Zero, "no portal object near the goal: nothing to use");
        Assert.That(result.Legs.Single().Hint, Does.Contain("no portal object"));

        var stubborn = PortalGame(walkIn: false, canUse: false);
        var failed = IntoPortal(data, stubborn, PortalUse.First);
        Assert.That(failed.Outcome, Is.EqualTo("portalNoTeleport"));
        Assert.That(failed.Legs.Single().PortalUses, Is.EqualTo(2), "one retry");
        Assert.That(stubborn.Commands.Count(c => c == "/ub usel Test Gate"), Is.EqualTo(2));
    }

    [Test]
    public void IntoPortalAutoWalksInUsesNudgesAndUsesOnceMoreThenFails()
    {
        using var world = OpenWorld();
        using var data = world.Open();
        var game = PortalGame(walkIn: false, canUse: false);

        var result = IntoPortal(data, game, PortalUse.Auto);

        Assert.That(result.Outcome, Is.EqualTo("portalNoTeleport"), Describe(result));
        var leg = result.Legs.Single();
        Assert.That(leg.PortalUses, Is.EqualTo(2), "use, nudge, use once more");
        Assert.That(leg.PortalEntry, Is.EqualTo("walk+use"));
        Assert.That(game.Held, Is.False);
    }

    [Test]
    public void IntoPortalNeverOnlyWalksInAndNudges()
    {
        using var world = OpenWorld();
        using var data = world.Open();

        var usable = PortalGame(walkIn: false, canUse: true);
        var fails = IntoPortal(data, usable, PortalUse.Never);
        Assert.That(fails.Outcome, Is.EqualTo("portalNoTeleport"), Describe(fails));
        Assert.That(usable.Commands, Is.Empty, "never uses it");

        var walkable = PortalGame(walkIn: true, canUse: false);
        var works = IntoPortal(data, walkable, PortalUse.Never);
        Assert.That(works.Outcome, Is.EqualTo("teleported"));
        Assert.That(works.Legs.Single().PortalEntry, Is.EqualTo("walk"));
        Assert.That(walkable.Commands, Is.Empty);
    }

    [Test]
    public void StuckWithinThreeMetersOfALandscapePortalUsesItAtOnce()
    {
        using var world = OpenWorld();
        using var data = world.Open();
        var game = PortalGame(walkIn: false, canUse: true);
        game.Walls.Add(new FakeGame.Wall(147.5, 0, 147.5, 60));  // 2.5 m short of it, unseen by the mesh

        var result = IntoPortal(data, game, PortalUse.Auto);

        Assert.That(result.Outcome, Is.EqualTo("teleported"), Describe(result));
        var leg = result.Legs.Single();
        Assert.That(leg.PortalEntry, Is.EqualTo("walk+use"));
        Assert.That(leg.PortalUses, Is.EqualTo(1));
        Assert.That(leg.Blocked, Is.Empty, "no blocked spot: the stuck was the portal");
    }

    [Test]
    public void TheIntoPortalTargetIsNotAnAvoidCircle()
    {
        using var world = OpenWorld();
        using var data = world.Open();
        var game = PortalGame(walkIn: false, canUse: true);

        var result = IntoPortal(data, game, PortalUse.Auto);

        Assert.That(result.Legs.Single().Corners.Count, Is.EqualTo(2), "straight in: the portal 5 m from the goal isn't planned round");
        Assert.That(result.Legs.Single().PortalFellBack, Is.False);
    }

    [Test]
    public void TheJsonCarriesPortalEntryUsesTriesAndHints()
    {
        using var world = OpenWorld();
        using var data = world.Open();
        var game = PortalGame(walkIn: false, canUse: true);
        var result = IntoPortal(data, game, PortalUse.Auto);
        var nav = P(150, 20).ToNav();

        var json = Cli.MeshResultJson(result, data, data.Location, new List<(double Ew, double Ns)> { (nav.Ew, nav.Ns) });

        Assert.That(json["teleported"].GetValue<bool>(), Is.True);
        var leg = json["mesh"]["legs"][0];
        Assert.That(leg["portalEntry"].GetValue<string>(), Is.EqualTo("walk+use"));
        Assert.That(leg["portalUses"].GetValue<int>(), Is.EqualTo(1));
        Assert.That(leg["tries"].GetValue<int>(), Is.Zero);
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
