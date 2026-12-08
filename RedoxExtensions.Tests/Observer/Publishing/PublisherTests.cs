#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using NUnit.Framework;
using RedoxExtensions.Observer;
using RedoxExtensions.Observer.Publishing;
using static RedoxExtensions.Tests.Observer.Publishing.Plans;

namespace RedoxExtensions.Tests.Observer.Publishing;

[TestFixture]
public class PublisherTests
{
    private PubSandbox _sb = null!;

    [SetUp] public void SetUp() => _sb = new PubSandbox();
    [TearDown] public void TearDown() => _sb.Dispose();

    // ------------------------------------------------------------ files

    [Test]
    public void WritesSortedStableFilesAndNoFileForEmptyKinds()
    {
        var plan = Plan(NpcLocation("Wexley Smith", 50), NpcAvoid("Wexley Smith", 50), NpcLocation("Cobble Tinker"),
            NpcAvoid("Cobble Tinker"));
        var outcome = _sb.Apply(plan, CommitMode.Never);

        Assert.That(outcome.Errors, Is.Empty);
        Assert.That(outcome.Written, Is.EquivalentTo(new[] { Locations, Avoid }));
        Assert.That(_sb.Exists(Portals), Is.False);

        var text = _sb.Read(Locations);
        Assert.That(text, Does.EndWith("}\n"));
        Assert.That(text, Does.Not.Contain("\r"));
        var doc = JsonNode.Parse(text)!.AsObject();
        Assert.That(doc["schema"]!.GetValue<string>(), Is.EqualTo("redox-navoverlay/locations/1"));
        Assert.That(doc["server"]!.GetValue<string>(), Is.EqualTo("ilt"));
        var ids = doc["ops"]!.AsArray().Select(o => o!["id"]!.GetValue<string>()).ToList();
        Assert.That(ids, Is.EqualTo(new[] { "obs-npc-da55-cobble-tinker", "obs-npc-da55-wexley-smith" }));

        var avoid = JsonNode.Parse(_sb.Read(Avoid))!.AsObject();
        Assert.That(avoid["schema"]!.GetValue<string>(), Is.EqualTo("redox-navoverlay/avoid/1"));
        Assert.That(avoid["entries"]!.AsArray().Count, Is.EqualTo(2));
        Assert.That(avoid.ContainsKey("server"), Is.False);
    }

    [Test]
    public void SamePlanInDifferentOrderIsByteIdentical()
    {
        _sb.Apply(Plan(NpcLocation("Rexford"), NpcAvoid("Rexford"), NpcLocation("Valdor")), CommitMode.Never);
        var first = _sb.Read(Locations);
        var again = _sb.Apply(Plan(NpcLocation("Valdor"), NpcLocation("Rexford"), NpcAvoid("Rexford")), CommitMode.Never);
        Assert.That(again.Written, Is.Empty);
        Assert.That(_sb.Read(Locations), Is.EqualTo(first));
    }

    [Test]
    public void ReportDoorsAndPendingAreWritten()
    {
        var plan = Npcs("Rexford");
        plan.Doors.Add(JsonNode.Parse("{\"name\":\"Gate\",\"sightings\":2}")!.AsObject());
        plan.Pending.Add(JsonNode.Parse("{\"name\":\"Maybe\",\"sightings\":1}")!.AsObject());
        plan.Report.Add(new ReportItem("absent", "obs-npc-da55-gone", "never seen on 3 visits"));
        plan.Counts["absent"] = 1;
        _sb.Apply(plan, CommitMode.Never);

        Assert.That(File.ReadAllText(_sb.Layout.DoorsPath), Is.EqualTo("{\"name\":\"Gate\",\"sightings\":2}\n"));
        Assert.That(File.ReadAllText(_sb.Layout.PendingPath), Does.Contain("Maybe"));
        var report = File.ReadAllText(_sb.Layout.ReportPath);
        Assert.That(report, Does.Contain("[absent] obs-npc-da55-gone: never seen on 3 visits"));
        Assert.That(report, Does.Contain("npc-new 1"));
        Assert.That(report, Does.Not.Contain("obs-npc-da55-rexford"), "routine adds are counted, not listed");
    }

    [Test]
    public void KindThatBecomesEmptyRemovesItsStaleFile()
    {
        _sb.Apply(Plan(Portal("Gate"), NpcLocation("Rexford")), CommitMode.Never);
        Assert.That(_sb.Exists(Portals), Is.True);
        var second = _sb.Apply(Plan(NpcLocation("Rexford")), CommitMode.Never);
        Assert.That(second.Deleted, Is.EqualTo(new[] { Portals }));
        Assert.That(_sb.Exists(Portals), Is.False);
        Assert.That(_sb.Exists(Locations), Is.True);
    }

    [Test]
    public void HandWrittenFilesAreNeverTouched()
    {
        const string hand = "{\"schema\":\"redox-navoverlay/locations/1\",\"server\":\"ilt\",\"ops\":[]}\n";
        _sb.WriteHand("atlas/locations.json", hand);
        _sb.WriteHand("geometry/avoid.json", "{\"schema\":\"redox-navoverlay/avoid/1\",\"entries\":[]}\n");
        _sb.Apply(Npcs("Rexford"), CommitMode.Never);
        _sb.Apply(Plan(), CommitMode.Never);
        Assert.That(_sb.Read("atlas/locations.json"), Is.EqualTo(hand));
        Assert.That(_sb.Exists("geometry/avoid.json"), Is.True);
    }

    // ------------------------------------------------------------ commits

    [Test]
    public void SecondPublishWithTheSamePlanWritesAndCommitsNothing()
    {
        var first = _sb.Apply(Npcs("Rexford"), CommitMode.Now);
        Assert.That(first.Committed, Is.True);
        var commits = _sb.CommitCount();

        var second = _sb.Apply(Npcs("Rexford"), CommitMode.Now);
        Assert.That(second.Written, Is.Empty);
        Assert.That(second.Committed, Is.False);
        Assert.That(_sb.CommitCount(), Is.EqualTo(commits));
    }

    [Test]
    public void AutoCommitsOnceADayHoweverManyPublishes()
    {
        var start = _sb.CommitCount();
        Assert.That(_sb.Apply(Npcs("Rexford")).Committed, Is.True, "no earlier observer commit: due");
        Assert.That(_sb.CommitCount(), Is.EqualTo(start + 1));

        Assert.That(_sb.Apply(Npcs("Rexford", "Valdor")).Committed, Is.False);
        Assert.That(_sb.Apply(Npcs("Rexford", "Valdor", "Cobble")).Committed, Is.False);
        Assert.That(_sb.CommitCount(), Is.EqualTo(start + 1));
        Assert.That(_sb.Read(Locations), Does.Contain("cobble"), "the files still follow the data");

        _sb.Now = DateTime.UtcNow.AddHours(25);
        var later = _sb.Apply(Npcs("Rexford", "Valdor", "Cobble"));
        Assert.That(later.Committed, Is.True);
        Assert.That(_sb.CommitCount(), Is.EqualTo(start + 2));
    }

    [Test]
    public void TimerReadsTheLastObserverCommitFromGit()
    {
        var old = DateTime.UtcNow.AddDays(-2).ToString("O");
        _sb.GitWithEnv(new Dictionary<string, string> { ["GIT_COMMITTER_DATE"] = old, ["GIT_AUTHOR_DATE"] = old },
            "commit", "-q", "--allow-empty", "-m", "observer: +1 npcs");
        Assert.That(_sb.Apply(Npcs("Rexford")).Committed, Is.True, "the last observer commit is two days old");

        var recent = DateTime.UtcNow.AddHours(-1).ToString("O");
        _sb.GitWithEnv(new Dictionary<string, string> { ["GIT_COMMITTER_DATE"] = recent, ["GIT_AUTHOR_DATE"] = recent },
            "commit", "-q", "--allow-empty", "-m", "observer: +1 npcs");
        var next = _sb.Apply(Npcs("Rexford", "Valdor"));
        Assert.That(next.Committed, Is.False);
        Assert.That(next.CommitNote, Does.Contain("24 h"));
    }

    [Test]
    public void PublishCommandCommitsAtOnceAndNoCommitDoesNot()
    {
        Assert.That(_sb.Apply(Npcs("Rexford")).Committed, Is.True);
        Assert.That(_sb.Apply(Npcs("Rexford", "Valdor"), CommitMode.Never).Committed, Is.False);
        var now = _sb.Apply(Npcs("Rexford", "Valdor"), CommitMode.Now);
        Assert.That(now.Committed, Is.True);
        Assert.That(_sb.Git("log", "-1", "--format=%s"), Is.EqualTo("observer: +2 npcs"));
    }

    [Test]
    public void AutocommitOffNeverCommitsOnItsOwn()
    {
        _sb.Options.AutoCommit = false;
        var outcome = _sb.Apply(Npcs("Rexford"));
        Assert.That(outcome.Committed, Is.False);
        Assert.That(_sb.Exists(Locations), Is.True);
        Assert.That(_sb.Git("status", "--porcelain", "--untracked-files=all"), Does.Contain("locations.observed.json"));
    }

    [Test]
    public void CommitMessageCountsComeFromThePlan()
    {
        var plan = Plan(NpcLocation("Rexford"), Portal("Gate"));
        plan.Counts["npc-new"] = 3;
        plan.Counts["portal-missing"] = 1;
        plan.Counts["npc-moved"] = 2;
        plan.Counts["absent"] = 4;
        plan.Counts["confirmed"] = 50;
        Assert.That(OverlayPublisher.CommitMessage(plan), Is.EqualTo("observer: +3 npcs, +1 portals, ~2 moved, -4 absent"));
        Assert.That(OverlayPublisher.CommitMessage(new PublishPlan()), Is.EqualTo("observer: update"));
    }

    [Test]
    public void OnlyTheObservedFilesAreCommittedOtherDirtyWorkStays()
    {
        File.WriteAllText(Path.Combine(_sb.Root, "README.md"), "changed\n");
        File.WriteAllText(Path.Combine(_sb.Root, "other.txt"), "untracked\n");
        File.WriteAllText(Path.Combine(_sb.Root, "staged.txt"), "staged\n");
        _sb.Git("add", "staged.txt");

        Assert.That(_sb.Apply(Npcs("Rexford"), CommitMode.Now).Committed, Is.True);
        var files = _sb.Git("show", "--name-only", "--format=").Split('\n').Select(s => s.Trim()).ToList();
        Assert.That(files, Is.EquivalentTo(new[]
        {
            "navdata/overlay/ilt/atlas/locations.observed.json", "navdata/overlay/ilt/geometry/avoid.observed.json",
        }));
        var status = _sb.Git("status", "--porcelain");
        Assert.That(status, Does.Contain("README.md"));
        Assert.That(status, Does.Contain("other.txt"));
        Assert.That(status, Does.Contain("A  staged.txt"));
    }

    [Test]
    public void CommittingARemovedFileRecordsTheDeletion()
    {
        _sb.Apply(Plan(Portal("Gate"), NpcLocation("Rexford")), CommitMode.Now);
        Assert.That(_sb.Git("ls-files"), Does.Contain("portals.observed.json"));
        var outcome = _sb.Apply(Plan(NpcLocation("Rexford")), CommitMode.Now);
        Assert.That(outcome.Committed, Is.True);
        Assert.That(_sb.Git("ls-files"), Does.Not.Contain("portals.observed.json"));
    }

    [Test]
    public void NoCommitOnDetachedHeadOrDuringAMerge()
    {
        _sb.Git("checkout", "-q", "--detach");
        var detached = _sb.Apply(Npcs("Rexford"), CommitMode.Now);
        Assert.That(detached.Committed, Is.False);
        Assert.That(detached.CommitNote, Does.Contain("detached"));
        Assert.That(_sb.Exists(Locations), Is.True, "the files are still written");

        _sb.Git("checkout", "-q", "main");
        var head = _sb.Git("rev-parse", "HEAD");
        File.WriteAllText(Path.Combine(_sb.Root, ".git", "MERGE_HEAD"), head + "\n");
        var merging = _sb.Apply(Npcs("Rexford", "Valdor"), CommitMode.Now);
        Assert.That(merging.Committed, Is.False);
        Assert.That(merging.CommitNote, Does.Contain("merge"));
    }

    [Test]
    public void ADirectoryWithoutGitJustWritesFiles()
    {
        using var plain = new PubSandbox(git: false);
        var outcome = plain.Apply(Npcs("Rexford"), CommitMode.Now);
        Assert.That(outcome.Written, Is.Not.Empty);
        Assert.That(outcome.Committed, Is.False);
    }

    // ------------------------------------------------------------ lint

    [Test]
    public void CharacterNameBlocksWriteAndCommitAndLandsInTheReport()
    {
        File.WriteAllText(Path.Combine(_sb.Root, "public-names.local.txt"), "# mine\nCobble  # a character\n");
        _sb.Apply(Npcs("Rexford"), CommitMode.Never);
        var before = _sb.Read(Locations);
        var commits = _sb.CommitCount();

        var outcome = _sb.Apply(Npcs("Rexford", "Cobble the Wanderer"), CommitMode.Now);
        Assert.That(outcome.LintFailed, Is.True);
        Assert.That(outcome.Errors, Has.All.Contain("contains a character name (Cobble)"));
        Assert.That(outcome.Written, Is.Empty);
        Assert.That(outcome.Committed, Is.False);
        Assert.That(_sb.Read(Locations), Is.EqualTo(before));
        Assert.That(_sb.CommitCount(), Is.EqualTo(commits));
        var report = File.ReadAllText(_sb.Layout.ReportPath);
        Assert.That(report, Does.Contain("Lint failures"));
        Assert.That(report, Does.Contain("Cobble"));
    }

    [Test]
    public void VtProfileNamesAreCheckedWhenTheFolderExists()
    {
        var vt = Path.Combine(_sb.Root, "vt");
        Directory.CreateDirectory(vt);
        File.WriteAllText(Path.Combine(vt, "Valdor_Testserver.usd"), "");
        _sb.Services.GetEnv = n => n == "VT_DIR" ? vt : null;
        var outcome = _sb.Apply(Npcs("Valdor Smith"), CommitMode.Never);
        Assert.That(outcome.LintFailed, Is.True);
        Assert.That(_sb.Exists(Locations), Is.False);
    }

    [Test]
    public void MissingNameSourcesAreNotedAndTheCheckIsSkipped()
    {
        var outcome = _sb.Apply(Npcs("Rexford"), CommitMode.Never);
        Assert.That(outcome.LintFailed, Is.False);
        Assert.That(File.ReadAllText(_sb.Layout.ReportPath), Does.Contain("character-name check was skipped"));
    }

    [Test]
    public void LintCatchesBadIdsDuplicatesAndShapes()
    {
        string Loc(string ops) => "{\"schema\":\"redox-navoverlay/locations/1\",\"server\":\"ilt\",\"ops\":[" + ops + "]}";
        const string good = "{\"op\":\"add\",\"id\":\"obs-npc-a\",\"entry\":{\"name\":\"A\",\"type\":\"NPC\",\"cell\":\"DA55001D\",\"x\":1,\"y\":2,\"z\":3},\"confidence\":\"observed\"}";
        var none = new Dictionary<string, string>();
        var names = new List<string>();

        List<string> Lint(string ops, Dictionary<string, string>? ids = null) =>
            ObservedLint.Lint(new Dictionary<string, string> { [Locations] = Loc(ops) }, ids ?? none, names);

        Assert.That(Lint(good), Is.Empty);
        Assert.That(Lint(good.Replace("obs-npc-a", "Obs_NPC")), Has.Some.Contain("kebab"));
        Assert.That(Lint(good + "," + good), Has.Some.Contain("duplicate id"));
        Assert.That(Lint(good, new Dictionary<string, string> { ["obs-npc-a"] = "ilt/atlas/locations.json" }),
            Has.Some.Contain("also in ilt/atlas/locations.json"));
        Assert.That(Lint(good.Replace("DA55001D", "da55001d")), Has.Some.Contain("cell must be 8 upper-case hex"));
        Assert.That(Lint(good.Replace("\"x\":1", "\"x\":250")), Has.Some.Contain("outdoor x/y"));
        Assert.That(Lint(good.Replace("\"NPC\"", "\"Wizard\"")), Has.Some.Contain("not valid"));
        Assert.That(Lint(good.Replace("observed", "guess")), Has.Some.Contain("confidence"));
        var bad = Lint(good.TrimEnd('}') + ",\"evidence\":{\"sightings\":-1,\"first\":\"yesterday\"}}");
        Assert.That(bad, Has.Some.Contain("evidence.sightings"));
        Assert.That(bad, Has.Some.Contain("evidence.first"));
        Assert.That(Lint(good.TrimEnd('}') + ",\"added\":\"2026-13-40\"}"), Has.Some.Contain("added must be a date"));
        Assert.That(Lint(good.TrimEnd('}') + ",\"spawnGroup\":\"bad group!\"}"), Has.Some.Contain("spawnGroup"));
        Assert.That(Lint("{\"op\":\"remove\",\"id\":\"obs-x\",\"match\":{\"name~\":\"(\"},\"confidence\":\"observed\"}"), Has.Some.Contain("bad regex"));
        Assert.That(Lint("{\"op\":\"override\",\"id\":\"obs-x\",\"match\":{\"name\":\"A\"}}"), Has.Some.Contain("needs a set object"));

        var wrong = ObservedLint.Lint(new Dictionary<string, string> { [Locations] = Loc(good).Replace("locations/1", "portals/1") }, none, names);
        Assert.That(wrong, Has.Some.Contain("schema must be"));
        var avoid = "{\"schema\":\"redox-navoverlay/avoid/1\",\"entries\":[{\"id\":\"obs-a\",\"kind\":\"wall\",\"shape\":\"circle\",\"at\":{\"cell\":\"DA55001D\",\"x\":1,\"y\":2,\"z\":3},\"radius\":0}]}";
        var errs = ObservedLint.Lint(new Dictionary<string, string> { [Avoid] = avoid }, none, names);
        Assert.That(errs, Has.Some.Contain("unknown kind"));
        Assert.That(errs, Has.Some.Contain("radius must be a positive number"));
    }

    // ------------------------------------------------------------ ignore list

    private void WriteIgnore(string items) =>
        _sb.WriteHand("observed.ignore.json", "{\"schema\":\"redox-navoverlay/observed-ignore/1\",\"ignore\":[" + items + "]}");

    [Test]
    public void IgnoreByIdDropsTheLocationAndItsAvoidCircle()
    {
        WriteIgnore("{\"id\":\"OBS-NPC-DA55-PUMPKIN-GREETER\",\"reason\":\"event NPC\"}");
        var outcome = _sb.Apply(Npcs("Pumpkin Greeter", "Rexford"), CommitMode.Never);

        Assert.That(outcome.LintFailed, Is.False);
        Assert.That(outcome.Ignored.Select(h => h.ItemId), Is.EqualTo(new[] { "obs-avoid-da55-pumpkin-greeter", "obs-npc-da55-pumpkin-greeter" }));
        Assert.That(_sb.Read(Locations), Does.Not.Contain("pumpkin"));
        Assert.That(_sb.Read(Locations), Does.Contain("rexford"));
        Assert.That(_sb.Read(Avoid), Does.Not.Contain("pumpkin"));
        Assert.That(_sb.Read(Avoid), Does.Contain("rexford"));
        var report = File.ReadAllText(_sb.Layout.ReportPath);
        Assert.That(report, Does.Contain("Ignored (2 items)"));
        Assert.That(report, Does.Contain("event NPC"));
    }

    [Test]
    public void IgnoreByMatchUsesTypeNameAndACaseInsensitiveRegex()
    {
        WriteIgnore("{\"match\":{\"type\":\"NPC\",\"name~\":\"^pumpkin\"},\"reason\":\"Halloween\"}," +
                    "{\"match\":{\"name\":\"rexford\"},\"reason\":\"test\"}");
        var plan = Plan(NpcLocation("Pumpkin Greeter"), NpcAvoid("Pumpkin Greeter"), NpcLocation("Rexford"), NpcAvoid("Rexford"),
            NpcLocation("Valdor"), NpcAvoid("Valdor"), NpcLocation("Pumpkin Vendor", type: "Vendor"));
        _sb.Apply(plan, CommitMode.Never);
        var text = _sb.Read(Locations);
        Assert.That(text, Does.Not.Contain("Pumpkin Greeter"));
        Assert.That(text, Does.Not.Contain("Rexford"));
        Assert.That(text, Does.Contain("Valdor"));
        Assert.That(text, Does.Contain("Pumpkin Vendor"), "type must match too");
    }

    [Test]
    public void IgnoringEverythingOfAKindRemovesItsFile()
    {
        _sb.Apply(Npcs("Rexford"), CommitMode.Never);
        WriteIgnore("{\"match\":{\"name~\":\".\"},\"reason\":\"all\"}");
        var outcome = _sb.Apply(Npcs("Rexford"), CommitMode.Never);
        Assert.That(outcome.Deleted, Is.EquivalentTo(new[] { Locations, Avoid }));
    }

    [Test]
    public void MalformedIgnoreFileIsALintErrorThatKeepsFilesAndSkipsTheCommit()
    {
        _sb.Apply(Npcs("Rexford"), CommitMode.Never);
        var before = _sb.Read(Locations);
        var commits = _sb.CommitCount();

        var bads = new[]
        {
            "{ not json",
            "{\"schema\":\"redox-navoverlay/observed-ignore/1\",\"ignore\":[{\"id\":\"x\"}]}",
            "{\"schema\":\"redox-navoverlay/observed-ignore/1\",\"ignore\":[{\"match\":{\"name~\":\"(\"},\"reason\":\"r\"}]}",
        };
        foreach (var bad in bads)
        {
            _sb.WriteHand("observed.ignore.json", bad);
            var outcome = _sb.Apply(Npcs("Rexford", "Valdor"), CommitMode.Now);
            Assert.That(outcome.LintFailed, Is.True, bad);
            Assert.That(outcome.Written, Is.Empty);
            Assert.That(outcome.Committed, Is.False);
            Assert.That(_sb.Read(Locations), Is.EqualTo(before));
        }

        Assert.That(_sb.CommitCount(), Is.EqualTo(commits));
    }

    // ------------------------------------------------------------ conflicts

    [Test]
    public void ConflictWithAHandWrittenEntryIsReportedButStillPublished()
    {
        _sb.WriteHand("atlas/locations.json",
            "{\"schema\":\"redox-navoverlay/locations/1\",\"server\":\"ilt\",\"ops\":[{\"op\":\"add\",\"id\":\"ilt-rexford\"," +
            "\"entry\":{\"name\":\"Rexford\",\"type\":\"NPC\",\"cell\":\"DA55001D\",\"x\":84.0,\"y\":105.3,\"z\":20.0},\"confidence\":\"manual\"}]}");
        var outcome = _sb.Apply(Npcs("Rexford", "Valdor"), CommitMode.Never);
        Assert.That(outcome.LintFailed, Is.False);
        var report = File.ReadAllText(_sb.Layout.ReportPath);
        Assert.That(report, Does.Contain("Conflicts with hand-written"));
        Assert.That(report, Does.Contain("obs-npc-da55-rexford"));
        Assert.That(report, Does.Contain("ilt-rexford"));
        Assert.That(report, Does.Not.Contain("obs-npc-da55-valdor"));
        Assert.That(_sb.Read(Locations), Does.Contain("obs-npc-da55-rexford"));
    }

    [Test]
    public void DuplicateIdWithAHandWrittenEntryBlocksPublishing()
    {
        _sb.WriteHand("atlas/locations.json",
            "{\"schema\":\"redox-navoverlay/locations/1\",\"server\":\"ilt\",\"ops\":[{\"op\":\"remove\",\"id\":\"obs-npc-da55-rexford\",\"match\":{\"name\":\"Old\"},\"confidence\":\"manual\"}]}");
        var outcome = _sb.Apply(Npcs("Rexford"), CommitMode.Never);
        Assert.That(outcome.Errors, Has.Some.Contain("duplicate id"));
        Assert.That(_sb.Exists(Locations), Is.False);
    }

    // ------------------------------------------------------------ needs-analysis flag and the run hook

    [Test]
    public void NeedsAnalysisFlagSurvivesARestartAndClearsAfterAPublish()
    {
        using (var db = ObserverDb.OpenWrite(_sb.DbPath, out _))
            ObserverMeta.SetNeedsAnalysis(db, true);

        using (var db = ObserverDb.OpenWrite(_sb.DbPath, out _))
        {
            Assert.That(ObserverMeta.NeedsAnalysisFlag(db), Is.True, "still set after reopening");

            _sb.Services.BuildPlan = (_, _, _) => throw new InvalidOperationException("analysis not available");
            _sb.Publisher.Publish(new ObserverContext(_sb.Options, db, false));
            Assert.That(ObserverMeta.NeedsAnalysisFlag(db), Is.True, "a failed analysis keeps the flag");

            _sb.Services.BuildPlan = (_, _, _) => Npcs("Rexford");
            _sb.Publisher.Publish(new ObserverContext(_sb.Options, db, false));
            Assert.That(ObserverMeta.NeedsAnalysisFlag(db), Is.False);
            Assert.That(ObserverMeta.Get(db, ObserverMeta.LastWrite), Is.Not.Null);
            Assert.That(ObserverMeta.Get(db, ObserverMeta.LastCommit), Is.Not.Null);
        }

        Assert.That(_sb.Exists(Locations), Is.True);
        Assert.That(_sb.Git("log", "-1", "--format=%s"), Does.StartWith("observer:"));
    }

    [Test]
    public void HookWithoutAMonoRootDoesNothing()
    {
        _sb.Options.MonoRoot = null;
        using var db = ObserverDb.OpenWrite(_sb.DbPath, out _);
        ObserverMeta.SetNeedsAnalysis(db, true);
        _sb.Services.BuildPlan = (_, _, _) => throw new AssertionException("must not analyse without a mono root");
        _sb.Publisher.Publish(new ObserverContext(_sb.Options, db, true));
        Assert.That(ObserverMeta.NeedsAnalysisFlag(db), Is.True);
    }

    // ------------------------------------------------------------ log

    [Test]
    public void LogAppendsAndRollsAtFiveMegabytes()
    {
        var file = Path.Combine(_sb.Root, "navdata", "learned", "ilt", "observer.log");
        var previous = ObserverLog.Configure(file);
        try
        {
            ObserverLog.Write("first line");
            ObserverLog.Write("second line");
            Assert.That(File.ReadAllLines(file), Has.Length.EqualTo(2));
            using (var fs = new FileStream(file, FileMode.Append)) fs.Write(new byte[ObserverLog.RollBytes]);
            ObserverLog.Write("after the roll");
            Assert.That(File.Exists(file + ".1"), Is.True);
            Assert.That(File.ReadAllText(file), Does.Contain("after the roll"));
            Assert.That(File.ReadAllText(file), Does.Not.Contain("first line"));
        }
        finally
        {
            ObserverLog.Configure(previous);
        }
    }
}
