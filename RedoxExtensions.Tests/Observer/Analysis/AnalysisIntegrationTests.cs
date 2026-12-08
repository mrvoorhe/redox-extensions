#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using NUnit.Framework;
using RedoxExtensions.Nav;
using RedoxExtensions.Observer;
using RedoxExtensions.Observer.Analysis;
using static RedoxExtensions.Tests.Observer.Analysis.TestAtlas;

namespace RedoxExtensions.Tests.Observer.Analysis;

[TestFixture]
[Category("Observer")]
public class AnalysisIntegrationTests
{
    private AnalysisSandbox _sb = null!;
    private string _overlay = "";

    [SetUp]
    public void SetUp()
    {
        _sb = new AnalysisSandbox();
        _overlay = Path.Combine(_sb.Sandbox.Root, "overlay");
    }

    [TearDown]
    public void TearDown() => _sb.Dispose();

    // A little of everything: new and moved NPCs, a spawn group with a destination, a recall mismatch, a gem and an absent NPC.
    private (SpoolScript[] Scripts, NavAtlas Atlas) Everything()
    {
        var atlas = NavAtlas.Create(
            locations: new[] { Loc("Bert Fisher", "Vendor", "DA55001D", 30, 60), Loc("Old Guard", "NPC", "DA55001D", 30, 30) },
            recalls: new[] { Recall(2020, "Recall Far Camp", "DA55001D", 30, 30) });
        var d1 = new SpoolScript(100);
        var d2 = new SpoolScript(101, "2026-12-02");
        d1.Sight(d1.T(18, 0), 1879048200, 40002, "Infinite Leaftide Buffer", "Npc", "DA55001D", 83.8, 106.3, 20);
        d1.Sight(d1.T(18, 0, 1), 1879048201, 40003, "Overseer Oliver", "Npc", "DA55001D", 82.2, 105.8, 20);
        d1.Sight(d1.T(18, 0, 2), 2, 2, "Bert Fisher", "Vendor", "DA55001D", 40, 60);
        d1.Sight(d1.T(18, 0, 3), 3, 3, "Cellar Keeper", "Npc", "01A30105", 3, 4, -6);
        d1.Sight(d1.T(18, 0, 4), 4, 4, "Life Stone", "Lifestone", "DA55001D", 150, 20);
        d1.Sight(d1.T(18, 0, 5), 5, 5, "Oak Door", "Door", "DA55001D", 90, 90);
        for (var i = 0; i < 3; i++)
        {
            var at = SpoolScript.Pos("DA55001D", 20 + i * 30, 120);
            d1.Sight(d1.T(19, i * 20), 5000 + i, 777, "Wandering Portal", "Portal", "DA55001D", 20 + i * 30, 120);
            d1.Teleport(d1.T(19, i * 20, 30), at, SpoolScript.Pos("00070145", 70 + i, -80),
                SpoolScript.ViaUse(d1.T(19, i * 20, 20), 5000 + i, 777, "Wandering Portal", "Portal", at));
        }

        foreach (var m in new[] { 1, 5 })
        {
            d1.Teleport(d1.T(20, m), SpoolScript.Pos("00070145", 70, -80), SpoolScript.Pos("DA55001D", 130 + m, 130),
                SpoolScript.ViaCast(d1.T(20, m), 2020, "Recall Far Camp"));
            d1.Teleport(d1.T(21, m), SpoolScript.Pos("DA55001D", 30, 30), SpoolScript.Pos("00070145", 70, -80),
                SpoolScript.ViaItem(d1.T(21, m), "Test Sending Gem"));
        }

        for (var i = 0; i < 2; i++)
            d1.Visit(d1.T(10 + i, 5), "DA55", d1.T(10 + i, 0), new[] { new[] { 1, 1 } });
        d2.Visit(d2.T(10, 5), "DA55", d2.T(10, 0), new[] { new[] { 1, 1 } });
        return (new[] { d1, d2 }, atlas);
    }

    private void WritePlan(PublishPlan plan, string serverDir)
    {
        foreach (var group in plan.Items.GroupBy(i => i.File))
        {
            var path = Path.Combine(serverDir, group.Key.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var kind = Path.GetFileName(path).Split('.')[0];
            var doc = new JsonObject { ["schema"] = $"redox-navoverlay/{kind}/1", ["server"] = "ilt" };
            doc[kind == "avoid" ? "entries" : "ops"] = new JsonArray(group.Select(i => i.Json.DeepClone()).ToArray());
            File.WriteAllText(path, doc.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }
    }

    [Test]
    public void TheEverythingScenarioCoversEveryCode()
    {
        var (scripts, atlas) = Everything();
        var plan = _sb.Plan(atlas, null, scripts);

        foreach (var code in new[] { "npc-new", "npc-moved", "portal-spots", "recall-mismatch", "teleport-new", "absent", "lifestone-new", "door" })
            Assert.That(plan.Counts.GetValueOrDefault(code), Is.GreaterThan(0), code);
        Assert.That(plan.Items.Select(i => i.File).Distinct().OrderBy(f => f, StringComparer.Ordinal), Is.EqualTo(new[]
        {
            "atlas/locations.observed.json", "atlas/portals.observed.json", "atlas/recalls.observed.json", "atlas/teleports.observed.json",
            "geometry/avoid.observed.json",
        }));
    }

    [Test]
    public void PublishedFilesLoadThroughTheOverlayLoaderAndTheAtlasMerge()
    {
        var (scripts, atlas) = Everything();
        var plan = _sb.Plan(atlas, null, scripts);
        var ilt = Path.Combine(_overlay, "ilt");
        WritePlan(plan, ilt);

        var loc = new NavDataLocation(null, "test", null, null, NavDataState.NotInstalled, "full", null, "ilt", _overlay,
            new[] { new OverlayLayer("ilt", ilt) }, Array.Empty<string>());
        var overlay = NavOverlay.Load(loc);
        var merged = NavAtlas.Load(loc, overlay);

        Assert.That(overlay.Warnings, Is.Empty);
        Assert.That(overlay.AvoidAreas.Select(a => a.Id), Does.Contain("obs-avoid-da55-overseer-oliver"));
        var circle = overlay.AvoidAreas.Single(a => a.Id == "obs-avoid-da55-overseer-oliver");
        Assert.That(circle.Radius, Is.EqualTo(1.7));
        Assert.That(circle.Hard, Is.False, "use steer");
        Assert.That(circle.Names, Is.EqualTo(new[] { "Overseer Oliver" }));
        Assert.That(merged.Warnings.Where(w => !w.StartsWith("overlay-unmatched", StringComparison.Ordinal)), Is.Empty);
        Assert.That(merged.Locations.Any(l => l.Name == "Overseer Oliver" && l.Type == "NPC" && l.Layer == "ilt"), Is.True);
        var spots = merged.Portals.Where(p => p.Name == "Wandering Portal").ToList();
        Assert.That(spots, Has.Count.EqualTo(3));
        Assert.That(spots.Select(p => p.SpawnGroup).Distinct(), Is.EqualTo(new[] { "obs-portalgroup-da55-wandering-portal" }));
        Assert.That(spots.All(p => p.Tags != null && p.Tags.Contains("spawn-spot")), Is.True);
        Assert.That(spots.All(p => p.Destination != null), Is.True);
        Assert.That(merged.Teleports.Any(t => t.Kind == "gem" && t.Name == "Test Sending Gem"), Is.True);
    }

    [Test]
    public void PublishedFilesPassTheOverlayLint()
    {
        var (scripts, atlas) = Everything();
        var plan = _sb.Plan(atlas, null, scripts);
        WritePlan(plan, Path.Combine(_overlay, "ilt"));
        var root = NavDataLocator.FindMonoRoot(Environment.GetEnvironmentVariable);
        if (root == null || !File.Exists(Path.Combine(root, "meta-tools", "navoverlay.py")))
            Assert.Ignore("mono repo not found");

        var psi = new ProcessStartInfo("py")
        {
            WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        };
        foreach (var a in new[] { "meta-tools/navoverlay.py", "lint", "--overlay", _overlay, "--server", "ilt", "--json" })
            psi.ArgumentList.Add(a);
        Process? p;
        try
        {
            p = Process.Start(psi);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Assert.Ignore("py not available");
            return;
        }

        using (p!)
        {
            var output = p.StandardOutput.ReadToEnd();
            var err = p.StandardError.ReadToEnd();
            p.WaitForExit();
            Assert.That(p.ExitCode, Is.EqualTo(0), output + err);
            var json = JsonNode.Parse(output)!;
            Assert.That(json["errors"]!.AsArray(), Is.Empty);
            Assert.That(json["files"]!.GetValue<int>(), Is.EqualTo(5));
        }
    }

    [Test]
    public void IncludeObservedFalseLeavesOutObservedFilesAndTheLearnedLayer()
    {
        var ilt = Path.Combine(_overlay, "ilt");
        var learned = Path.Combine(_overlay, "learned-ilt");
        void Put(string dir, string rel, string json)
        {
            var path = Path.Combine(dir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, json);
        }

        string Circle(string id) => "{\"id\":\"" + id + "\",\"kind\":\"npc\",\"shape\":\"circle\",\"at\":{\"cell\":\"DA55001D\",\"x\":10,\"y\":10,\"z\":0},\"radius\":1.7}";
        string Add(string id, string name) => "{\"op\":\"add\",\"id\":\"" + id + "\",\"confidence\":\"manual\",\"entry\":{\"name\":\"" + name +
                                              "\",\"type\":\"NPC\",\"cell\":\"DA55001D\",\"x\":20,\"y\":20,\"z\":0}}";
        Put(ilt, "geometry/avoid.json", "{\"schema\":\"redox-navoverlay/avoid/1\",\"entries\":[" + Circle("hand-circle") + "]}");
        Put(ilt, "geometry/avoid.observed.json", "{\"schema\":\"redox-navoverlay/avoid/1\",\"entries\":[" + Circle("obs-avoid-da55-x") + "]}");
        Put(ilt, "geometry/links.observed.json", "{\"schema\":\"redox-navoverlay/links/1\",\"entries\":[]}");
        Put(ilt, "atlas/locations.json", "{\"schema\":\"redox-navoverlay/locations/1\",\"ops\":[" + Add("hand-npc", "Hand Npc") + "]}");
        Put(ilt, "atlas/locations.observed.json", "{\"schema\":\"redox-navoverlay/locations/1\",\"ops\":[" + Add("obs-npc-da55-seen", "Seen Npc") + "]}");
        Put(learned, "geometry/avoid.json", "{\"schema\":\"redox-navoverlay/avoid/1\",\"entries\":[" + Circle("learned-circle") + "]}");
        var loc = new NavDataLocation(null, "test", null, null, NavDataState.NotInstalled, "full", null, "ilt", _overlay,
            new[] { new OverlayLayer("ilt", ilt), new OverlayLayer("learned", learned) }, Array.Empty<string>());

        var all = NavOverlay.Load(loc);
        Assert.That(all.AvoidAreas.Select(a => a.Id).OrderBy(i => i, StringComparer.Ordinal),
            Is.EqualTo(new[] { "hand-circle", "learned-circle", "obs-avoid-da55-x" }), "the default is unchanged");
        Assert.That(NavAtlas.Load(loc, all).Locations.Select(l => l.Name).OrderBy(n => n, StringComparer.Ordinal), Is.EqualTo(new[] { "Hand Npc", "Seen Npc" }));

        var own = NavOverlay.Load(loc, includeObserved: false);
        Assert.That(own.AvoidAreas.Select(a => a.Id), Is.EqualTo(new[] { "hand-circle" }));
        Assert.That(NavAtlas.Load(loc, own).Locations.Select(l => l.Name), Is.EqualTo(new[] { "Hand Npc" }));
        Assert.That(own.Layers.Single(l => l.Name == "learned").Exists, Is.False);
    }

    // ------------------------------------------------------------------------------------------------------ commands

    [Test]
    public void DryRunPrintsThePlanAndWritesNothing()
    {
        var (scripts, atlas) = Everything();
        using (var db = _sb.Ingest(scripts))
        {
        }

        var before = File.GetLastWriteTimeUtc(_sb.Sandbox.DbPath);
        var sw = new StringWriter();
        var code = AnalysisCommands.Analyse(_sb.Options, sw, dryRun: true, atlas, new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc));

        Assert.That(code, Is.EqualTo(0));
        var text = sw.ToString();
        Assert.That(text, Does.Contain("dry run"));
        Assert.That(text, Does.Contain("npc-new"));
        Assert.That(text, Does.Contain("obs-npc-da55-overseer-oliver  npc-new  Overseer Oliver"));
        Assert.That(text, Does.Contain("obs-absent-da55-old-guard"));
        using var db2 = _sb.Sandbox.OpenDb();
        Assert.That(ObserverDb.Count(db2, "entity"), Is.EqualTo(0));
        Assert.That(ObserverDb.Count(db2, "verdict"), Is.EqualTo(0));
        Assert.That(File.GetLastWriteTimeUtc(_sb.Sandbox.DbPath), Is.EqualTo(before));
    }

    [Test]
    public void AnalyseWithoutDryRunStoresEntitiesAndVerdicts()
    {
        var (scripts, atlas) = Everything();
        using (var db = _sb.Ingest(scripts))
        {
        }

        Assert.That(AnalysisCommands.Analyse(_sb.Options, new StringWriter(), dryRun: false, atlas, null), Is.EqualTo(0));
        using var db2 = _sb.Sandbox.OpenDb();
        Assert.That(ObserverDb.Count(db2, "entity"), Is.GreaterThan(0));
        Assert.That(ObserverDb.Count(db2, "verdict"), Is.GreaterThan(0));
    }

    [Test]
    public void ExplainShowsTheEvidenceBehindAnIdAndAName()
    {
        var (scripts, atlas) = Everything();
        using (var db = _sb.Ingest(scripts))
        {
        }

        var byId = new StringWriter();
        Assert.That(AnalysisCommands.Explain(_sb.Options, "obs-npc-da55-overseer-oliver", byId, atlas, null), Is.EqualTo(0));
        Assert.That(byId.ToString(), Does.Contain("1 sightings on 1 day(s)").And.Contain("npc-new").And.Contain("Overseer Oliver"));

        var byName = new StringWriter();
        Assert.That(AnalysisCommands.Explain(_sb.Options, "wandering", byName, atlas, null), Is.EqualTo(0));
        Assert.That(byName.ToString(), Does.Contain("spawn group obs-portalgroup-da55-wandering-portal").And.Contain("teleport"));

        var absent = new StringWriter();
        Assert.That(AnalysisCommands.Explain(_sb.Options, "obs-absent-da55-old-guard", absent, atlas, null), Is.EqualTo(0));
        Assert.That(absent.ToString(), Does.Contain("3 covering visits"));

        var gem = new StringWriter();
        Assert.That(AnalysisCommands.Explain(_sb.Options, "obs-teleport-0007-test-sending-gem", gem, atlas, null), Is.EqualTo(0));
        Assert.That(gem.ToString(), Does.Contain("useItem"));

        var none = new StringWriter();
        Assert.That(AnalysisCommands.Explain(_sb.Options, "nobody-here", none, atlas, null), Is.EqualTo(1));
        Assert.That(none.ToString(), Does.Contain("nothing matches"));
    }

    // ------------------------------------------------------------------------------------------------------ the real atlas

    [Test]
    public void AgainstTheInstalledAtlasTheShoushiBufferIsNewAndTownNetworkPortalsAreNotMissing()
    {
        var root = NavDataLocator.FindMonoRoot(Environment.GetEnvironmentVariable);
        if (root == null)
            Assert.Ignore("mono repo not found");
        var options = new ObserverOptions { MonoRoot = root, Server = "ilt", SpoolDir = _sb.Sandbox.Spool, DbPath = _sb.Sandbox.DbPath };
        NavAtlas atlas;
        try
        {
            atlas = Analyzer.LoadAtlas(options);
        }
        catch (NavDataException e)
        {
            Assert.Ignore("nav data is not installed: " + e.Message);
            return;
        }

        if (atlas.TownNet.Exits.Count + atlas.TownNet.Entries.Count == 0)
            Assert.Ignore("the installed nav data has no townnet.json");

        // The fixture spool plus a sighting for every Town Network entry and exit the atlas knows (the "53 portals").
        File.Copy(Spool.FixturePath, _sb.Sandbox.SpoolFile(Spool.FixtureName));
        var tn = new SpoolScript(4243);
        var n = 0;
        foreach (var i in atlas.TownNet.Entries.Concat(atlas.TownNet.Exits).Where(i => i.Cell != null))
        {
            var c = i.Cell!.Value;
            tn.Sight(tn.T(18, n / 60, n % 60), 1000 + n, 42000 + n, i.Name, "Portal", c.Landcell.ToString("X8"), c.X, c.Y, c.Z);
            n++;
        }

        tn.WriteTo(_sb.Sandbox.Spool);
        using var db = _sb.Sandbox.OpenDb();
        new Ingestor(db, _sb.Sandbox.Spool).IngestAll(false);

        var plan = Analyzer.BuildPlan(options, db, new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc));

        var buffer = plan.Items.Single(i => i.Id == "obs-npc-da55-infinite-leaftide-buffer");
        Assert.That(buffer.Code, Is.EqualTo("npc-new"));
        var dx = buffer.Json["entry"]!["x"]!.GetValue<double>() - 83.2;
        var dy = buffer.Json["entry"]!["y"]!.GetValue<double>() - 105.3;
        Assert.That(Math.Sqrt(dx * dx + dy * dy), Is.LessThan(1.5), "the hand-entered circle is at 83.2, 105.3");
        Assert.That(plan.Items.Any(i => i.Id == "obs-avoid-da55-infinite-leaftide-buffer"), Is.True);
        Assert.That(plan.Counts.GetValueOrDefault("absent"), Is.EqualTo(0), "no landblock was visited three times");

        Assert.That(n, Is.GreaterThan(40), "the atlas has the Town Network portals");
        var missing = plan.Items.Where(i => i.Code is "portal-missing" or "portal-spots").Select(i => i.Name).ToList();
        Assert.That(missing, Is.EqualTo(new[] { "Shoushi Portal" }), "only the fixture's made-up portal is unknown; the Town Network ones are confirmed");
        Assert.That(plan.Counts.GetValueOrDefault("confirmed"), Is.GreaterThanOrEqualTo(1));
        TestContext.Out.WriteLine("counts: " + string.Join(", ", plan.Counts.Select(c => $"{c.Key}={c.Value}")));
    }
}
