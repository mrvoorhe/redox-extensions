#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using RedoxExtensions.Observer;
using RedoxExtensions.Observer.Publishing;

namespace RedoxExtensions.Tests.Observer.Publishing;

/// <summary>A temp mono repo (git init, navdata/overlay/ilt, meta-tools) plus a publisher whose clock and
/// environment the test controls.</summary>
internal sealed class PubSandbox : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "obs-pub-" + Guid.NewGuid().ToString("N"));
    public string Server => "ilt";
    public DateTime Now { get; set; } = DateTime.UtcNow;
    public ObserverServices Services { get; }
    public ObserverOptions Options { get; }
    public OverlayPublisher Publisher { get; }
    public OverlayLayout Layout { get; }
    public string DbPath => Path.Combine(Root, "observer.db");

    public PubSandbox(bool git = true)
    {
        Directory.CreateDirectory(Path.Combine(Root, "meta-tools"));
        Directory.CreateDirectory(Path.Combine(Root, "navdata", "overlay", Server));
        File.WriteAllText(Path.Combine(Root, "README.md"), "mono\n");
        File.WriteAllText(Path.Combine(Root, ".gitignore"), "observer.db*\n/navdata/learned/\n");
        Layout = new OverlayLayout(Root, Server);
        Services = new ObserverServices
        {
            NowUtc = () => Now,
            GetEnv = _ => null,
            ExeDir = Root,
        };
        Options = new ObserverOptions { MonoRoot = Root, MonoRootExplicit = true, Server = Server, AutoCommit = true, DbPath = DbPath };
        Publisher = new OverlayPublisher(Services);
        if (git)
        {
            Git("init", "-q", "-b", "main");
            Git("config", "user.name", "Tester");
            Git("config", "user.email", "tester@example.invalid");
            Git("config", "commit.gpgsign", "false");
            Git("config", "core.autocrlf", "false");
            Git("add", "-A");
            Git("commit", "-q", "-m", "initial");
        }
    }

    public string Git(params string[] args) => GitWithEnv(null, args);

    public string GitWithEnv(Dictionary<string, string>? env, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(Root);
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (env != null) foreach (var (k, v) in env) psi.Environment[k] = v;
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync();
        var o = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)}: {err.Result}");
        return o.Trim();
    }

    public int CommitCount() => int.Parse(Git("rev-list", "--count", "HEAD"));

    public string Read(string rel) => File.ReadAllText(Layout.FilePath(rel));

    public bool Exists(string rel) => File.Exists(Layout.FilePath(rel));

    public void WriteHand(string rel, string text)
    {
        var p = Layout.FilePath(rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
    }

    public PublishOutcome Apply(PublishPlan plan, CommitMode mode = CommitMode.Auto) =>
        Publisher.Apply(Options, null, plan, mode);

    public void Dispose()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(Root, true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

internal static class Plans
{
    public const string Locations = "atlas/locations.observed.json";
    public const string Portals = "atlas/portals.observed.json";
    public const string Avoid = "geometry/avoid.observed.json";

    public static string Slug(string name) =>
        string.Concat(name.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-')).Trim('-');

    private static JsonObject Obj(string json) => JsonNode.Parse(json)!.AsObject();

    public static PlannedItem NpcLocation(string name, double x = 83.2, string cell = "DA55001D", string type = "NPC")
    {
        var id = $"obs-npc-da55-{Slug(name)}";
        var json = Obj($$$"""
            {"op":"add","id":"{{{id}}}","entry":{"name":"{{{name}}}","type":"{{{type}}}","cell":"{{{cell}}}","x":{{{x}}},"y":105.3,"z":20.0},
             "source":"observer","confidence":"observed","added":"2026-12-07",
             "evidence":{"sightings":3,"days":1,"first":"2026-12-07","last":"2026-12-07"}}
            """);
        return new PlannedItem(Locations, id, json, "npc:da55:" + Slug(name), "npc-new", type, name);
    }

    public static PlannedItem NpcAvoid(string name, double x = 83.2, string cell = "DA55001D")
    {
        var id = $"obs-avoid-da55-{Slug(name)}";
        var json = Obj($$$"""
            {"id":"{{{id}}}","kind":"npc","shape":"circle","at":{"cell":"{{{cell}}}","x":{{{x}}},"y":105.3,"z":20.0},
             "radius":1.7,"use":"steer","names":["{{{name}}}"],"source":"observer","added":"2026-12-07"}
            """);
        return new PlannedItem(Avoid, id, json, "npc:da55:" + Slug(name), "npc-new", "NPC", name);
    }

    public static PlannedItem Portal(string name)
    {
        var id = $"obs-portal-da55-{Slug(name)}";
        var json = Obj($$$"""
            {"op":"add","id":"{{{id}}}","entry":{"name":"{{{name}}}","cell":"DA55001D","x":10.0,"y":11.0,"z":2.0},
             "source":"observer","confidence":"observed","added":"2026-12-07"}
            """);
        return new PlannedItem(Portals, id, json, "portal:da55:" + Slug(name), "portal-missing", "Portal", name);
    }

    public static PublishPlan Plan(params PlannedItem[] items)
    {
        var plan = new PublishPlan { Server = "ilt" };
        plan.Items.AddRange(items);
        foreach (var g in items.GroupBy(i => i.Code))
            plan.Counts[g.Key] = g.Select(i => i.EntityKey).Distinct().Count();
        return plan;
    }

    public static PublishPlan Npcs(params string[] names) =>
        Plan(names.SelectMany(n => new[] { NpcLocation(n), NpcAvoid(n) }).ToArray());
}
