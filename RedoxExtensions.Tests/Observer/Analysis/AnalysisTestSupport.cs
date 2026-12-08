#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using RedoxExtensions.Nav;
using RedoxExtensions.Observer;
using RedoxExtensions.Observer.Analysis;

namespace RedoxExtensions.Tests.Observer.Analysis;

/// <summary>Builds the lines of one spool file (made-up names only).</summary>
internal sealed class SpoolScript
{
    public string Day { get; }
    public int Pid { get; }
    public List<string> Lines { get; } = new();

    public SpoolScript(int pid, string day = "2026-12-01")
    {
        Pid = pid;
        Day = day;
        Lines.Add($"{{\"v\":1,\"type\":\"session\",\"t\":\"{T(0, 0)}\",\"event\":\"start\",\"recorder\":\"1.0.0\",\"pid\":{pid},\"server\":\"Test\"}}");
    }

    public string FileName => $"{Day}.{Pid}.jsonl";

    public string T(int hour, int minute, int second = 0) =>
        string.Create(CultureInfo.InvariantCulture, $"{Day}T{hour:00}:{minute:00}:{second:00}.000Z");

    public static string Pos(string cell, double x, double y, double z = 0) =>
        string.Create(CultureInfo.InvariantCulture, $"{{\"cell\":\"{cell}\",\"x\":{x:0.00},\"y\":{y:0.00},\"z\":{z:0.00}}}");

    public SpoolScript Sight(string t, long id, long wcid, string name, string cls, string cell, double x, double y, double z = 0)
    {
        Lines.Add($"{{\"v\":1,\"type\":\"sight\",\"t\":\"{t}\",\"id\":{id},\"wcid\":{wcid},\"name\":\"{name}\",\"class\":\"{cls}\",\"at\":{Pos(cell, x, y, z)}}}");
        return this;
    }

    public SpoolScript Visit(string t, string lb, string enter, int[][]? grid = null, string[]? cells = null, bool indoor = false)
    {
        var g = "[" + string.Join(",", (grid ?? Array.Empty<int[]>()).Select(p => $"[{p[0]},{p[1]}]")) + "]";
        var c = "[" + string.Join(",", (cells ?? Array.Empty<string>()).Select(s => $"\"{s}\"")) + "]";
        Lines.Add($"{{\"v\":1,\"type\":\"visit\",\"t\":\"{t}\",\"lb\":\"{lb}\",\"indoor\":{(indoor ? "true" : "false")},\"enter\":\"{enter}\"," +
                  $"\"leave\":\"{t}\",\"cells\":{c},\"grid\":{g}}}");
        return this;
    }

    public SpoolScript Teleport(string t, string from, string to, string? viaJson, bool settled = true)
    {
        Lines.Add($"{{\"v\":1,\"type\":\"portal\",\"t\":\"{t}\",\"enter\":\"{t}\",\"exit\":\"{t}\",\"settled\":{(settled ? "true" : "false")}," +
                  $"\"from\":{from},\"to\":{to},\"via\":{viaJson ?? "null"}}}");
        return this;
    }

    public static string ViaUse(string t, long id, long wcid, string name, string cls, string at) =>
        $"{{\"type\":\"use\",\"t\":\"{t}\",\"id\":{id},\"wcid\":{wcid},\"name\":\"{name}\",\"class\":\"{cls}\",\"at\":{at}}}";

    public static string ViaItem(string t, string name) =>
        $"{{\"type\":\"useItem\",\"t\":\"{t}\",\"id\":-256000000,\"wcid\":5678,\"name\":\"{name}\"}}";

    public static string ViaCast(string t, int spell, string name) =>
        $"{{\"type\":\"cast\",\"t\":\"{t}\",\"spell\":{spell},\"spellName\":\"{name}\",\"target\":0}}";

    public void WriteTo(string dir) =>
        File.WriteAllText(Path.Combine(dir, FileName), string.Concat(Lines.Select(l => l + "\n")), new UTF8Encoding(false));
}

/// <summary>Hand-made atlases and an ingest-then-analyse helper.</summary>
internal sealed class AnalysisSandbox : IDisposable
{
    public ObserverSandbox Sandbox { get; } = new();
    public ObserverOptions Options { get; }

    public AnalysisSandbox()
    {
        Options = new ObserverOptions { Server = "ilt", SpoolDir = Sandbox.Spool, DbPath = Sandbox.DbPath };
    }

    public SqliteConnection Ingest(params SpoolScript[] scripts)
    {
        foreach (var s in scripts)
            s.WriteTo(Sandbox.Spool);
        var db = Sandbox.OpenDb();
        new Ingestor(db, Sandbox.Spool).IngestAll(false);
        return db;
    }

    public PublishPlan Plan(NavAtlas? atlas, DateTime? now, params SpoolScript[] scripts)
    {
        using var db = Ingest(scripts);
        return Analyzer.BuildPlan(Options, db, now ?? new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc), atlas ?? NavAtlas.Create());
    }

    public void Dispose() => Sandbox.Dispose();

    public static string Json(PublishPlan plan)
    {
        var o = new JsonObject
        {
            ["items"] = new JsonArray(plan.Items.Select(i => (JsonNode)new JsonObject
            {
                ["file"] = i.File, ["id"] = i.Id, ["key"] = i.EntityKey, ["code"] = i.Code, ["type"] = i.Type, ["name"] = i.Name,
                ["json"] = i.Json.DeepClone(),
            }).ToArray()),
            ["doors"] = new JsonArray(plan.Doors.Select(d => (JsonNode)d.DeepClone()).ToArray()),
            ["pending"] = new JsonArray(plan.Pending.Select(d => (JsonNode)d.DeepClone()).ToArray()),
            ["report"] = new JsonArray(plan.Report.Select(r => (JsonNode)new JsonObject { ["c"] = r.Code, ["i"] = r.Id, ["t"] = r.Text }).ToArray()),
            ["counts"] = new JsonObject(plan.Counts.Select(c => KeyValuePair.Create(c.Key, (JsonNode?)c.Value))),
        };
        return o.ToJsonString();
    }
}

internal static class TestAtlas
{
    public static MapLocation Loc(string name, string type, string cell, double x, double y, string layer = "base", string? op = null)
    {
        var c = Convert.ToUInt32(cell, 16);
        return new MapLocation(name, type, WorldPoint.FromCell(c, x, y, 0), null, layer, op) { CellId = cell };
    }

    public static MapPortal Portal(string name, string cell, double x, double y, string? destCell = null, double dx = 0, double dy = 0,
                                   string? spawnGroup = null, string layer = "base")
    {
        var c = Convert.ToUInt32(cell, 16);
        WorldPoint? dest = destCell == null ? null : WorldPoint.FromCell(Convert.ToUInt32(destCell, 16), dx, dy, 0);
        return new MapPortal(WorldPoint.FromCell(c, x, y, 0), null, name, dest, 0, 0, layer, null, spawnGroup, null) { CellId = cell };
    }

    public static MapRecall Recall(int spell, string name, string cell, double x, double y, string layer = "base")
    {
        var c = Convert.ToUInt32(cell, 16);
        return new MapRecall(spell, name, WorldPoint.FromCell(c, x, y, 0), null, layer, null, new JsonObject());
    }

    public static TownNetItem TnItem(string section, string name, string cell, double x, double y) =>
        new(section, name, name, new CellPos(Convert.ToUInt32(cell, 16), x, y, 0), "base", null, new JsonObject());

    public static TownNetwork TownNet(params TownNetItem[] exits) =>
        new(Array.Empty<TownNetItem>(), Array.Empty<TownNetItem>(), exits, Array.Empty<TownNetItem>(), Array.Empty<TownNetItem>(),
            Array.Empty<StaleWalk>());
}
