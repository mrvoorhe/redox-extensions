using System;

using NUnit.Framework;

using RedoxExtensions.Core;
using RedoxExtensions.Tests.TestUtilities;

namespace RedoxExtensions.Tests;

[TestFixture]
public class RotationRulesTests
{
    private static readonly DateTime Now = new(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);

    private static RotationState Create(params string[] order) => RotationRules.Create(order, "/vt meta load Run", "/vt meta load aFarm", Now);

    private static void AssertStep(RotationStep step, RotationStepKind kind, string character = null)
    {
        Assert.That(step.Kind, Is.EqualTo(kind), string.Join(" / ", step.Messages.ToArray()));
        if (character != null)
            Assert.That(step.Character, Is.EqualTo(character));
    }

    [Test]
    public void CleanLoopVisitsEveryCharacterThenFinalOnMain()
    {
        var s = Create("Rexford", "Wexley", "Valdor");

        AssertStep(RotationRules.Next(s, "Rexford", Now), RotationStepKind.Run, "Rexford");
        AssertStep(RotationRules.Done(s, "Rexford", Now), RotationStepKind.SwitchTo, "Wexley");
        AssertStep(RotationRules.Next(s, "Wexley", Now), RotationStepKind.Run, "Wexley");
        AssertStep(RotationRules.Done(s, "Wexley", Now), RotationStepKind.SwitchTo, "Valdor");
        AssertStep(RotationRules.Next(s, "Valdor", Now), RotationStepKind.Run, "Valdor");
        AssertStep(RotationRules.Done(s, "Valdor", Now), RotationStepKind.SwitchTo, "Rexford");

        var final = RotationRules.Next(s, "Rexford", Now);
        AssertStep(final, RotationStepKind.Final);
        Assert.That(final.Delete, Is.True);
        Assert.That(s.Tries, Is.EqualTo(new[] { 1, 1, 1 }));
        Assert.That(s.Skipped, Is.Empty);
    }

    [Test]
    public void OnlyTheMainGoesStraightToFinal()
    {
        var s = Create("Rexford");
        AssertStep(RotationRules.Next(s, "Rexford", Now), RotationStepKind.Run);
        AssertStep(RotationRules.Done(s, "Rexford", Now), RotationStepKind.Final);
    }

    [Test]
    public void CrashDuringSwitchMainLogsInAndSwitchesAgain()
    {
        var s = Create("Rexford", "Wexley", "Valdor");
        RotationRules.Next(s, "Rexford", Now);
        RotationRules.Done(s, "Rexford", Now);   // switching to Wexley, try 1

        // Crash: the launcher logs in the main.
        AssertStep(RotationRules.Next(s, "Rexford", Now), RotationStepKind.SwitchTo, "Wexley");
        Assert.That(s.Tries[1], Is.EqualTo(2));

        AssertStep(RotationRules.Next(s, "Wexley", Now), RotationStepKind.Run, "Wexley");
        Assert.That(s.Tries[1], Is.EqualTo(2));
    }

    [Test]
    public void CharacterIsSkippedAfterTwoTries()
    {
        var s = Create("Rexford", "Wexley", "Valdor");
        RotationRules.Next(s, "Rexford", Now);
        RotationRules.Done(s, "Rexford", Now);   // Wexley try 1
        RotationRules.Next(s, "Rexford", Now);   // crash, Wexley try 2

        var step = RotationRules.Next(s, "Rexford", Now);   // crash again
        AssertStep(step, RotationStepKind.SwitchTo, "Valdor");
        Assert.That(s.Skipped, Is.EqualTo(new[] { "Wexley" }));
        Assert.That(s.Tries[2], Is.EqualTo(1));
    }

    [Test]
    public void CrashMidRunOnAltCountsAsATry()
    {
        var s = Create("Rexford", "Wexley");
        RotationRules.Next(s, "Rexford", Now);
        RotationRules.Done(s, "Rexford", Now);   // Wexley try 1
        RotationRules.Next(s, "Wexley", Now);    // runs

        AssertStep(RotationRules.Next(s, "Rexford", Now), RotationStepKind.SwitchTo, "Wexley");   // try 2
        AssertStep(RotationRules.Next(s, "Wexley", Now), RotationStepKind.Run);
        AssertStep(RotationRules.Next(s, "Rexford", Now), RotationStepKind.Final);               // try 3: skipped, finishing
        Assert.That(s.Skipped, Is.EqualTo(new[] { "Wexley" }));
    }

    [Test]
    public void CrashMidRunOnMainRunsItAgain()
    {
        var s = Create("Rexford", "Wexley");
        RotationRules.Next(s, "Rexford", Now);
        AssertStep(RotationRules.Next(s, "Rexford", Now), RotationStepKind.Run, "Rexford");
        Assert.That(s.Tries[0], Is.EqualTo(2));
    }

    [Test]
    public void CrashOnTheWayBackStillEndsOnMain()
    {
        var s = Create("Rexford", "Wexley");
        RotationRules.Next(s, "Rexford", Now);
        RotationRules.Done(s, "Rexford", Now);
        RotationRules.Next(s, "Wexley", Now);
        AssertStep(RotationRules.Done(s, "Wexley", Now), RotationStepKind.SwitchTo, "Rexford");
        AssertStep(RotationRules.Next(s, "Rexford", Now), RotationStepKind.Final);
    }

    [Test]
    public void DoneFromTheWrongCharacterIsIgnored()
    {
        var s = Create("Rexford", "Wexley");
        RotationRules.Next(s, "Rexford", Now);
        AssertStep(RotationRules.Done(s, "Wexley", Now), RotationStepKind.None);
        Assert.That(s.Index, Is.EqualTo(0));
    }

    [Test]
    public void TimeoutSkipsOnlyItsOwnTurn()
    {
        var s = Create("Rexford", "Wexley", "Valdor");
        RotationRules.Next(s, "Rexford", Now);
        var mainTurn = s.Turn;
        RotationRules.Done(s, "Rexford", Now);
        RotationRules.Next(s, "Wexley", Now);

        AssertStep(RotationRules.TimedOut(s, mainTurn, "Wexley", Now), RotationStepKind.None);

        var step = RotationRules.TimedOut(s, s.Turn, "Wexley", Now);
        AssertStep(step, RotationStepKind.SwitchTo, "Valdor");
        Assert.That(s.Skipped, Is.EqualTo(new[] { "Wexley" }));
    }

    [Test]
    public void StaleAfterNoStepForLong()
    {
        var s = Create("Rexford");
        Assert.That(RotationRules.IsStale(s, Now.AddMinutes(30)), Is.False);
        Assert.That(RotationRules.IsStale(s, Now + RotationRules.StaleAfter + TimeSpan.FromMinutes(1)), Is.True);
    }

    [Test]
    public void SwitchThatNeverHappenedIsTriedAgainThenSkipped()
    {
        var s = Create("Rexford", "Wexley", "Valdor");
        RotationRules.Next(s, "Rexford", Now);
        var first = RotationRules.Done(s, "Rexford", Now);   // Wexley try 1, still on Rexford

        var again = RotationRules.SwitchStuck(s, first.SwitchIndex, first.SwitchAttempt, "Rexford", Now);
        AssertStep(again, RotationStepKind.SwitchTo, "Wexley");
        Assert.That(s.Tries[1], Is.EqualTo(2));

        // The first check firing late is stale: it doesn't count again.
        AssertStep(RotationRules.SwitchStuck(s, first.SwitchIndex, first.SwitchAttempt, "Rexford", Now), RotationStepKind.None);

        AssertStep(RotationRules.SwitchStuck(s, again.SwitchIndex, again.SwitchAttempt, "Rexford", Now), RotationStepKind.SwitchTo, "Valdor");
        Assert.That(s.Skipped, Is.EqualTo(new[] { "Wexley" }));
    }

    [Test]
    public void SwitchCheckDoesNothingOnceTheTargetLoggedIn()
    {
        var s = Create("Rexford", "Wexley");
        RotationRules.Next(s, "Rexford", Now);
        var sw = RotationRules.Done(s, "Rexford", Now);
        AssertStep(RotationRules.SwitchStuck(s, sw.SwitchIndex, sw.SwitchAttempt, "Wexley", Now), RotationStepKind.None);
    }

    [Test]
    public void GivesUpGettingBackToMainAfterTwoTries()
    {
        var s = Create("Rexford", "Wexley");
        RotationRules.Next(s, "Rexford", Now);
        RotationRules.Done(s, "Rexford", Now);
        RotationRules.Next(s, "Wexley", Now);
        var back = RotationRules.Done(s, "Wexley", Now);
        AssertStep(back, RotationStepKind.SwitchTo, "Rexford");

        var back2 = RotationRules.SwitchStuck(s, back.SwitchIndex, back.SwitchAttempt, "Wexley", Now);
        AssertStep(back2, RotationStepKind.SwitchTo, "Rexford");

        var giveUp = RotationRules.SwitchStuck(s, back2.SwitchIndex, back2.SwitchAttempt, "Wexley", Now);
        AssertStep(giveUp, RotationStepKind.None);
        Assert.That(giveUp.Delete, Is.True);
    }

    [Test]
    public void ThirdDeathDuringRunSkipsToNext()
    {
        var s = Create("Rexford", "Wexley", "Valdor");
        RotationRules.Next(s, "Rexford", Now);
        RotationRules.Done(s, "Rexford", Now);
        RotationRules.Next(s, "Wexley", Now);

        for (var death = 1; death < RotationRules.MaxDeaths; death++)
        {
            var goOn = RotationRules.Died(s, "Wexley", Now);
            AssertStep(goOn, RotationStepKind.None);
            Assert.That(goOn.StartVT, Is.True);
            Assert.That(goOn.Messages, Has.Count.EqualTo(1));   // what gets the count saved
            Assert.That(s.Current, Is.EqualTo("Wexley"));
        }

        var skip = RotationRules.Died(s, "Wexley", Now);
        AssertStep(skip, RotationStepKind.SwitchTo, "Valdor");
        Assert.That(skip.StartVT, Is.False);
        Assert.That(skip.StopVT, Is.True);
        Assert.That(s.Skipped, Is.EqualTo(new[] { "Wexley" }));
    }

    [Test]
    public void EachRunCountsItsOwnDeaths()
    {
        var s = Create("Rexford", "Wexley");
        RotationRules.Next(s, "Rexford", Now);
        RotationRules.Died(s, "Rexford", Now);
        RotationRules.Died(s, "Rexford", Now);
        RotationRules.Done(s, "Rexford", Now);
        RotationRules.Next(s, "Wexley", Now);
        Assert.That(s.Deaths, Is.EqualTo(0));
        AssertStep(RotationRules.Died(s, "Wexley", Now), RotationStepKind.None);
        Assert.That(s.Skipped, Is.Empty);
    }

    [Test]
    public void DeathsOfTheMainSkipItButStillEndOnIt()
    {
        var s = Create("Rexford", "Wexley");
        RotationRules.Next(s, "Rexford", Now);
        RotationRules.Died(s, "Rexford", Now);
        RotationRules.Died(s, "Rexford", Now);
        AssertStep(RotationRules.Died(s, "Rexford", Now), RotationStepKind.SwitchTo, "Wexley");
        RotationRules.Next(s, "Wexley", Now);
        AssertStep(RotationRules.Done(s, "Wexley", Now), RotationStepKind.SwitchTo, "Rexford");
        AssertStep(RotationRules.Next(s, "Rexford", Now), RotationStepKind.Final);
    }

    [Test]
    public void DeathOutsideItsRunIsIgnored()
    {
        var s = Create("Rexford", "Wexley");
        RotationRules.Next(s, "Rexford", Now);
        RotationRules.Done(s, "Rexford", Now);   // switching to Wexley

        AssertStep(RotationRules.Died(s, "Rexford", Now), RotationStepKind.None);   // not its turn
        Assert.That(s.Index, Is.EqualTo(1));
    }

    [Test]
    public void TimeoutAsksToStopVT()
    {
        var s = Create("Rexford", "Wexley");
        RotationRules.Next(s, "Rexford", Now);
        var step = RotationRules.TimedOut(s, s.Turn, "Rexford", Now);
        Assert.That(step.StopVT, Is.True);
        AssertStep(step, RotationStepKind.SwitchTo, "Wexley");
    }

    [Test]
    public void NamesIgnoreCase()
    {
        var s = Create("Rexford", "Wexley Qb");
        RotationRules.Next(s, "rexford", Now);
        AssertStep(RotationRules.Done(s, "REXFORD", Now), RotationStepKind.SwitchTo, "Wexley Qb");
        AssertStep(RotationRules.Next(s, "wexley qb", Now), RotationStepKind.Run);
    }
}

[TestFixture]
public class RotationFileTests : TemporaryDirectoryPerTestTestSuite
{
    [Test]
    public void SaveLoadRoundTripsPerAccount()
    {
        var file = new RotationFile(this.TestTemporaryDirectory);
        var s = RotationRules.Create(new[] { "Rexford", "Wexley" }, "/run", "/final", new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc));
        RotationRules.Next(s, "Rexford", s.StartedUtc);
        RotationRules.Done(s, "Rexford", s.StartedUtc);
        file.Save("Server", "acct", s);
        file.Save("Server", "acct", s);   // replaces

        var loaded = file.Load("server", "ACCT");
        Assert.That(loaded.Order, Is.EqualTo(new[] { "Rexford", "Wexley" }));
        Assert.That(loaded.Index, Is.EqualTo(1));
        Assert.That(loaded.Tries, Is.EqualTo(new[] { 1, 1 }));
        Assert.That(loaded.AwaitingLogin, Is.True);
        Assert.That(loaded.FinalCommand, Is.EqualTo("/final"));
        Assert.That(loaded.LastActivityUtc, Is.EqualTo(s.LastActivityUtc));
        Assert.That(file.Load("Server", "other"), Is.Null);

        file.Delete("Server", "acct");
        Assert.That(file.Load("Server", "acct"), Is.Null);
    }

    [Test]
    public void CorruptFileIsDroppedNotThrown()
    {
        var file = new RotationFile(this.TestTemporaryDirectory);
        var path = file.PathFor("Server", "acct");
        System.IO.Directory.CreateDirectory(this.TestTemporaryDirectory);
        System.IO.File.WriteAllText(path, "{ not json");

        Assert.That(file.Load("Server", "acct"), Is.Null);
        Assert.That(System.IO.File.Exists(path), Is.False);
    }
}
