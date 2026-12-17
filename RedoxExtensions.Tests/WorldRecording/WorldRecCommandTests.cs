using System.Collections.Generic;

using NUnit.Framework;

using RedoxExtensions.WorldRecording;

namespace RedoxExtensions.Tests.WorldRecording;

[TestFixture]
public class WorldRecCommandTests
{
    private sealed class Fake : IWorldRecControl
    {
        public List<string> Calls = new();
        public void Status() => this.Calls.Add("status");
        public void SetEnabled(bool enabled) => this.Calls.Add(enabled ? "on" : "off");
        public void MobsStatus() => this.Calls.Add("mobs-status");
        public void SetMobs(bool mobs) => this.Calls.Add(mobs ? "mobs-on" : "mobs-off");
    }

    private static (Fake, List<string>) Run(params string[] args)
    {
        var fake = new Fake();
        var chat = new List<string>();
        WorldRecCommand.Handle(args, fake, chat.Add);
        return (fake, chat);
    }

    [TestCase(new string[0], "status")]
    [TestCase(new[] { "status" }, "status")]
    [TestCase(new[] { "on" }, "on")]
    [TestCase(new[] { "OFF" }, "off")]
    [TestCase(new[] { "mobs" }, "mobs-status")]
    [TestCase(new[] { "mobs", "status" }, "mobs-status")]
    [TestCase(new[] { "MOBS", "on" }, "mobs-on")]
    [TestCase(new[] { "mobs", "Off" }, "mobs-off")]
    public void CallsTheControl(string[] args, string expected)
    {
        var (fake, chat) = Run(args);

        Assert.That(fake.Calls, Is.EqualTo(new[] { expected }));
        Assert.That(chat, Is.Empty);
    }

    [TestCase("maybe")]
    [TestCase("on", "now")]
    [TestCase("mobs", "maybe")]
    [TestCase("mobs", "on", "now")]
    public void BadArgumentsPrintUsageAndDoNothing(params string[] args)
    {
        var (fake, chat) = Run(args);

        Assert.That(fake.Calls, Is.Empty);
        Assert.That(chat, Is.EqualTo(new[] { WorldRecCommand.Usage }));
    }
}
