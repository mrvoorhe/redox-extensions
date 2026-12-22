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

        /// <summary>When set, the corners of every plan (from the start and goal in world meters) instead of the U.</summary>
        public Func<WorldPoint, WorldPoint, List<PathCorner>>? Shape { get; set; }

        /// <summary>What <see cref="DoorwayNear"/> answers for a door's place.</summary>
        public Func<WorldPoint, DoorwayRef?>? Doorway { get; set; }

        public List<(ushort Landblock, WorldPoint P, double Max)> DoorwayCalls { get; } = new();

        public bool IsDungeonLandblock(ushort landblock) => landblock == Lb;

        public bool IsDungeonCell(uint landcell) => (landcell & 0xFFFF) >= 0x100;

        public bool CanPlan(CellPos start, CellPos goal) => true;

        public PathResult FindPath(CellPos start, CellPos goal, IndoorOptions options)
        {
            this.Plans.Add((start, goal, options));
            var a = start.ToWorld();
            var b = goal.ToWorld();
            var corners = this.Shape?.Invoke(a, b) ?? new List<PathCorner>
            {
                new(a, LegKind.Start, CornerKind.Start, start.Landcell),
                new(new WorldPoint(a.X + 7, a.Y, 0), LegKind.Mesh, CornerKind.Turn, Room),
                new(new WorldPoint(a.X + 7, b.Y, 0), LegKind.Mesh, CornerKind.Turn, Room),
                new(b with { Z = 0 }, LegKind.Mesh, CornerKind.Goal, goal.Landcell),
            };
            var length = 0.0;
            for (var i = 1; i < corners.Count; i++)
                length += corners[i - 1].At.FlatDistanceTo(corners[i].At);
            return new PathResult { Status = PathStatus.Ok, Mode = "indoor-fake", Corners = corners, Cells = new[] { Room }, Length2D = length };
        }

        public double? WalkCost(CellPos start, CellPos goal) => null;

        public CellPos? Locate(WorldPoint p, ushort? landblockHint, out bool ambiguous)
        {
            ambiguous = false;
            this.Locates.Add((p, landblockHint));
            return new CellPos(Room, p.X, p.Y, p.HasZ ? p.Z : 0);
        }

        public CellPos? StandIn(uint landcell) => null;

        public IReadOnlyList<(CellPos Inside, WorldPoint Outside)> OutdoorExits(ushort landblock) => Array.Empty<(CellPos, WorldPoint)>();

        public DoorwayRef? DoorwayNear(ushort landblock, WorldPoint p, double maxMeters)
        {
            this.DoorwayCalls.Add((landblock, p, maxMeters));
            return this.Doorway?.Invoke(p);
        }
    }

    /// <summary>Passes everything to the real planner and keeps the options each plan was asked with.</summary>
    private sealed class RecordingPlanner : IPathPlanner
    {
        private readonly IPathPlanner _real;

        public RecordingPlanner(IPathPlanner real) => this._real = real;

        public List<PathOptions> Options { get; } = new();

        public PathResult FindPath(WorldPoint from, WorldPoint to, PathOptions options)
        {
            this.Options.Add(options);
            return this._real.FindPath(from, to, options);
        }

        public RayResult Raycast(WorldPoint from, WorldPoint to) => this._real.Raycast(from, to);

        public bool WalkableStraight(WorldPoint from, WorldPoint to, IReadOnlyList<AvoidCircle>? circles = null) => this._real.WalkableStraight(from, to, circles);

        public bool TrySnap(WorldPoint p, double reach, out WorldPoint ground) => this._real.TrySnap(p, reach, out ground);

        public IReadOnlyList<double> FloorsAt(double x, double y) => this._real.FloorsAt(x, y);

        public double WallDistance(WorldPoint ground, double max) => this._real.WallDistance(ground, max);

        public int TilesRead => this._real.TilesRead;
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
    public void ASharpIndoorTurnIsStoppedAt() =>
        Assert.That(this.PastTheCorner(60), Is.LessThan(this.PastTheCorner(180) - 0.3), "run through, the turn is overshot");

    /// <summary>How far past the U's first corner (x 97) the walk goes.</summary>
    private double PastTheCorner(double stopDegrees)
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 180, 192));
        using var data = world.Open();
        IndoorPlanners.Register(new UPlanner());
        var game = InTheRoom();
        var furthest = 0.0;
        for (var t = 50; t < 20000; t += 50)
            game.At(t, () => furthest = Math.Max(furthest, game.X));

        var result = Walker(data, game, new MeshWalkOptions { IndoorStopTurnDegrees = stopDegrees }).Run(new[] { Goal });

        Assert.That(result.Outcome, Is.Null);
        return furthest - 97;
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
        Assert.That(keepOuts[0].Radius, Is.EqualTo(1.5));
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

    // ---- Door and Portal corners (Plan-IndoorPathing 5.7) ----

    private static readonly WorldPoint DoorAt = new(97, 76);  // a meter past its wall (x = 96), so a stuck walker has it ahead

    private static PathCorner Corner(double x, double y, CornerKind kind, string? note = null) =>
        new(new WorldPoint(x, y, 0), kind == CornerKind.Start ? LegKind.Start : LegKind.Mesh, kind, Room, note);

    /// <summary>A closed door in a wall at x = 96, in the way of the walk east along y = 76.</summary>
    private static (FakeGame Game, FakeGame.Door Door) RoomWithDoor(int resetMs = 0)
    {
        var game = InTheRoom();
        var wall = new FakeGame.Wall(96, 70, 96, 79);
        game.Walls.Add(wall);
        var door = new FakeGame.Door(DoorAt.X, DoorAt.Y, wall, "Cobble Door", 0x7A000001, resetMs);
        game.Doors.Add(door);
        return (game, door);
    }

    /// <summary>Start, a Door corner 1.2 m before the door, east of it, north to the goal's y, west to the goal.</summary>
    private static List<PathCorner> ThroughTheDoor(WorldPoint a, WorldPoint b) => new()
    {
        Corner(a.X, a.Y, CornerKind.Start),
        Corner(94.8, 76, CornerKind.Door, "Cobble Door"),
        Corner(98, 76, CornerKind.Turn),
        Corner(98, b.Y, CornerKind.Turn),
        Corner(b.X, b.Y, CornerKind.Goal),
    };

    [Test]
    public void ADoorCornerStopsAndUsesTheDoorWithNoStuckEvent()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 180, 192));
        using var data = world.Open();
        IndoorPlanners.Register(new UPlanner { Shape = ThroughTheDoor });
        var (game, door) = RoomWithDoor();

        var result = Walker(data, game).Run(new[] { Goal });

        var leg = result.Legs.Single();
        Assert.That(result.Outcome, Is.Null, string.Join("; ", result.Legs.Select(l => l.Outcome + " " + l.Hint)));
        Assert.That(game.Commands, Is.EqualTo(new[] { "/ub usel Cobble Door" }), "the door's full name from the world, used once");
        Assert.That(leg.DoorsUsed, Is.EqualTo(1));
        Assert.That(leg.Tries, Is.Zero, "a Door corner is not a stuck try");
        Assert.That(leg.Blocked, Is.Empty);
        Assert.That(leg.Replans, Is.Zero);
        Assert.That(game.Collisions, Is.Zero, "it stopped at the corner and the door was open before it walked on");
        Assert.That(game.IsClosed(door), Is.False);
    }

    /// <summary>A turn just beyond a shut door: he taps forward and settles against it, for ever, never running long enough
    /// for the stuck watch (Facility Hub, "timeout 31 m short").</summary>
    [Test]
    public void TappingAgainstADoorIsStuckNotATimeout()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 180, 192));
        using var data = world.Open();
        IndoorPlanners.Register(new UPlanner
        {
            Shape = (a, b) => new()
            {
                Corner(a.X, a.Y, CornerKind.Start), Corner(97.3, 76, CornerKind.Turn), Corner(97.3, b.Y, CornerKind.Turn), Corner(b.X, b.Y, CornerKind.Goal),
            },
        });
        var (game, _) = RoomWithDoor();

        var result = Walker(data, game).Run(new[] { Goal });

        Assert.That(result.Outcome, Is.EqualTo("stuck"));
        Assert.That(result.Legs.Single().Hint, Does.Contain("without moving"));
        Assert.That(result.Legs.Single().ElapsedMs, Is.LessThan(40000));
    }

    [Test]
    public void ADoorUsedByTheWalkIsNotUsedAgainWithinTwentyFiveSeconds()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 180, 192));
        using var data = world.Open();
        // Through the door and back through it to a goal west of the start: the second Door corner would close it.
        IndoorPlanners.Register(new UPlanner
        {
            Shape = (a, b) => new List<PathCorner>
            {
                Corner(a.X, a.Y, CornerKind.Start),
                Corner(94.8, 76, CornerKind.Door, "Cobble Door"),
                Corner(98, 76, CornerKind.Turn),
                Corner(97.2, 76, CornerKind.Door, "Cobble Door"),
                Corner(b.X, b.Y, CornerKind.Goal),
            },
        });
        var (game, door) = RoomWithDoor();

        var result = Walker(data, game).Run(new[] { new WorldPoint(84, 76) });

        var leg = result.Legs.Single();
        Assert.That(result.Outcome, Is.Null, string.Join("; ", result.Legs.Select(l => l.Outcome + " " + l.Hint)));
        Assert.That(game.Uses, Is.EqualTo(new[] { "Cobble Door" }), "one use: a second would close it");
        Assert.That(leg.DoorsUsed, Is.EqualTo(1));
        Assert.That(game.IsClosed(door), Is.False);
        Assert.That(game.Collisions, Is.Zero);
    }

    [Test]
    public void ADoorThatStaysShutFallsToTheStuckLadder()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 180, 192));
        using var data = world.Open();
        IndoorPlanners.Register(new UPlanner { Shape = ThroughTheDoor });
        var (game, _) = RoomWithDoor();
        game.ExecOk = false; // locked: the wall stays

        var result = Walker(data, game).Run(new[] { Goal });

        var leg = result.Legs.Single();
        Assert.That(result.Outcome, Is.EqualTo("stuck"));
        Assert.That(game.Commands.Count(c => c == "/ub usel Cobble Door"), Is.EqualTo(1), "the corner step tried once and left the rest to the ladder");
        Assert.That(game.Commands, Does.Contain("/ub usel Door"), "the stuck ladder's own door step");
        Assert.That(leg.Blocked.Select(b => b.Why), Does.Contain("door didn't open"));
    }

    [Test]
    public void DoorsOffLeavesADoorCornerToTheStuckLadder()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 180, 192));
        using var data = world.Open();
        IndoorPlanners.Register(new UPlanner { Shape = ThroughTheDoor });
        var (game, _) = RoomWithDoor();

        var result = Walker(data, game, new MeshWalkOptions { Doors = false }).Run(new[] { Goal });

        Assert.That(result.Outcome, Is.EqualTo("stuck"));
        Assert.That(game.Commands, Is.Empty);
    }

    [Test]
    public void APortalCornerMidPathIsUsedAndTeleports()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 180, 192));
        using var data = world.Open();
        IndoorPlanners.Register(new UPlanner
        {
            Shape = (a, b) => new List<PathCorner>
            {
                Corner(a.X, a.Y, CornerKind.Start),
                Corner(97, 76, CornerKind.Portal),
                Corner(97, b.Y, CornerKind.Turn),
                Corner(b.X, b.Y, CornerKind.Goal),
            },
        });
        var game = InTheRoom();
        game.Portals.Add(new FakeGame.Portal(97, 76, 1, 20, 20, "Valdor Gate", WalkIn: false, Id: 0x7B000001));

        var result = Walker(data, game).Run(new[] { Goal });

        var leg = result.Legs.Single();
        Assert.That(result.Outcome, Is.EqualTo("teleported"), string.Join("; ", result.Legs.Select(l => l.Outcome + " " + l.Hint)));
        Assert.That(game.Commands, Is.EqualTo(new[] { "/ub usel Valdor Gate" }));
        Assert.That(leg.PortalUses, Is.EqualTo(1));
        Assert.That(game.X, Is.EqualTo(20).Within(1e-6));
    }

    [Test]
    public void IntoAnIndoorPortalTheGoalPortalGoesToThePlannerAsAKeepOutWithItsId()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 180, 192));
        using var data = world.Open();
        var planner = new UPlanner();
        IndoorPlanners.Register(planner);
        var game = InTheRoom();
        game.Portals.Add(new FakeGame.Portal(90, 84, 1, 20, 20, "Goal Portal", WalkIn: false, Id: 0x7B000002));
        game.Portals.Add(new FakeGame.Portal(70, 76, 1, 20, 20, "Side Portal", WalkIn: false, Id: 0x7B000003));

        Walker(data, game, new MeshWalkOptions { IntoPortal = true }).PlanOnly(new[] { Goal });

        var options = planner.Plans.Single().Options;
        Assert.That(options.GoalPortalToEnter, Is.EqualTo(0x7B000002u));
        Assert.That(options.KeepOuts.Single(k => k.ObjectId == 0x7B000002u).Reason, Is.EqualTo("Goal Portal"));
        Assert.That(options.KeepOuts.Single(k => k.ObjectId == null).Reason, Is.EqualTo("Side Portal"));
    }

    [Test]
    public void TheWalkStartScanWritesSeenDoorsAndHandsTheMemoryToThePlanner()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 180, 192));
        using var data = world.Open();
        var planner = new UPlanner
        {
            Doorway = p => p.FlatDistanceTo(DoorAt) < 1 ? new DoorwayRef(DoorwayRef.KeyOf(Room, 0x102), Room, 0x102, p) : null,
        };
        IndoorPlanners.Register(planner);
        var game = InTheRoom();
        var open = new FakeGame.Wall(96, 70, 96, 79);
        game.Doors.Add(new FakeGame.Door(DoorAt.X, DoorAt.Y, open, "Cobble Door", 0x7A000001));      // open: not in Walls
        game.Doors.Add(new FakeGame.Door(DoorAt.X, DoorAt.Y + 3, open, "Known Door", 0x7A000002));   // already remembered
        game.Doors.Add(new FakeGame.Door(60, 60, open, "Wexley Door", 0x7A000003));                  // no doorway near
        var log = new FakeLearnedLog();
        log.Remembered.Add(new RememberedDoor(0x7A000002, "Known Door", DoorwayRef.KeyOf(Room, 0x101), Room, 0x101));
        var steerer = new KeySteerer(game, FakeGame.Forward, FakeGame.TurnLeft, FakeGame.TurnRight, () => game.Now);

        new MeshWalker(data, data.CreatePlanner(), game, steerer, game, new MeshWalkOptions(), null, game, game, log).Run(new[] { Goal });

        var seen = log.Doors.Single();
        Assert.That(seen.Outcome, Is.EqualTo("seen"));
        Assert.That(seen.Name, Is.EqualTo("Cobble Door"));
        Assert.That(seen.Id, Is.EqualTo(0x7A000001u));
        Assert.That(seen.Doorway, Is.EqualTo((Room, 0x102u)));
        Assert.That(game.WorldQueries, Does.Contain(("Door", 40.0)));
        Assert.That(planner.DoorwayCalls.All(c => c.Landblock == Lb && c.Max == 2.0), Is.True);
        var remembered = planner.Plans[0].Options.RememberedDoors;
        Assert.That(remembered, Has.Count.EqualTo(2));
        Assert.That(remembered[DoorwayRef.KeyOf(Room, 0x101)], Is.EqualTo("Known Door"));
        Assert.That(remembered[DoorwayRef.KeyOf(Room, 0x102)], Is.EqualTo("Cobble Door"));
    }

    [Test]
    public void WithoutALearnedLogNothingIsScannedAndNoMemoryReachesThePlanner()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 180, 192));
        using var data = world.Open();
        var planner = new UPlanner { Doorway = p => new DoorwayRef(DoorwayRef.KeyOf(Room, 0x102), Room, 0x102, p) };
        IndoorPlanners.Register(planner);
        var game = InTheRoom();
        game.Doors.Add(new FakeGame.Door(DoorAt.X, DoorAt.Y, new FakeGame.Wall(96, 70, 96, 79), "Cobble Door", 0x7A000001));

        Walker(data, game).Run(new[] { Goal });  // the walker rectl builds for --no-learned has no log

        Assert.That(game.WorldQueries.Where(q => q.Classes.Contains("Door") && q.Near == 40), Is.Empty);
        Assert.That(planner.DoorwayCalls, Is.Empty);
        Assert.That(planner.Plans[0].Options.RememberedDoors, Is.Empty);
    }

    [Test]
    public void ADoorTheStuckLadderOpensIsWrittenWithItsIdAndDoorway()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 180, 192));
        using var data = world.Open();
        var planner = new UPlanner { Doorway = p => new DoorwayRef(DoorwayRef.KeyOf(Room, 0x102), Room, 0x102, p) };
        IndoorPlanners.Register(planner);
        var game = InTheRoom();
        var wall = new FakeGame.Wall(96, 70, 96, 79);
        game.Walls.Add(wall);
        game.Doors.Add(new FakeGame.Door(DoorAt.X, DoorAt.Y, wall, "Door", 0x7A000009));
        var log = new FakeLearnedLog();
        var steerer = new KeySteerer(game, FakeGame.Forward, FakeGame.TurnLeft, FakeGame.TurnRight, () => game.Now);

        new MeshWalker(data, data.CreatePlanner(), game, steerer, game, new MeshWalkOptions(), null, game, game, log).Run(new[] { Goal });

        var used = log.Doors.Single(d => d.Outcome == "used");
        Assert.That(used.Id, Is.EqualTo(0x7A000009u));
        Assert.That(used.Doorway, Is.EqualTo((Room, 0x102u)));
    }

    [Test]
    public void AvoidBuildingsReachesThePathOptions()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 180, 192));
        using var data = world.Open();
        var game = new FakeGame(20, 20, 90);
        foreach (var on in new[] { false, true })
        {
            var recording = new RecordingPlanner(data.CreatePlanner());
            var steerer = new KeySteerer(game, FakeGame.Forward, FakeGame.TurnLeft, FakeGame.TurnRight, () => game.Now);
            var walker = new MeshWalker(data, recording, game, steerer, game, new MeshWalkOptions { AvoidBuildings = on }, null, game, game);

            walker.PlanOnly(new[] { new WorldPoint(100, 20) });

            Assert.That(recording.Options, Is.Not.Empty);
            Assert.That(recording.Options.All(o => o.AvoidBuildingFloors == on), Is.True, $"AvoidBuildings {on}");
        }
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
