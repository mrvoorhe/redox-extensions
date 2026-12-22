using System;

using NUnit.Framework;

using RedoxExtensions.AgentCli;
using RedoxExtensions.Nav;

namespace RedoxExtensions.Tests.Steering;

/// <summary>The key steering of go to, driven against a kinematic fake (11.5 m/s, 130 degrees a second).</summary>
[TestFixture]
public class KeySteererTests
{
    private static KeySteerer Steerer(FakeGame game) => new(game, FakeGame.Forward, FakeGame.TurnLeft, FakeGame.TurnRight, () => game.Now);

    /// <summary>The poll loop go to runs around Step: step, sleep a poll, read, observe; settle at the last point.</summary>
    private static SteerStep Drive(FakeGame game, KeySteerer steerer, WorldPoint target, bool last, double radius, double? maxRunOff = null,
        long deadlineAt = long.MaxValue, int maxPolls = 3000)
    {
        game.TryRead(out var pose, out _);
        var poseAt = game.Now;
        for (var i = 0; i < maxPolls; i++)
        {
            var step = steerer.Step(pose, target, last, radius, deadlineAt, maxRunOff);
            if (step.Kind == SteerKind.Settle)
            {
                game.Sleep(Cli.MoveSettleMs);
                game.TryRead(out pose, out _);
                poseAt = game.Now;
                continue;
            }

            if (step.Kind != SteerKind.Continue)
                return step;
            game.Sleep(Cli.MovePollMs);
            var before = pose;
            var beforeAt = poseAt;
            game.TryRead(out pose, out _);
            poseAt = game.Now;
            steerer.Observe(before, beforeAt, pose, poseAt);
        }

        throw new AssertionException("did not finish in " + maxPolls + " polls");
    }

    private static double Distance(FakeGame game, WorldPoint p) => Math.Sqrt(Math.Pow(game.X - p.X, 2) + Math.Pow(game.Y - p.Y, 2));

    [Test]
    public void ReachesTheLastPointAndStopsWithinTheRadius()
    {
        var game = new FakeGame(100, 100, 200);
        var steerer = Steerer(game);
        var target = new WorldPoint(100 + 6, 100 + 8);

        var step = Drive(game, steerer, target, last: true, radius: 1.5);

        Assert.That(step.Kind, Is.EqualTo(SteerKind.Arrived));
        Assert.That(Distance(game, target), Is.LessThanOrEqualTo(1.5));
        Assert.That(game.Held, Is.False, "stopped by itself");
    }

    [Test]
    public void ReachesALongWalkAndStopsWithinTheRadius()
    {
        var game = new FakeGame(100, 100, 10);
        var steerer = Steerer(game);
        var target = new WorldPoint(100 + 120, 100 - 70);

        var step = Drive(game, steerer, target, last: true, radius: 1.5);

        Assert.That(step.Kind, Is.EqualTo(SteerKind.Arrived));
        Assert.That(Distance(game, target), Is.LessThanOrEqualTo(1.5));
        Assert.That(game.Now, Is.LessThan(20000), "about 139 m at 11.5 m/s plus the turns");
    }

    [Test]
    public void RunsThroughAPointBeforeTheLastWithoutStopping()
    {
        var game = new FakeGame(100, 100, 90);
        var steerer = Steerer(game);

        var step = Drive(game, steerer, new WorldPoint(140, 100), last: false, radius: 1.5);

        Assert.That(step.Kind, Is.EqualTo(SteerKind.Arrived));
        Assert.That(steerer.Running, Is.True, "still running when it passes the point");
        Assert.That(game.Held, Is.True);
    }

    [Test]
    public void MeasuresRunSpeedAndTurnRate()
    {
        var game = new FakeGame(100, 100, 270);
        var steerer = Steerer(game);

        Drive(game, steerer, new WorldPoint(220, 100), last: true, radius: 1.5);

        Assert.That(steerer.Speed, Is.Not.Null);
        Assert.That(steerer.Speed.Value * 1000, Is.EqualTo(11.5).Within(1.2));
        Assert.That(steerer.TurnRate, Is.Not.Null);
        Assert.That(steerer.TurnRate.Value * 1000, Is.EqualTo(130).Within(15));
    }

    [Test]
    public void TurnsInPlaceWhenTheTargetIsFarOffTheHeadingAndRunsWhenItIsNear()
    {
        var far = new FakeGame(100, 100, 0);
        var farSteerer = Steerer(far);
        far.TryRead(out var pose, out _);
        var step = farSteerer.Step(pose, new WorldPoint(140, 100), false, 1.5);  // due east, heading north: 90 off
        Assert.That(step.Kind, Is.EqualTo(SteerKind.Continue));
        Assert.That(step.WantRun, Is.False);
        Assert.That(far.KeysPressed, Is.EqualTo(new[] { FakeGame.TurnRight }));

        var near = new FakeGame(100, 100, 0);
        var nearSteerer = Steerer(near);
        near.TryRead(out pose, out _);
        step = nearSteerer.Step(pose, new WorldPoint(100 + 40 * Math.Sin(20 * Math.PI / 180), 100 + 40 * Math.Cos(20 * Math.PI / 180)), false, 1.5);
        Assert.That(step.WantRun, Is.True, "20 degrees off is under the 30 degree run limit");
        Assert.That(near.KeysPressed, Does.Contain(FakeGame.Forward));
    }

    /// <summary>Facility Hub: a portal use still pending took his turn away, and a renewed key never gave it back.</summary>
    [Test]
    public void ATurnTheGameDroppedIsPressedAgain()
    {
        var game = new FakeGame(100, 100, 0);
        game.At(300, game.DropHeldKeys);

        var step = Drive(game, Steerer(game), new WorldPoint(100, 60), last: true, radius: 1.5, maxPolls: 150);

        Assert.That(step.Kind, Is.EqualTo(SteerKind.Arrived));
    }

    [Test]
    public void MaxRunOffOverridesTheRunLimit()
    {
        var target = new WorldPoint(100 + 40 * Math.Sin(20 * Math.PI / 180), 100 + 40 * Math.Cos(20 * Math.PI / 180));

        var tight = new FakeGame(100, 100, 0);
        tight.TryRead(out var pose, out _);
        Assert.That(Steerer(tight).Step(pose, target, false, 1.5, maxRunOff: 15).WantRun, Is.False, "20 degrees off with a 15 degree limit turns first");

        var loose = new FakeGame(100, 100, 0);
        loose.TryRead(out pose, out _);
        Assert.That(Steerer(loose).Step(pose, target, false, 1.5, maxRunOff: 60).WantRun, Is.True);
    }

    [Test]
    public void TheLastPointUsesTheCloseLimitWithinEightMeters()
    {
        var close = new WorldPoint(100 + 6 * Math.Sin(20 * Math.PI / 180), 100 + 6 * Math.Cos(20 * Math.PI / 180));
        var far = new WorldPoint(100 + 30 * Math.Sin(20 * Math.PI / 180), 100 + 30 * Math.Cos(20 * Math.PI / 180));

        var game = new FakeGame(100, 100, 0);
        game.TryRead(out var pose, out _);
        Assert.That(Steerer(game).Step(pose, close, true, 1.5).WantRun, Is.False, "15 degrees within 8 m of the last point");
        Assert.That(Steerer(new FakeGame(100, 100, 0)).Step(pose, far, true, 1.5).WantRun, Is.True);
        Assert.That(Steerer(new FakeGame(100, 100, 0)).Step(pose, close, false, 1.5).WantRun, Is.True, "not the last point: 30 degrees");
    }

    [Test]
    public void TimesOutPastTheDeadline()
    {
        var game = new FakeGame(100, 100, 0);
        var steerer = Steerer(game);

        var step = Drive(game, steerer, new WorldPoint(100, 600), last: true, radius: 1.5, deadlineAt: 1500);

        Assert.That(step.Kind, Is.EqualTo(SteerKind.Timeout));
        Assert.That(game.Now, Is.InRange(1500, 1700));
    }

    [Test]
    public void ReportsARefusedPress()
    {
        var game = new FakeGame(100, 100, 0) { RefuseWith = new System.Text.Json.Nodes.JsonObject { ["ok"] = false, ["error"] = "read-only" } };
        var steerer = Steerer(game);
        game.TryRead(out var pose, out _);

        var step = steerer.Step(pose, new WorldPoint(100, 200), true, 1.5);

        Assert.That(step.Kind, Is.EqualTo(SteerKind.Refused));
        Assert.That(step.Refusal["error"].GetValue<string>(), Is.EqualTo("read-only"));
    }

    [Test]
    public void StuckWatchFiresWhenRunningMovesNothingForTheWindow()
    {
        var game = new FakeGame(100, 100, 0);
        game.Walls.Add(new FakeGame.Wall(0, 130, 200, 130));
        var steerer = Steerer(game);
        var watch = new StuckWatch(Cli.StuckMeters, 1000);
        game.TryRead(out var pose, out _);

        var stuck = false;
        for (var i = 0; i < 100 && !stuck; i++)
        {
            var step = steerer.Step(pose, new WorldPoint(100, 300), true, 1.5);
            stuck = watch.Update(pose, step.At, step.WantRun, step.ForwardStarted);
            game.Sleep(Cli.MovePollMs);
            game.TryRead(out pose, out _);
        }

        Assert.That(stuck, Is.True);
        Assert.That(game.Y, Is.EqualTo(130).Within(1.5));
        Assert.That(game.Now, Is.InRange(2500, 5000), "the 2.6 s to the wall plus the window");
    }

    [Test]
    public void ReleaseAllLetsGoOfEveryKey()
    {
        var game = new FakeGame(100, 100, 45);
        var steerer = Steerer(game);
        game.TryRead(out var pose, out _);
        steerer.Step(pose, new WorldPoint(140, 140), false, 1.5);
        Assert.That(game.Held, Is.True);

        steerer.ReleaseAll();

        Assert.That(game.Held, Is.False);
        Assert.That(steerer.Running, Is.False);
    }
}
