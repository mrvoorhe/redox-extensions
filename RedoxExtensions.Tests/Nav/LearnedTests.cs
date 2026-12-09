#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

using NUnit.Framework;

using RedoxExtensions.AgentCli;
using RedoxExtensions.Nav;
using RedoxExtensions.Tests.Steering;

namespace RedoxExtensions.Tests.Nav;

/// <summary>Records what the walker would append to the learned layer, without touching disk.</summary>
internal sealed class FakeLearnedLog : ILearnedLog
{
    public List<LearnedSpot> Spots { get; } = new();

    public List<LearnedDoor> Doors { get; } = new();

    public bool Throw { get; init; }

    /// <summary>What <see cref="LoadDoors"/> answers: the doors "remembered" before the walk.</summary>
    public List<RememberedDoor> Remembered { get; } = new();

    public int Loads { get; private set; }

    public IReadOnlyList<RememberedDoor> LoadDoors(List<string> warnings)
    {
        this.Loads++;
        return this.Remembered;
    }

    public void Blocked(LearnedSpot spot)
    {
        if (this.Throw)
            throw new IOException("disk full");
        this.Spots.Add(spot);
    }

    public void Door(LearnedDoor door)
    {
        if (this.Throw)
            throw new UnauthorizedAccessException("read-only");
        this.Doors.Add(door);
    }
}

/// <summary>The learned layer (Plan-MeshWalking 6.3, Acquisition 9.4): the walker's writer and the overlay's reader.</summary>
[TestFixture]
[Category("Nav")]
public class LearnedTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
    private string _root = "";

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(TestContext.CurrentContext.WorkDirectory, "learned-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TearDown]
    public void TearDown()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
    }

    private static WorldPoint P(double x, double y) => new(x, y);

    private static SyntheticWorld OpenWorld() => SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 180, 192));

    private static MeshWalker Walker(NavData data, FakeGame game, ILearnedLog? learned, MeshWalkOptions? options = null)
    {
        var steerer = new KeySteerer(game, FakeGame.Forward, FakeGame.TurnLeft, FakeGame.TurnRight, () => game.Now);
        return new MeshWalker(data, data.CreatePlanner(), game, steerer, game, options ?? new MeshWalkOptions(), null, game, game, learned);
    }

    private string LearnedDir => Path.Combine(_root, "learned");

    private NavDataLocation Location(bool withLearned = true) =>
        new(_root, "test", "abc123", null, NavDataState.Ok, "full", null, "ilt", null,
            withLearned ? new[] { new OverlayLayer("learned", this.LearnedDir) } : Array.Empty<OverlayLayer>(), Array.Empty<string>());

    private void WriteSpots(params (double X, double Y, double DaysAgo)[] spots)
    {
        var log = new LearnedLog(this.LearnedDir, "abc123", () => Now);
        Directory.CreateDirectory(this.LearnedDir);
        var lines = spots.Select(s => LearnedLog.BlockedLine(
            new LearnedSpot(new CellPos(0x00000001, s.X, s.Y, 0), 2.5, 90, new[] { "Fence Post" }, "blocked"), Now.AddDays(-s.DaysAgo), "abc123"));
        File.AppendAllLines(Path.Combine(log.Dir, LearnedLog.BlockedFile), lines);
    }

    // ---- Writer ----

    [Test]
    public void AHiddenWallIsWrittenAsABlockedSpotAheadOfTheCharacter()
    {
        using var world = OpenWorld();
        using var data = world.Open();
        var game = new FakeGame(20, 20, 90);
        game.Walls.Add(new FakeGame.Wall(100, 18, 100, 22));
        var log = new FakeLearnedLog();

        var result = Walker(data, game, log).Run(new[] { P(150, 20) });

        Assert.That(result.Legs.Single().Outcome, Is.EqualTo("arrived"));
        Assert.That(log.Spots, Has.Count.EqualTo(result.Legs.Single().Blocked.Count).And.Count.GreaterThan(0));
        var spot = log.Spots[0];
        Assert.That(spot.Kind, Is.EqualTo("blocked"));
        Assert.That(spot.Radius, Is.EqualTo(2.5));
        Assert.That(spot.At.Landcell >> 16, Is.EqualTo(0u));
        Assert.That(spot.At.IsIndoor, Is.False);
        Assert.That(spot.At.ToWorld().X, Is.GreaterThan(98));
        Assert.That(spot.Heading, Is.EqualTo(90).Within(30));
        Assert.That(spot.Near, Is.Empty);
        Assert.That(result.Warnings, Is.Empty);
    }

    [Test]
    public void ABlockingNpcIsWrittenAsNpcWithItsName()
    {
        using var world = OpenWorld();
        using var data = world.Open();
        var game = new FakeGame(20, 20, 90);
        game.Things.Add(new FakeGame.Thing("Town Crier", "Npc", 100, 20, 0.8));
        var log = new FakeLearnedLog();

        Walker(data, game, log, new MeshWalkOptions { Obstacles = Array.Empty<string>() }).Run(new[] { P(150, 20) });

        Assert.That(log.Spots[0].Kind, Is.EqualTo("npc"));
        Assert.That(log.Spots[0].Near, Is.EqualTo(new[] { "Town Crier" }));
    }

    [Test]
    public void MonsterSpotsAreNeverWritten()
    {
        using var world = OpenWorld();
        using var data = world.Open();
        var game = new FakeGame(20, 20, 90);
        for (var y = 0.0; y <= 192; y += 2)
            game.Things.Add(new FakeGame.Thing("Desert Corpse", "Monster", 100, y, 1.2));
        var log = new FakeLearnedLog();

        var result = Walker(data, game, log).Run(new[] { P(150, 20) });

        Assert.That(result.Legs.Single().Blocked, Is.Not.Empty);
        Assert.That(log.Spots, Is.Empty);
    }

    [Test]
    public void DoorsAreWrittenAsUsedAndADoorThatDoesNotOpenAsBlocked()
    {
        using var world = OpenWorld();
        using var data = world.Open();
        var wall = new FakeGame.Wall(100, 0, 100, 192);
        var game = new FakeGame(20, 20, 90) { ExecOk = false };
        game.Walls.Add(wall);
        game.Doors.Add(new FakeGame.Door(100, 20, wall));
        var log = new FakeLearnedLog();

        Walker(data, game, log).Run(new[] { P(150, 20) });

        Assert.That(log.Doors.Count(d => d.Outcome == "used"), Is.EqualTo(2));
        Assert.That(log.Doors.Any(d => d.Outcome == "notOpened"), Is.True);
        Assert.That(log.Doors[0].Name, Is.EqualTo("Door"));
        Assert.That(log.Doors[0].At.ToWorld().X, Is.EqualTo(100).Within(0.01));
        Assert.That(log.Spots.First().Kind, Is.EqualTo("door"));
    }

    [Test]
    public void AFailingLogIsAWarningAndTheWalkGoesOn()
    {
        using var world = OpenWorld();
        using var data = world.Open();
        var game = new FakeGame(20, 20, 90);
        game.Walls.Add(new FakeGame.Wall(100, 18, 100, 22));

        var result = Walker(data, game, new FakeLearnedLog { Throw = true }).Run(new[] { P(150, 20) });

        Assert.That(result.Outcome, Is.Null);
        Assert.That(result.Warnings, Has.Count.EqualTo(1));
        Assert.That(result.Warnings[0], Does.Contain("learned log not written").And.Contain("disk full"));
        var json = Cli.MeshResultJson(result, data, data.Location, new List<(double Ew, double Ns)> { (0, 0) });
        Assert.That(json["warnings"]!.AsArray(), Has.Count.EqualTo(1));
    }

    [Test]
    public void AnUnwritableDirIsAWarningFromTheRealLog()
    {
        using var world = OpenWorld();
        using var data = world.Open();
        var game = new FakeGame(20, 20, 90);
        game.Walls.Add(new FakeGame.Wall(100, 18, 100, 22));
        var file = Path.Combine(_root, "not-a-dir");
        File.WriteAllText(file, "x");

        var result = Walker(data, game, new LearnedLog(Path.Combine(file, "ilt"), "abc123")).Run(new[] { P(150, 20) });

        Assert.That(result.Outcome, Is.Null);
        Assert.That(result.Warnings, Has.Some.Contains("learned log not written"));
    }

    [Test]
    public void NoLearnedLayerMeansNoLog()
    {
        Assert.That(Cli.LearnedLogFor(this.Location(withLearned: false)), Is.Null, "--no-learned / useLearned false leave the layer out");
        var log = Cli.LearnedLogFor(this.Location());
        Assert.That(log, Is.Not.Null);
        Assert.That(log!.Dir, Is.EqualTo(this.LearnedDir));
    }

    [Test]
    public void TheRealLogAppendsTheAcquisitionFormat()
    {
        var log = new LearnedLog(Path.Combine(this.LearnedDir, "deeper"), "abc123", () => Now);
        var spot = new LearnedSpot(new CellPos(0xDA55001D, 81.04, 104.9, 20.0), 2.5, -135, new[] { "Infinite Leaftide Buffer" }, "npc");
        log.Blocked(spot);
        log.Blocked(spot);
        log.Door(new LearnedDoor(new CellPos(0x01D90105, 10, 20, -6), "Door", "used"));

        var lines = File.ReadAllLines(Path.Combine(this.LearnedDir, "deeper", LearnedLog.BlockedFile));
        Assert.That(lines, Has.Length.EqualTo(2));
        Assert.That(lines[0], Is.EqualTo(
            "{\"t\":\"2026-12-07T12:00:00Z\",\"at\":{\"cell\":\"DA55001D\",\"x\":81.04,\"y\":104.9,\"z\":20},\"radius\":2.5,\"heading\":225," +
            "\"near\":[\"Infinite Leaftide Buffer\"],\"kind\":\"npc\",\"navDataId\":\"abc123\"}"));
        var door = JsonNode.Parse(File.ReadAllLines(Path.Combine(this.LearnedDir, "deeper", LearnedLog.DoorsFile)).Single())!;
        Assert.That((string?)door["name"], Is.EqualTo("Door"));
        Assert.That((string?)door["at"]!["cell"], Is.EqualTo("01D90105"));
        Assert.That((string?)door["outcome"], Is.EqualTo("used"));
    }

    [Test]
    public void ADoorLineHasTheIdAndDoorwayAndReadsBack()
    {
        var path = Path.Combine(this._root, "doors.jsonl");
        var door = new LearnedDoor(new CellPos(0x01D90105, 10, 20, -6), "Door", "used", 0x7A1B0023, (0x01D90105, 0x01D90106));
        var line = LearnedLog.DoorLine(door, Now, "abc");
        Assert.That(line, Is.EqualTo("{\"t\":\"2026-12-07T12:00:00Z\",\"id\":\"7A1B0023\",\"name\":\"Door\",\"at\":{\"cell\":\"01D90105\",\"x\":10,\"y\":20,\"z\":-6}," +
            "\"doorway\":[\"01D90105\",\"01D90106\"],\"navDataId\":\"abc\",\"outcome\":\"used\"}"));
        var renamed = LearnedLog.DoorLine(door with { Name = "Oak Door", Doorway = (0x01D90106, 0x01D90105) }, Now, "abc");
        var old = LearnedLog.DoorLine(new LearnedDoor(new CellPos(0x01D90105, 10, 20, -6), "Door", "used"), Now, "abc");
        File.WriteAllLines(path, new[]
        {
            old,
            "{\"name\":\"Mine Door\",\"at\":{\"cell\":\"01D90105\",\"x\":1,\"y\":2,\"z\":0},\"sightings\":3}",
            line,
            "",
            "not json",
            renamed,
        });

        var warnings = new List<string>();
        var doors = LearnedLayer.LoadDoors(path, warnings);

        Assert.That(doors, Has.Count.EqualTo(1), "lines without a doorway are skipped; the latest line per id wins");
        Assert.That(doors[0].Id, Is.EqualTo(0x7A1B0023u));
        Assert.That(doors[0].Name, Is.EqualTo("Oak Door"));
        Assert.That(doors[0].DoorwayKey, Is.EqualTo(DoorwayRef.KeyOf(0x01D90105, 0x01D90106)));
        Assert.That(warnings, Has.Count.EqualTo(1), "only the unparseable line warns");
        Assert.That(LearnedLayer.DoorwayNames(doors)[doors[0].DoorwayKey], Is.EqualTo("Oak Door"));
        Assert.That(LearnedLayer.LoadDoors(Path.Combine(this._root, "none.jsonl"), warnings), Is.Empty);
    }

    // ---- Reader ----

    [Test]
    public void OneSightingIsIgnoredAndTwoWithinAMeterAreOneArea()
    {
        this.WriteSpots((50, 50, 1), (100, 60, 2), (100.6, 60.5, 1));

        var overlay = NavOverlay.Load(this.Location(), Now);

        var area = overlay.AvoidAreas.Single();
        Assert.That(area.Kind, Is.EqualTo("learned-stuck"));
        Assert.That(area.Layer, Is.EqualTo("learned"));
        Assert.That(area.Hard, Is.True);
        Assert.That(area.Hits, Is.EqualTo(2));
        Assert.That(area.Radius, Is.EqualTo(2.5));
        Assert.That(area.Center.X, Is.EqualTo(100.3).Within(1e-6));
        Assert.That(area.Names, Is.Empty, "a learned spot is not a live template");
        Assert.That(overlay.Layers.Single().Avoid, Is.EqualTo(1));
        Assert.That(overlay.Layers.Single().Files, Is.EqualTo(new[] { "blocked.jsonl" }));
        Assert.That(overlay.Warnings, Is.Empty);
    }

    [Test]
    public void TwoSightingsMoreThanAMeterApartAreIgnored()
    {
        this.WriteSpots((100, 60, 1), (101.5, 60, 1));

        Assert.That(NavOverlay.Load(this.Location(), Now).AvoidAreas, Is.Empty);
    }

    [Test]
    public void SpotsOlderThanThirtyDaysAreDropped()
    {
        this.WriteSpots((100, 60, 31), (100, 60, 1));

        Assert.That(NavOverlay.Load(this.Location(), Now).AvoidAreas, Is.Empty);
        Assert.That(NavOverlay.Load(this.Location(), Now, learnedMaxAgeDays: 40).AvoidAreas, Has.Count.EqualTo(1));
    }

    [Test]
    public void ABadLineIsAWarningAndTheRestLoads()
    {
        this.WriteSpots((100, 60, 1), (100, 60, 1));
        File.AppendAllLines(Path.Combine(this.LearnedDir, LearnedLog.BlockedFile), new[]
        {
            "{not json",
            "{\"t\":\"2026-12-06T00:00:00Z\",\"radius\":2.5}",
            "{\"t\":\"yesterday\",\"at\":{\"cell\":\"00000001\",\"x\":1,\"y\":1},\"radius\":2.5}",
            "",
        });

        var overlay = NavOverlay.Load(this.Location(), Now);

        Assert.That(overlay.AvoidAreas, Has.Count.EqualTo(1));
        Assert.That(overlay.Warnings, Has.Count.EqualTo(3));
        Assert.That(overlay.Warnings, Has.Some.Contains("blocked.jsonl:3: skipped"));
        Assert.That(overlay.Warnings, Has.Some.Contains("at must be an object"));
        Assert.That(overlay.Warnings, Has.Some.Contains("yesterday"));
    }

    [Test]
    public void WithoutTheLearnedLayerNothingIsLoaded()
    {
        this.WriteSpots((100, 60, 1), (100, 60, 1));

        Assert.That(NavOverlay.Load(this.Location(withLearned: false), Now).AvoidAreas, Is.Empty);
    }

    [Test]
    public void UseLearnedFalseInTheLocatorLeavesTheLayerOut()
    {
        var mono = Path.Combine(_root, "mono");
        Directory.CreateDirectory(Path.Combine(mono, "navdata", "learned", "ilt"));
        var on = NavDataLocator.Resolve(new NavDataOptions { MonoRoot = mono, Windows = false }, _ => null, out _);
        var off = NavDataLocator.Resolve(new NavDataOptions { MonoRoot = mono, Windows = false, UseLearned = false }, _ => null, out _);

        Assert.That(on.Layers.Single(l => l.Name == "learned").Dir, Is.EqualTo(Path.Combine(mono, "navdata", "learned", "ilt")));
        Assert.That(off.Layers.Any(l => l.Name == "learned"), Is.False);
        Assert.That(Cli.LearnedLogFor(off), Is.Null);
    }

    [Test]
    public void PlanningGoesRoundALearnedSpot()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 200, 120));
        this.WriteSpots((100, 60, 1), (100.2, 60, 2));
        var from = new WorldPoint(20, 60, 0);
        var to = new WorldPoint(180, 60, 0);

        using var data = world.Open(layers: new[] { new OverlayLayer("learned", this.LearnedDir) });
        var result = data.CreatePlanner().FindPath(from, to, new PathOptions { Mode = PathMode.Direct });

        Assert.That(data.StaticAvoids.Single().Kind, Is.EqualTo("learned-stuck"));
        Assert.That(result.Status, Is.EqualTo(PathStatus.Ok), result.Note);
        Assert.That(result.Length2D, Is.GreaterThan(160.1));
        Assert.That(result.AvoidAreasCrossed, Is.Empty);
    }

    [Test]
    public void AnIndoorLearnedSpotIsNotAMeshArea()
    {
        using var world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 200, 120));
        Directory.CreateDirectory(this.LearnedDir);
        var spot = new LearnedSpot(new CellPos(0x00000100, 100, 60, 0), 1.0, 90, Array.Empty<string>(), "blocked");
        File.WriteAllLines(Path.Combine(this.LearnedDir, LearnedLog.BlockedFile),
            new[] { LearnedLog.BlockedLine(spot, DateTime.UtcNow, null), LearnedLog.BlockedLine(spot, DateTime.UtcNow, null) });

        using var data = world.Open(layers: new[] { new OverlayLayer("learned", this.LearnedDir) });
        var result = data.CreatePlanner().FindPath(new WorldPoint(20, 60, 0), new WorldPoint(180, 60, 0), new PathOptions { Mode = PathMode.Direct });

        Assert.That(data.StaticAvoids.Single().Indoor, Is.True);
        Assert.That(result.Length2D, Is.EqualTo(160).Within(0.5));
    }
}
