#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using NUnit.Framework;

using RedoxExtensions.AgentCli;
using RedoxExtensions.Nav;
using RedoxExtensions.Tests.Steering;

namespace RedoxExtensions.Tests.Nav;

/// <summary>
/// The walker's indoor branch (Plan-IndoorPathing 5.7) against a fake indoor planner: the goal is located in the
/// start's landblock, the indoor corners are followed without the mesh's look-ahead (a dungeon tile is a stub the mesh
/// calls open everywhere), and the walk's blocked spots and live portals go to the planner as keep-outs.
/// </summary>
[TestFixture]
[Category("Nav")]
[NonParallelizable] // IndoorPlanners.Current is process-wide
public class MeshWalkerIndoorTests
{
    private const ushort Lb = 0x0000;
    private const uint Room = 0x00000100;

    /// <summary>Plans a U: from the start 7 m east, north to the goal's y, then west to the goal.  Locates every point in cell 0100.</summary>
    private sealed class UPlanner : IIndoorPlanner
    {
        public List<(CellPos From, CellPos To, IndoorOptions Options)> Plans { get; } = new();

        public List<(WorldPoint P, ushort? Hint)> Locates { get; } = new();

        public bool IsDungeonLandblock(ushort landblock) => landblock == Lb;

        public bool IsDungeonCell(uint landcell) => (landcell & 0xFFFF) >= 0x100;

        public bool CanPlan(CellPos start, CellPos goal) => true;

        public PathResult FindPath(CellPos start, CellPos goal, IndoorOptions options)
        {
            this.Plans.Add((start, goal, options));
            var a = start.ToWorld();
            var b = goal.ToWorld();
            var corners = new List<PathCorner>
            {
                new(a, LegKind.Start, CornerKind.Start, start.Landcell),
                new(new WorldPoint(a.X + 7, a.Y, 0), LegKind.Mesh, CornerKind.Turn, Room),
                new(new WorldPoint(a.X + 7, b.Y, 0), LegKind.Mesh, CornerKind.Turn, Room),
                new(b with { Z = 0 }, LegKind.Mesh, CornerKind.Goal, goal.Landcell),
            };
            return new PathResult
            {
                Status = PathStatus.Ok, Mode = "indoor-fake", Corners = corners, Cells = new[] { Room },
                Length2D = a.FlatDistanceTo(corners[1].At) + corners[1].At.FlatDistanceTo(corners[2].At) + corners[2].At.FlatDistanceTo(b),
            };
        }

        public double? WalkCost(CellPos start, CellPos goal) => null;

        public CellPos? Locate(WorldPoint p, ushort? landblockHint, out bool ambiguous)
        {
            ambiguous = false;
            this.Locates.Add((p, landblockHint));
            return new CellPos(Room, p.X, p.Y, p.HasZ ? p.Z : 0);
        }

        public IReadOnlyList<(CellPos Inside, WorldPoint Outside)> OutdoorExits(ushort landblock) => Array.Empty<(CellPos, WorldPoint)>();
    }

    [TearDown]
    public void Unregister() => IndoorPlanners.Register(null);

    private static MeshWalker Walker(NavData data, FakeGame game, MeshWalkOptions? options = null)
    {
        var steerer = new KeySteerer(game, FakeGame.Forward, FakeGame.TurnLeft, FakeGame.TurnRight, () => game.Now);
        return new MeshWalker(data, data.CreatePlanner(), game, steerer, game, options ?? new MeshWalkOptions(), null, game, game);
    }

    /// <summary>A room with an inner wall ending at x = 95: from (90, 76) the goal (90, 84) is reached round its end.
    /// Every corner is within the mesh's 8 m look-ahead, and every short cut goes through the wall.</summary>
    private static readonly WorldPoint Goal = new(90, 84);

    private static FakeGame InTheRoom()
    {
        var game = new FakeGame(90, 76, 0) { IndoorCell = Room };
        game.Walls.Add(new FakeGame.Wall(20, 80, 95, 80));
        return game;
    }

    [Test]
    public void AnIndoorWalkFollowsTheIndoorCornersRoundTheWall()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 180, 192));
        using var data = world.Open();
        var planner = new UPlanner();
        IndoorPlanners.Register(planner);
        var game = InTheRoom();

        var result = Walker(data, game).Run(new[] { Goal });

        Assert.That(result.Outcome, Is.Null, string.Join("; ", result.Legs.Select(l => l.Outcome + " " + l.Hint)));
        var leg = result.Legs.Single();
        Assert.That(leg.Plan.Mode, Is.EqualTo("indoor-fake"));
        Assert.That(game.Collisions, Is.Zero, "no short cut through the wall: the stub mesh's look-ahead is off indoors");
        Assert.That(Math.Sqrt(Math.Pow(game.X - Goal.X, 2) + Math.Pow(game.Y - Goal.Y, 2)), Is.LessThanOrEqualTo(1.5));
        Assert.That(planner.Locates, Has.Count.GreaterThanOrEqualTo(1));
        Assert.That(planner.Locates[0].Hint, Is.EqualTo(Lb), "the goal is located in the start's landblock");
        Assert.That(planner.Plans[0].To.Landcell, Is.EqualTo(Room));
        Assert.That(planner.Plans[0].From.Landcell, Is.EqualTo(Room));
    }

    [Test]
    public void GoalCellSkipsTheLocate()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 180, 192));
        using var data = world.Open();
        var planner = new UPlanner();
        IndoorPlanners.Register(planner);
        var game = InTheRoom();

        var result = Walker(data, game, new MeshWalkOptions { GoalCell = 0x00000105 }).PlanOnly(new[] { Goal });

        Assert.That(result.Legs.Single().Outcome, Is.EqualTo("planned"));
        Assert.That(planner.Locates, Is.Empty);
        Assert.That(planner.Plans[0].To, Is.EqualTo(new CellPos(0x00000105, Goal.X, Goal.Y, double.NaN)));
    }

    [Test]
    public void LivePortalsBecomeSmallKeepOutsButNotOnesAtTheEnds()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 180, 192));
        using var data = world.Open();
        var planner = new UPlanner();
        IndoorPlanners.Register(planner);
        var game = InTheRoom();
        game.Portals.Add(new FakeGame.Portal(70, 76, 1, 10, 10, "Side Portal", WalkIn: false));
        game.Portals.Add(new FakeGame.Portal(90, 85, 1, 10, 10, "Goal Portal", WalkIn: false));

        Walker(data, game).PlanOnly(new[] { Goal });
        Walker(data, game).Run(new[] { Goal });

        var keepOuts = planner.Plans[^1].Options.KeepOuts;
        Assert.That(keepOuts.Select(k => k.Reason), Is.EqualTo(new[] { "Side Portal" }));
        Assert.That(keepOuts[0].Radius, Is.EqualTo(1.0));
        Assert.That(keepOuts[0].Center.X, Is.EqualTo(70).Within(1e-6));
    }

    [Test]
    public void NpcsAroundAreKeepOutsAndAStuckMarkNearTheGoalIsKept()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 180, 192));
        using var data = world.Open();
        var planner = new UPlanner();
        IndoorPlanners.Register(planner);
        var game = InTheRoom();
        game.Things.Add(new FakeGame.Thing("Cobble", "Npc", 97, 80));
        game.Things.Add(new FakeGame.Thing("Wexley", "Npc", 90, 84.5));

        Walker(data, game).Run(new[] { Goal });

        var keepOuts = planner.Plans[^1].Options.KeepOuts;
        Assert.That(keepOuts.Select(k => k.Reason), Is.EquivalentTo(new[] { "Cobble" }), "the one on the goal is left out");
        Assert.That(keepOuts[0].Radius, Is.EqualTo(0.6), "about a body indoors, not the outdoor 1.2 m");
    }

    [Test]
    public void AnIndoorLearnedSpotIsAKeepOutInItsLandblock()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 180, 192));
        var dir = Path.Combine(TestContext.CurrentContext.WorkDirectory, "learned-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var spot = new LearnedSpot(new CellPos(Room, 97, 80, 0), 1.0, 0, Array.Empty<string>(), "blocked");
            var other = new LearnedSpot(new CellPos(0x01010100, 10, 10, 0), 1.0, 0, Array.Empty<string>(), "blocked");
            File.WriteAllLines(Path.Combine(dir, LearnedLog.BlockedFile), new[] { spot, spot, other, other }
                .Select(s => LearnedLog.BlockedLine(s, DateTime.UtcNow, null)));
            using var data = world.Open(layers: new[] { new OverlayLayer("learned", dir) });
            var planner = new UPlanner();
            IndoorPlanners.Register(planner);

            Walker(data, InTheRoom()).PlanOnly(new[] { Goal });

            var keep = planner.Plans.Single().Options.KeepOuts.Single();
            Assert.That(keep.Reason, Does.StartWith("learned-00000100"));
            Assert.That(keep.Center.X, Is.EqualTo(97).Within(1e-6));
            Assert.That(keep.Radius, Is.EqualTo(1.0));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Test]
    public void AStuckIndoorsIsWrittenInTheCharactersCell()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 180, 192));
        using var data = world.Open();
        IndoorPlanners.Register(new UPlanner());
        var game = InTheRoom();
        game.Walls.Add(new FakeGame.Wall(95, 78, 100, 78));
        var log = new FakeLearnedLog();
        var steerer = new KeySteerer(game, FakeGame.Forward, FakeGame.TurnLeft, FakeGame.TurnRight, () => game.Now);

        new MeshWalker(data, data.CreatePlanner(), game, steerer, game, new MeshWalkOptions(), null, game, game, log).Run(new[] { Goal });

        Assert.That(log.Spots, Is.Not.Empty);
        Assert.That(log.Spots.All(s => s.At.Landcell == Room && s.Radius == 1.0), Is.True);
    }

    [Test]
    public void OutdoorsNothingIsLocated()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 180, 192));
        using var data = world.Open();
        var planner = new UPlanner();
        IndoorPlanners.Register(planner);
        var game = new FakeGame(20, 20, 90);

        var result = Walker(data, game).Run(new[] { new WorldPoint(100, 20) });

        Assert.That(result.Outcome, Is.Null);
        Assert.That(planner.Plans, Is.Empty, "an outdoor walk stays on the mesh");
    }
}
