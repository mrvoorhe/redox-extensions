#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using NUnit.Framework;
using RedoxExtensions.Observer;

namespace RedoxExtensions.Tests.Observer.Publishing;

/// <summary>No test may publish or commit into the real mono repo (the one the test bin folder sits in).</summary>
[TestFixture]
public class RealRepoGuardTests
{
    [Test]
    public void AWalkedMonoRootIsNotExplicitAndWritingCommandsRefuseIt()
    {
        var o = ObserverOptions.Parse(new[] { "run", "--spool", Path.GetTempPath(), "--db", Path.Combine(Path.GetTempPath(), "x.db") });
        o.MutexName = @"Local\RedoxGuardTest-" + Guid.NewGuid().ToString("N");
        o.Resolve(_ => null, AppContext.BaseDirectory, _ => Path.Combine(Path.GetTempPath(), "walked-root"));
        Assert.That(o.MonoRoot, Is.Not.Null);
        Assert.That(o.MonoRootExplicit, Is.False);
        Assert.That(ObserverCommands.Run(o, new ObserverServices()), Is.EqualTo(ObserverCommands.Error));
        Assert.That(ObserverCommands.Publish(o, new ObserverServices()), Is.EqualTo(ObserverCommands.Error));
    }

    [Test]
    public void FlagOrEnvironmentMakesTheRootExplicit()
    {
        var flag = ObserverOptions.Parse(new[] { "run", "--mono-root", "X" });
        flag.Resolve(_ => null, AppContext.BaseDirectory, _ => "walked");
        Assert.That(flag.MonoRootExplicit, Is.True);

        var env = ObserverOptions.Parse(new[] { "run" });
        env.Resolve(n => n == "REDOX_MONO_ROOT" ? "E" : null, AppContext.BaseDirectory, _ => "walked");
        Assert.That(env.MonoRoot, Is.EqualTo("E"));
        Assert.That(env.MonoRootExplicit, Is.True);
    }

    [Test]
    public void LaunchedObserverProcessesNeverResolveTheRealRepo()
    {
        var real = RealRoot();
        Assert.That(ObserverProcess.FakeMonoRoot, Does.Not.StartWith(real ?? "\0"));
    }

    private static string? RealRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (Directory.Exists(Path.Combine(d.FullName, "navdata")) && Directory.Exists(Path.Combine(d.FullName, "meta-tools")))
                return d.FullName;
        return null;
    }
}

/// <summary>Fails the run when the real repo got an "observer:" commit while the tests ran.</summary>
[SetUpFixture]
public class RealRepoCommitGuard
{
    private string? _root, _before;

    private static string? Head(string root)
    {
        try
        {
            var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in new[] { "-C", root, "log", "-1", "--format=%H %s" }) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit();
            return p.ExitCode == 0 ? o : null;
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    [OneTimeSetUp]
    public void Before()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null && _root == null; d = d.Parent)
            if (Directory.Exists(Path.Combine(d.FullName, "navdata")) && Directory.Exists(Path.Combine(d.FullName, "meta-tools")))
                _root = d.FullName;
        _before = _root == null ? null : Head(_root);
    }

    [OneTimeTearDown]
    public void After()
    {
        if (_root == null || _before == null) return;
        var now = Head(_root);
        if (now != _before && now != null && now.Contains(" observer:"))
            Assert.Fail($"a test committed into the real repo: {now}");
    }
}
