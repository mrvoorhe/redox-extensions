using NUnit.Framework;
using RedoxExtensions.WorldRecording;

namespace RedoxExtensions.Tests.WorldRecording;

[TestFixture]
public class GameThreadCostTests
{
    [Test]
    public void AddsUpCallsAndKeepsTheLongest()
    {
        var cost = new GameThreadCost(1000); // 1 tick = 1 ms
        Assert.That(cost.Text(), Is.EqualTo("none yet"));
        cost.Add(10, 12);
        cost.Add(20, 25);
        cost.Add(30, 29); // a clock that went back
        Assert.That((cost.Calls, cost.TotalMs, cost.WorstMs), Is.EqualTo((3L, 7.0, 5.0)));
        Assert.That(cost.Text(), Is.EqualTo("7.0 ms in 3 calls, 5.00 ms the longest"));

        var status = new WorldRecStatus { MobCost = cost };
        Assert.That(status.ToMobLines(), Has.Some.EqualTo("  game thread time : 7.0 ms in 3 calls, 5.00 ms the longest"));
        Assert.That(status.MobsDictionary()["gameThreadMs"], Is.EqualTo(7.0));
    }
}
