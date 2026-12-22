#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using NUnit.Framework;

using RedoxExtensions.AgentCli;
using RedoxExtensions.Nav;
using RedoxExtensions.Nav.Trips;
using RedoxExtensions.Tests.Nav;
using RedoxExtensions.Tests.Steering;

namespace RedoxExtensions.Tests.Trips;

/// <summary>
/// go trip against the fake game on virtual time: the real <see cref="TripPlanner"/> over made up links, straight-line
/// walk costs, and the real <see cref="MeshWalker"/> on a baked 384 m square.  Landblock 0500 is a made up dungeon.
/// </summary>
[TestFixture]
[Category("Nav")]
[NonParallelizable] // IndoorPlanners.Current is process-wide
public class TripRunnerTests
{
    private const uint Dungeon = 0x05000100;

    private static readonly Regex Documented = new(
        @"^(/vt stop|/ub mexec (isportaling\[\]|getisspellknown\[\d+\]|actiontrycastbyid\[\d+\])|/ub usei .+|/ub usel .+)$");

    private SyntheticWorld _world = null!;
    private NavData _data = null!;

    [OneTimeSetUp]
    public void Bake()
    {
        this._world = SyntheticWorld.Bake(SyntheticWorld.Floor(0, 0, 384, 384));
        this._data = this._world.Open();
    }

    [OneTimeTearDown]
    public void Drop()
    {
        this._data.Dispose();
        this._world.Dispose();
    }

    [SetUp]
    public void Indoors() => IndoorPlanners.Register(new StraightIndoor());

    [TearDown]
    public void Unregister() => IndoorPlanners.Register(null);

    private sealed class StraightIndoor : IIndoorPlanner
    {
        public bool IsDungeonLandblock(ushort landblock) => landblock == Dungeon >> 16;

        public bool IsDungeonCell(uint landcell) => landcell >> 16 == Dungeon >> 16;

        public bool CanPlan(CellPos start, CellPos goal) => true;

        public PathResult FindPath(CellPos start, CellPos goal, IndoorOptions options)
        {
            var a = start.ToWorld();
            var b = goal.ToWorld() with { Z = 0 };
            return new PathResult
            {
                Status = PathStatus.Ok, Mode = "indoor-fake", Length2D = a.FlatDistanceTo(b), Cells = new[] { goal.Landcell },
                Corners = new[]
                {
                    new PathCorner(a, LegKind.Start, CornerKind.Start, start.Landcell),
                    new PathCorner(b, LegKind.Mesh, CornerKind.Goal, goal.Landcell),
                },
            };
        }

        public double? WalkCost(CellPos start, CellPos goal) => null;

        public CellPos? Locate(WorldPoint p, ushort? landblockHint, out bool ambiguous)
        {
            ambiguous = false;
            return null;
        }

        public CellPos? StandIn(uint landcell) => null;

        public IReadOnlyList<(CellPos Inside, WorldPoint Outside)> OutdoorExits(ushort landblock) => Array.Empty<(CellPos, WorldPoint)>();

        public DoorwayRef? DoorwayNear(ushort landblock, WorldPoint p, double maxMeters) => null;
    }

    private sealed class Flat : ITripWalker
    {
        public ushort Area(TripPos p) => Cells.IsIndoor(p.Cell) ? Cells.Landblock(p.Cell) : (ushort)0;

        public double? Bound(TripPos from, TripPos to) => from.At!.Value.FlatDistanceTo(to.At!.Value);

        public TripWalk Walk(TripPos from, TripPos to, bool intoPortal) => new(Bound(from, to));
    }

    private static TripPos Out(double x, double y) => TripPos.Of(new WorldPoint(x, y));

    private static TripPos In(double x, double y) => new(Dungeon, new WorldPoint(x, y, 0));

    private static TravelLink Portal(string name, TripPos from, TripPos land) =>
        new("portal:" + name, LinkKind.Portal, name, from, land) { Layer = "ilt" };

    private static TravelLink Recall(int spell, TripPos land) =>
        new($"recall:{spell}", LinkKind.Recall, $"Recall {spell}", null, land) { SpellId = spell, Layer = "ilt" };

    private static TravelLink Gem(string item, TripPos land) =>
        new("gem:" + item, LinkKind.Gem, item, null, land) { Item = item, Reusable = true, Layer = "ilt" };

    /// <summary>A rig: the fake game at (20, 20) facing north-east, the links, and the trip to <c>goal</c>.</summary>
    private sealed class Rig
    {
        public required TripRunnerTests Test;
        public readonly FakeGame Game = new(20, 20, 45);
        public FakeTripGame Trip = null!;
        public readonly List<TravelLink> Links = new();
        public readonly List<string> Progress = new();
        public TripGoal Goal = new TripGoal.Point(Out(350, 350));
        public bool StopVt;
        public Func<bool>? Cancelled;

        /// <summary>A link and the portal in the fake game that goes with it, landing where the link says unless told.</summary>
        public void AddPortal(string name, TripPos from, TripPos land, TripPos? really = null)
        {
            this.Links.Add(Portal(name, from, land));
            var to = really ?? land;
            var (a, b) = (from.At!.Value, to.At!.Value);
            this.Game.Portals.Add(new FakeGame.Portal(a.X, a.Y, 1.5, b.X, b.Y, name, ToCell: Cells.IsIndoor(to.Cell) ? to.Cell & 0xFFFF : 0));
        }

        public TripRunResult Run()
        {
            var set = new TravelLinkSet
            {
                Links = this.Links, LeftOut = Array.Empty<LeftOut>(), KnownWalks = Array.Empty<KnownWalk>(), TownNetLandblocks = new HashSet<ushort>(),
            };
            var plans = new TripPlans(new Flat(), p => p, set, this.Goal, p => new TripRules { Profile = p }, driving: true);
            var steerer = new KeySteerer(this.Game, FakeGame.Forward, FakeGame.TurnLeft, FakeGame.TurnRight, () => this.Game.Now);
            var data = this.Test._data;
            var runner = new TripRunner(this.Trip, plans,
                (poses, options, cancelled) => new MeshWalker(data, data.CreatePlanner(), poses, steerer, this.Game, options, cancelled,
                    this.Game, this.Trip),
                this.Game, new MeshWalkOptions(), this.StopVt, this.Progress.Add, this.Cancelled);
            var result = runner.Run();
            Assert.That(this.Game.Held, Is.False, "every key is let go");
            Assert.That(this.Trip.Commands.Where(c => !Documented.IsMatch(c)), Is.Empty, "only these commands, and never /vt start");
            TestContext.Progress.WriteLine(string.Join("\n", this.Progress));
            return result;
        }
    }

    private Rig NewRig()
    {
        var rig = new Rig { Test = this };
        rig.Trip = new FakeTripGame(rig.Game) { Vt = false };
        return rig;
    }

    private static double Distance(FakeGame game, double x, double y) => Math.Sqrt(Math.Pow(game.X - x, 2) + Math.Pow(game.Y - y, 2));

    private static string Why(TripRunResult r) => $"{r.Outcome}: {r.Reason}";

    // ---- Arriving ----

    [Test]
    public void WalksToAPortalTakesItAndWalksOn()
    {
        var rig = this.NewRig();
        rig.AddPortal("Gate", Out(100, 20), Out(300, 300));

        var result = rig.Run();

        TestContext.Progress.WriteLine(result.ToJson().ToJsonString());
        Assert.That(result.Outcome, Is.EqualTo("arrived"), Why(result));
        Assert.That(result.Steps.Select(s => (s.Kind, s.Outcome)), Is.EqualTo(new[] { ("portal", "done"), ("walk", "done") }));
        Assert.That(result.Plans, Is.EqualTo(1));
        Assert.That(Distance(rig.Game, 350, 350), Is.LessThanOrEqualTo(1.5));
        Assert.That(rig.Progress, Has.Some.Contains("[1/2] portal \"Gate\": done"));
    }

    [Test]
    public void GoesThroughADungeonInTheMiddle()
    {
        var rig = this.NewRig();
        rig.Goal = new TripGoal.Point(Out(375, 375));
        rig.AddPortal("Way In", Out(100, 20), In(970, 20));
        rig.AddPortal("Way Out", In(1040, 20), Out(370, 370));

        var result = rig.Run();

        Assert.That(result.Outcome, Is.EqualTo("arrived"), Why(result));
        Assert.That(result.Steps.Select(s => s.Name), Is.EqualTo(new[] { "Way In", "Way Out", "" }));
        Assert.That(Distance(rig.Game, 375, 375), Is.LessThanOrEqualTo(1.5));
        Assert.That(rig.Game.IndoorCell, Is.Null);
    }

    [Test]
    public void CastsARecallAsCastspellDoes()
    {
        var rig = this.NewRig();
        rig.Links.Add(Recall(2931, Out(300, 300)));
        rig.Trip.KnownSpells.Add(2931);
        rig.Trip.SpellLands[2931] = (300, 300);
        rig.Trip.CastAnswers.Enqueue(0);
        rig.Trip.CastAnswers.Enqueue(0);

        var result = rig.Run();

        Assert.That(result.Outcome, Is.EqualTo("arrived"), Why(result));
        Assert.That(rig.Trip.Commands.Where(c => c.Contains("spell") || c.Contains("cast")), Is.EqualTo(new[]
        {
            "/ub mexec getisspellknown[2931]", "/ub mexec actiontrycastbyid[2931]", "/ub mexec actiontrycastbyid[2931]",
            "/ub mexec actiontrycastbyid[2931]",
        }));
    }

    [Test]
    public void UsesAGem()
    {
        var rig = this.NewRig();
        rig.Links.Add(Gem("Gate Gem", Out(300, 300)));
        rig.Trip.ProfileGems.Add(new CarriedGem("Gate Gem", 1, false));
        rig.Trip.Items.Add("Gate Gem");
        rig.Trip.GemLands["Gate Gem"] = (300, 300);

        var result = rig.Run();

        Assert.That(result.Outcome, Is.EqualTo("arrived"), Why(result));
        Assert.That(rig.Trip.Commands.Count(c => c == "/ub usei Gate Gem"), Is.EqualTo(1));
    }

    [Test]
    public void ASlowGemIsNotUsedAgain()
    {
        var rig = this.NewRig();
        rig.Links.Add(Gem("Gate Gem", Out(300, 300)));
        rig.Trip.ProfileGems.Add(new CarriedGem("Gate Gem", 2, false));
        rig.Trip.Items.Add("Gate Gem");
        rig.Trip.GemLands["Gate Gem"] = (300, 300);
        rig.Trip.GemDelay = 15000;

        var result = rig.Run();

        Assert.That(result.Outcome, Is.EqualTo("arrived"), Why(result));
        Assert.That(result.Banned, Is.Empty);
        Assert.That(rig.Trip.Commands.Count(c => c == "/ub usei Gate Gem"), Is.EqualTo(1));
    }

    [Test]
    public void AlreadyThereArrivesWithoutMoving()
    {
        var rig = this.NewRig();
        rig.Goal = new TripGoal.Point(Out(20, 20));

        var result = rig.Run();

        Assert.That(result.Outcome, Is.EqualTo("arrived"), Why(result));
        Assert.That(rig.Game.KeysPressed, Is.Empty);
    }

    // ---- Failing a link and planning again ----

    [Test]
    public void AWrongLandingBansThePortalAndPlansAgain()
    {
        var rig = this.NewRig();
        rig.AddPortal("Liar", Out(60, 20), Out(300, 300), Out(30, 200));
        rig.AddPortal("Honest", Out(40, 240), Out(320, 320));

        var result = rig.Run();

        Assert.That(result.Outcome, Is.EqualTo("arrived"), Why(result));
        Assert.That(result.Steps.First().Outcome, Is.EqualTo("wrongLanding"));
        Assert.That(result.Banned.Select(b => b.Name), Is.EqualTo(new[] { "Liar" }));
        Assert.That((result.Plans, result.Replans), Is.EqualTo((2, 1)));
    }

    [Test]
    public void APortalThatRefusesIsBanned()
    {
        var rig = this.NewRig();
        rig.Links.Add(Portal("Locked", Out(100, 20), Out(300, 300)));
        rig.Game.Portals.Add(new FakeGame.Portal(100, 20, 1.5, 0, 0, "Locked", WalkIn: false, CanUse: false));

        var result = rig.Run();

        Assert.That(result.Outcome, Is.EqualTo("arrived"), Why(result));
        Assert.That(result.Steps.Select(s => s.Outcome), Is.EqualTo(new[] { "noTeleport", "done" }));
        Assert.That(result.Banned.Single().Name, Is.EqualTo("Locked"));
    }

    [Test]
    public void TheServersRefusalEndsThePortalStepAtOnce()
    {
        var rig = this.NewRig();
        rig.Links.Add(Portal("Locked", Out(100, 20), Out(300, 300)));
        rig.Game.Portals.Add(new FakeGame.Portal(100, 20, 1.5, 0, 0, "Locked", WalkIn: false, CanUse: false));
        rig.Game.At(9000, () => rig.Trip.Say("You must complete a quest to interact with that portal."));

        var result = rig.Run();

        Assert.That(result.Outcome, Is.EqualTo("arrived"), Why(result));
        Assert.That(result.Steps[0].Outcome, Is.EqualTo("noTeleport"));
        Assert.That(result.Steps[0].Detail, Does.Contain("complete a quest"));
        Assert.That(result.Steps[0].Seconds, Is.LessThan(13));
    }

    /// <summary>He walks out of a portal that refused him, and it says so again: that isn't the next portal's answer.</summary>
    [Test]
    public void ARefusalHeardAwayFromThePortalIsNotItsOwn()
    {
        var rig = this.NewRig();
        rig.Links.Add(Portal("Open", Out(100, 20), Out(300, 300)));
        rig.Game.Portals.Add(new FakeGame.Portal(100, 20, 1.5, 300, 300, "Open"));
        rig.Game.At(3000, () => rig.Trip.Say("You must complete a quest to interact with that portal."));

        var result = rig.Run();

        Assert.That(result.Outcome, Is.EqualTo("arrived"), Why(result));
        Assert.That(result.Banned, Is.Empty);
        Assert.That(result.Steps[0].Outcome, Is.EqualTo("done"));
    }

    [TestCase(2, "impossible")]
    [TestCase(0, "never began")]
    [TestCase(1, "no teleport came")]
    public void AFailedCastBansTheRecall(int answer, string why)
    {
        var rig = this.NewRig();
        rig.Links.Add(Recall(2931, Out(300, 300)));
        rig.Trip.KnownSpells.Add(2931);
        for (var i = 0; i < TripRunner.CastTries; i++)
            rig.Trip.CastAnswers.Enqueue(answer);

        var result = rig.Run();

        Assert.That(result.Outcome, Is.EqualTo("arrived"), Why(result));
        Assert.That(result.Steps[0].Outcome, Is.EqualTo("castFailed"));
        Assert.That(result.Steps[0].Detail, Does.Contain(why));
        Assert.That(result.Banned.Single().Id, Is.EqualTo("recall:2931"));
    }

    [Test]
    public void AGemThatIsNotInThePackIsBanned()
    {
        var rig = this.NewRig();
        rig.Links.Add(Gem("Gate Gem", Out(300, 300)));
        rig.Trip.ProfileGems.Add(new CarriedGem("Gate Gem", 1, false));

        var result = rig.Run();

        Assert.That(result.Outcome, Is.EqualTo("arrived"), Why(result));
        Assert.That(result.Steps[0].Outcome, Is.EqualTo("gemMissing"));
        Assert.That(rig.Trip.Commands, Has.None.StartsWith("/ub usei"));
    }

    [Test]
    public void AGemThatNeverTeleportsIsUsedTwiceAndBanned()
    {
        var rig = this.NewRig();
        rig.Links.Add(Gem("Gate Gem", Out(300, 300)));
        rig.Trip.ProfileGems.Add(new CarriedGem("Gate Gem", 1, false));
        rig.Trip.Items.Add("Gate Gem");

        var result = rig.Run();

        Assert.That(result.Outcome, Is.EqualTo("arrived"), Why(result));
        Assert.That(result.Steps[0].Outcome, Is.EqualTo("noTeleport"));
        Assert.That(rig.Trip.Commands.Count(c => c == "/ub usei Gate Gem"), Is.EqualTo(2));
    }

    [Test]
    public void GivesUpAfterFourNewPlansNeverTryingALinkTwice()
    {
        var rig = this.NewRig();
        // Six recalls to the goal, none of which he can really cast; walking there is slower than each.
        for (var spell = 1; spell <= 6; spell++)
        {
            rig.Links.Add(Recall(spell, Out(345, 345)));
            rig.Trip.KnownSpells.Add(spell);
            rig.Trip.CastAnswers.Enqueue(2);
        }

        var result = rig.Run();

        Assert.That(result.Outcome, Is.EqualTo("noWay"), Why(result));
        Assert.That(result.Reason, Does.Contain("gave up after 4"));
        Assert.That((result.Plans, result.Replans), Is.EqualTo((5, 4)));
        Assert.That(result.Banned.Select(b => b.Id).ToList(), Is.Unique.And.Count.EqualTo(5));
    }

    [Test]
    public void StuckOnTheFinalWalkWithNoOtherWayEndsStuck()
    {
        var rig = this.NewRig();
        rig.Game.Walls.Add(new FakeGame.Wall(-10, 100, 400, 100));

        var result = rig.Run();

        Assert.That(result.Outcome, Is.EqualTo("stuck"), Why(result));
        Assert.That(result.Plans, Is.EqualTo(1));
        Assert.That(result.Steps.Single().Outcome, Is.EqualTo("stuck"));
    }

    [Test]
    public void StuckOnTheWayToAPortalTakesAnotherWay()
    {
        var rig = this.NewRig();
        rig.Game.Walls.Add(new FakeGame.Wall(70, -10, 70, 60));
        rig.AddPortal("Walled", Out(100, 20), Out(340, 340));
        rig.AddPortal("Open", Out(20, 140), Out(320, 320));

        var result = rig.Run();

        Assert.That(result.Outcome, Is.EqualTo("arrived"), Why(result));
        Assert.That(result.Steps.First().Outcome, Is.EqualTo("stuck"));
        Assert.That(result.Banned.Single().Name, Is.EqualTo("Walled"));
    }

    [Test]
    public void NoWayAtAllEndsAtOnce()
    {
        var rig = this.NewRig();
        rig.Goal = new TripGoal.Dungeon(0x0500);

        var result = rig.Run();

        Assert.That(result.Outcome, Is.EqualTo("noWay"), Why(result));
        Assert.That(result.Steps, Is.Empty);
    }

    [Test]
    public void AnNpcTeleportIsNotPlannedForADrive()
    {
        var rig = this.NewRig();
        rig.Goal = new TripGoal.Dungeon(0x0500);
        rig.Links.Add(new TravelLink("npc:guide", LinkKind.Npc, "Guide", Out(30, 30), In(970, 20)));

        var result = rig.Run();

        Assert.That(result.Outcome, Is.EqualTo("noWay"), Why(result));
        Assert.That(result.Reason, Does.Contain("can't talk to an NPC"));
    }

    // ---- The other ends ----

    [Test]
    public void HealthAtZeroOnTheWayEndsDied()
    {
        var rig = this.NewRig();
        rig.Game.At(5000, () => rig.Trip.HealthNow = 0);

        var result = rig.Run();

        Assert.That(result.Outcome, Is.EqualTo("died"), Why(result));
        Assert.That(result.Steps.Single().Outcome, Is.EqualTo("died"));
    }

    [Test]
    public void ADeathLineEndsDied()
    {
        var rig = this.NewRig();
        rig.Game.At(5000, () => rig.Trip.Say("You have been killed by a Drudge!"));

        var result = rig.Run();

        Assert.That(result.Outcome, Is.EqualTo("died"), Why(result));
        Assert.That(rig.Game.Now, Is.LessThan(12000));
    }

    [Test]
    public void AnotherPlayersTellIsNoDeath()
    {
        var rig = this.NewRig();
        rig.Game.At(2000, () => rig.Trip.Say("Wexley tells you, \"the drudge killed you know who\""));

        Assert.That(rig.Run().Outcome, Is.EqualTo("arrived"));
    }

    [Test]
    public void ATeleportThatBringsVitaeIsADeath()
    {
        var rig = this.NewRig();
        rig.Game.At(5000, () =>
        {
            rig.Trip.VitaeNow = true;
            rig.Game.Teleport(30, 300);
        });

        var result = rig.Run();

        Assert.That(result.Outcome, Is.EqualTo("died"), Why(result));
        Assert.That(result.Plans, Is.EqualTo(1));
    }

    [Test]
    public void AGoalThatStandsInAPortalEndsWhenItTakesUsThrough()
    {
        var rig = this.NewRig();
        rig.Links.Add(Portal("Trapdoor", Out(350, 350), Out(30, 300)));
        rig.Game.At(5000, () => rig.Game.Teleport(30, 300));

        var result = rig.Run();

        Assert.That(result.Outcome, Is.EqualTo("stuck"), Why(result));
        Assert.That(result.Reason, Does.Contain("Trapdoor"));
        Assert.That(result.Warnings, Has.Some.Contains("Trapdoor"));
        Assert.That(result.Plans, Is.EqualTo(1));
    }

    [Test]
    public void AWalkTakenToTheSamePlaceTwiceIsStuck()
    {
        var rig = this.NewRig();
        rig.Game.At(5000, () => rig.Game.Teleport(30, 300));
        rig.Game.At(12000, () => rig.Game.Teleport(30, 300));

        var result = rig.Run();

        Assert.That(result.Outcome, Is.EqualTo("stuck"), Why(result));
        Assert.That(result.Reason, Does.Contain("twice"));
        Assert.That(result.Plans, Is.EqualTo(2));
    }

    [Test]
    public void AnAccidentalTeleportPlansAgainFromThere()
    {
        var rig = this.NewRig();
        rig.Game.At(5000, () => rig.Game.Teleport(30, 300));

        var result = rig.Run();

        Assert.That(result.Outcome, Is.EqualTo("arrived"), Why(result));
        Assert.That(result.Steps.First().Outcome, Is.EqualTo("wrongLanding"));
        Assert.That(result.Banned, Is.Empty);
    }

    [Test]
    public void CtrlCEndsCancelled()
    {
        var rig = this.NewRig();
        rig.Cancelled = () => rig.Game.Now > 5000;

        var result = rig.Run();

        Assert.That(result.Outcome, Is.EqualTo("cancelled"), Why(result));
    }

    [Test]
    public void VtStartedOnTheWayEndsTheTrip()
    {
        var rig = this.NewRig();
        rig.Game.At(5000, () => rig.Trip.Vt = true);

        var result = rig.Run();

        Assert.That(result.Outcome, Is.EqualTo("cancelled"), Why(result));
        Assert.That(result.Reason, Does.Contain("VT was started"));
    }

    [Test]
    public void ALostBridgeEndsBridge([Values] bool journal)
    {
        var rig = this.NewRig();
        if (journal)
            rig.Game.At(5000, () => rig.Trip.JournalLost = true);
        else
            rig.Game.BridgeDiesAt = 5000;

        var result = rig.Run();

        Assert.That(result.Outcome, Is.EqualTo("bridge"), Why(result));
        Assert.That(result.Steps.Single().Outcome, Is.EqualTo("bridge"));
    }

    [Test]
    public void ARefusedKeyEndsBridge()
    {
        var rig = this.NewRig();
        rig.Game.RefuseWith = new System.Text.Json.Nodes.JsonObject { ["ok"] = false, ["error"] = "read-only" };

        var result = rig.Run();

        Assert.That(result.Outcome, Is.EqualTo("bridge"), Why(result));
        Assert.That(result.Reason, Does.Contain("refused a key: read-only"));
    }

    // ---- Refusals to start ----

    private void Refused(Action<Rig> setUp, string why, params string[] sent)
    {
        var rig = this.NewRig();
        rig.Trip = new FakeTripGame(rig.Game);
        setUp(rig);

        var result = rig.Run();

        Assert.That(result.Outcome, Is.EqualTo("refused"), Why(result));
        Assert.That(result.Reason, Does.Contain(why));
        Assert.That(rig.Game.KeysPressed, Is.Empty);
        Assert.That(rig.Trip.Commands, Is.EqualTo(sent));
    }

    [Test]
    public void RefusesAReadOnlyBridge() => this.Refused(r => r.Trip.BridgeMode = "ro", "read-only");

    [Test]
    public void RefusesADeadCharacter() => this.Refused(r => r.Trip.HealthNow = 0, "dead");

    [Test]
    public void RefusesInPortalSpace() => this.Refused(r => r.Trip.Portaling = true, "portal space", "/ub mexec isportaling[]");

    [Test]
    public void RefusesWhenPortalSpaceCantBeTold() => this.Refused(r => r.Trip.UbSilent = true, "didn't answer", "/ub mexec isportaling[]");

    [Test]
    public void RefusesWhileVtRuns() => this.Refused(r => r.Trip.Vt = true, "VT is running", "/ub mexec isportaling[]");

    [Test]
    public void RefusesWhenItCantTellWhetherVtRuns() => this.Refused(_ => { }, "can't tell", "/ub mexec isportaling[]");

    [Test]
    public void RefusesWhenVtDoesntConfirmTheStop() => this.Refused(r =>
    {
        r.Trip.Vt = true;
        r.Trip.VtAnswersStop = false;
        r.StopVt = true;
    }, "didn't say", "/ub mexec isportaling[]", "/vt stop");

    [Test]
    public void StopVtStopsItFirst([Values(true, null)] bool? running)
    {
        var rig = this.NewRig();
        rig.Trip = new FakeTripGame(rig.Game) { Vt = running };
        rig.StopVt = true;

        var result = rig.Run();

        Assert.That(result.Outcome, Is.EqualTo("arrived"), Why(result));
        Assert.That(rig.Trip.Commands.Take(2), Is.EqualTo(new[] { "/ub mexec isportaling[]", "/vt stop" }));
    }
}
