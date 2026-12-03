using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

using NUnit.Framework;

using RedoxExtensions.Nav;

namespace RedoxExtensions.Tests.Nav.RealData;

[TestFixture]
[Category("NavData")]
public class LegsParityTests
{
    private sealed record Leg(string Meta, string Nav, int Index, List<WorldPoint> Points, bool Indoor, bool Best);

    private sealed record Row(Leg Leg, PathResult Result, double ProvenLength, double Ratio, double MaxDeviation);

    private static List<Leg> ReadLegs(string path)
    {
        var legs = new List<Leg>();
        foreach (var node in JsonNode.Parse(File.ReadAllText(path)).AsArray())
        {
            var o = node.AsObject();
            var points = o["points"].AsArray().Select(p =>
            {
                var v = p.AsArray();
                return WorldPoint.FromNav((double)v[1], (double)v[0], (double)v[2]);
            }).ToList();
            legs.Add(new Leg(o["meta"]?.ToString() ?? "", o["nav"]?.ToString() ?? "", (int?)o["leg_index"] ?? -1, points,
                o["indoor_suspect"]?.GetValueKind() == JsonValueKind.True, o["best_test_leg"]?.GetValueKind() == JsonValueKind.True));
        }

        return legs;
    }

    private static double SegmentDistance(double px, double py, WorldPoint a, WorldPoint b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y, l2 = dx * dx + dy * dy;
        var t = l2 < 1e-12 ? 0 : Math.Clamp(((px - a.X) * dx + (py - a.Y) * dy) / l2, 0, 1);
        return Math.Sqrt(Math.Pow(a.X + t * dx - px, 2) + Math.Pow(a.Y + t * dy - py, 2));
    }

    private static double DistanceToLine(double x, double y, IReadOnlyList<WorldPoint> line)
    {
        if (line.Count == 1)
            return Math.Sqrt(Math.Pow(x - line[0].X, 2) + Math.Pow(y - line[0].Y, 2));
        var best = double.MaxValue;
        for (var i = 1; i < line.Count; i++)
            best = Math.Min(best, SegmentDistance(x, y, line[i - 1], line[i]));
        return best;
    }

    private static double MaxDeviation(IReadOnlyList<WorldPoint> from, IReadOnlyList<WorldPoint> to)
    {
        if (from.Count < 2 || to.Count == 0)
            return double.NaN;
        var max = 0.0;
        for (var i = 0; i < from.Count; i++)
        {
            var a = from[i];
            max = Math.Max(max, DistanceToLine(a.X, a.Y, to));
            if (i == 0)
                continue;
            var b = from[i - 1];
            var n = Math.Max(1, (int)Math.Ceiling(a.FlatDistanceTo(b)));
            for (var k = 1; k < n; k++)
            {
                var t = (double)k / n;
                max = Math.Max(max, DistanceToLine(b.X + (a.X - b.X) * t, b.Y + (a.Y - b.Y) * t, to));
            }
        }

        return max;
    }

    private static double Length(IReadOnlyList<WorldPoint> line)
    {
        var total = 0.0;
        for (var i = 1; i < line.Count; i++)
            total += line[i - 1].FlatDistanceTo(line[i]);
        return total;
    }

    private static double Median(List<double> values)
    {
        values.Sort();
        return values.Count == 0 ? double.NaN : values[values.Count / 2];
    }

    private static List<Row> Run(NavData data, IEnumerable<Leg> legs)
    {
        var planner = data.CreatePlanner();
        var rows = new List<Row>();
        foreach (var leg in legs)
        {
            var result = planner.FindPath(leg.Points[0], leg.Points[^1], new PathOptions { Guard = DetourGuard.None });
            var mesh = result.Corners.Select(c => c.At).ToList();
            var proven = Length(leg.Points);
            rows.Add(new Row(leg, result, proven, result.HasPath && proven > 0 ? result.Length2D / proven : double.NaN, MaxDeviation(mesh, leg.Points)));
        }

        return rows;
    }

    [Test]
    public void OutdoorLegsMatchTheHarness()
    {
        using var data = RealDataLocator.OpenOrSkip();
        var legs = ReadLegs(RealDataLocator.LegsOrSkip()).Where(l => !l.Indoor && l.Points.Count >= 2).ToList();
        Assert.That(legs.Count, Is.EqualTo(87));

        var rows = Run(data, legs);
        var complete = rows.Where(r => r.Result.Status == PathStatus.Ok).ToList();
        var ratio = Median(complete.Select(r => r.Ratio).Where(r => !double.IsNaN(r)).ToList());
        var deviation = Median(complete.Select(r => r.MaxDeviation).ToList());

        var summary = new JsonObject
        {
            ["legs"] = rows.Count, ["complete"] = complete.Count,
            ["partial"] = rows.Count(r => r.Result.Status == PathStatus.Partial),
            ["none"] = rows.Count(r => !r.Result.HasPath),
            ["medianLenRatio"] = ratio, ["medianMaxDeviationM"] = deviation,
        };
        var report = new JsonObject
        {
            ["summary"] = summary,
            ["legs"] = new JsonArray(rows.Select(r => (JsonNode)new JsonObject
            {
                ["meta"] = r.Leg.Meta, ["nav"] = r.Leg.Nav, ["leg_index"] = r.Leg.Index, ["status"] = r.Result.Status.ToString(),
                ["mode"] = r.Result.Mode, ["note"] = r.Result.Note, ["mesh_len_m"] = Math.Round(r.Result.Length2D, 1),
                ["ratio"] = double.IsNaN(r.Ratio) ? null : Math.Round(r.Ratio, 3), ["max_dev_m"] = double.IsNaN(r.MaxDeviation) ? null : Math.Round(r.MaxDeviation, 2),
                ["corners"] = r.Result.Corners.Count, ["gaps"] = r.Result.Gaps,
            }).ToArray()),
        };
        var outPath = Path.Combine(TestContext.CurrentContext.WorkDirectory, "compare.json");
        File.WriteAllText(outPath, report.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        TestContext.Out.WriteLine(summary.ToJsonString());
        TestContext.Out.WriteLine("wrote " + outPath);

        Assert.That(complete.Count, Is.GreaterThanOrEqualTo(82), summary.ToJsonString());
        Assert.That(ratio, Is.InRange(0.92, 0.98), summary.ToJsonString());
        Assert.That(deviation, Is.LessThanOrEqualTo(6.0), summary.ToJsonString());
    }

    [Test]
    public void ArwicTownNorthRouteIsFiveCornersNearTheProvenLength()
    {
        using var data = RealDataLocator.OpenFullOrMiniOrSkip(out _);
        var leg = ReadLegs(RealDataLocator.LegsOrSkip()).First(l => l.Nav.Contains("Arwic TN Route") && !l.Indoor);

        var row = Run(data, new[] { leg })[0];

        Assert.That(row.Result.Status, Is.EqualTo(PathStatus.Ok), row.Result.Note);
        Assert.That(row.Result.Corners.Count, Is.InRange(3, 7));
        Assert.That(row.Ratio, Is.EqualTo(0.98).Within(0.04));
    }

    [Test]
    public void NeftetLongLegPlansInDirectAndGraphMode()
    {
        using var data = RealDataLocator.OpenOrSkip();
        var leg = ReadLegs(RealDataLocator.LegsOrSkip()).FirstOrDefault(l => l.Meta == "aKTNeftet" && l.Nav.Contains("gotoloop1") && l.Index == 6);
        if (leg == null)
            Assert.Ignore("leg not in this legs.json");

        var planner = data.CreatePlanner();
        var direct = planner.FindPath(leg.Points[0], leg.Points[^1], new PathOptions());
        var graph = planner.FindPath(leg.Points[0], leg.Points[^1], new PathOptions { Mode = PathMode.Graph });

        Assert.That(direct.Status, Is.EqualTo(PathStatus.Ok), direct.Note);
        Assert.That(direct.Length2D, Is.InRange(300, 450));
        Assert.That(graph.Status, Is.EqualTo(PathStatus.Ok), graph.Note);
        Assert.That(graph.Mode, Is.EqualTo("graph"));
        Assert.That(graph.Length2D, Is.EqualTo(direct.Length2D).Within(direct.Length2D * 0.15));
    }

    [Test]
    public void AutoModeKeepsTheHarnessAnswerOnADirectHop()
    {
        using var data = RealDataLocator.OpenFullOrMiniOrSkip(out var mini);
        var planner = data.CreatePlanner();
        var from = WorldPoint.FromNav(56.6450, 33.2676);
        var to = WorldPoint.FromNav(56.7807, 33.5793);

        var auto = planner.FindPath(from, to, new PathOptions());
        var direct = planner.FindPath(from, to, new PathOptions { Mode = PathMode.Direct });

        Assert.That(auto.Mode, Is.EqualTo("direct"));
        Assert.That(auto.Length2D, Is.EqualTo(direct.Length2D).Within(0.01));
        Assert.That(data.Portals, Is.Not.Empty);
        if (!mini)
            Assert.That(data.SetId, Is.Not.Empty);
    }
}
