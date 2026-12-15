using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

using RedoxExtensions.AgentCli.NavEmit;
using RedoxExtensions.Nav;

namespace RedoxExtensions.AgentCli;

/// <summary>
/// rectl nav clearance --points &lt;file.json|-&gt;: how close polylines (nav coordinates) come to the navmesh's walls,
/// every segment sampled every step meters, with NavData opened once.
/// </summary>
public partial class Cli
{
    private const string ClearanceUsage =
        "usage: rectl nav clearance --points <file.json|-> [--step <m>] [--max <m>] [--min <m>] [--depth-max <m>] [--strict-z] [--samples]";

    private int NavClearance(Arguments parsed)
    {
        JsonNode input;
        double step, max, min, depthMax;
        bool strictZ;
        List<(string Id, List<WorldPoint> Points)> lines;
        try
        {
            var source = parsed.Get("points") ?? throw new RequestException(ClearanceUsage);
            input = JsonNode.Parse(source == "-" ? Console.In.ReadToEnd() : File.ReadAllText(source)) ?? throw new RequestException("empty input");
            var top = input as JsonObject;
            double Num(string name, double fallback)
            {
                if (parsed.Get(name) is { } s)
                    return double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
                return top?[name] is JsonValue v ? (double)v : fallback;
            }

            step = Num("step", 0.5);
            max = Num("max", 5.0);
            min = Num("min", double.NaN);
            depthMax = Num("depth-max", 6.0);
            strictZ = parsed.Has("strict-z") || top?["strict_z"] is JsonValue sz && (bool)sz;
            if (!(step >= 0.05) || !(max > 0) || !(depthMax > 0))
                throw new RequestException("step must be at least 0.05, max and depth-max above 0");
            lines = ClearanceLines(input);
        }
        catch (Exception e) when (e is RequestException or JsonException or IOException or FormatException or InvalidOperationException)
        {
            this._err.WriteLine("nav clearance: " + e.Message);
            return ExitUsage;
        }

        var clock = Stopwatch.StartNew();
        using var data = this.NavOpen(parsed, out _);
        var openMs = clock.ElapsedMilliseconds;
        var planner = data.CreatePlanner();
        var dump = parsed.Has("samples");
        var total = 0;
        var tight = 0;
        var outLines = new JsonArray();
        foreach (var (id, points) in lines)
        {
            var segments = new JsonArray();
            var lineMin = double.PositiveInfinity;
            int? lineWorst = null;
            var lineOff = 0;
            var lineDepth = 0.0;
            var lastZ = double.NaN;
            for (var i = 1; i < points.Count; i++)
            {
                var a = points[i - 1];
                var b = points[i];
                var len = a.FlatDistanceTo(b);
                var n = Math.Max(1, (int)Math.Ceiling(len / step));
                var segMin = double.PositiveInfinity;
                WallProbe? worst = null;
                var off = 0;
                var zFixed = 0;
                var segDepth = 0.0;
                WorldPoint? firstOff = null, deepest = null;
                var all = dump ? new JsonArray() : null;
                for (var k = 0; k <= n; k++)
                {
                    var t = (double)k / n;
                    var x = a.X + (b.X - a.X) * t;
                    var y = a.Y + (b.Y - a.Y) * t;
                    double z;
                    if (a.HasZ && b.HasZ)
                        z = a.Z + (b.Z - a.Z) * t;
                    else if (!double.IsNaN(lastZ))
                        z = lastZ;
                    else if ((t < 0.5 ? a : b) is { HasZ: true } known)
                        z = known.Z;
                    else
                        z = planner.FloorsAt(x, y) is { Count: > 0 } floors ? floors[0] : double.NaN;

                    var given = a.HasZ && b.HasZ;
                    var p = planner.ProbeWall(new WorldPoint(x, y, z), max, looseZ: !given || !strictZ, depthMax: depthMax);
                    total++;
                    if (!p.OnMesh)
                    {
                        off++;
                        var sample = new WorldPoint(x, y, z);
                        firstOff ??= sample;
                        all?.Add(SampleJson(sample, null, p.Depth));
                        if (p.Depth > segDepth)
                        {
                            segDepth = p.Depth;
                            deepest = sample;
                        }

                        continue;
                    }

                    if (p.ZFixed && given)
                        zFixed++;
                    lastZ = p.Ground.Z;
                    all?.Add(SampleJson(p.Ground, p.Distance));
                    if (p.Distance < segMin)
                    {
                        segMin = p.Distance;
                        worst = p;
                    }
                }

                var seg = new JsonObject
                {
                    ["seg"] = i - 1,
                    ["length"] = J(len, 2),
                    ["samples"] = n + 1,
                    ["minWall"] = worst is null ? null : J(segMin, 2),
                    ["at"] = worst is { } w ? NavPointJson(w.Ground) : null,
                    ["wall"] = worst is { Wall: { } hit } wh
                        ? WallJson(hit, wh.NormalX, wh.NormalY)
                        : null,
                };
                seg["maxDepth"] = J(segDepth, 2);
                if (off > 0)
                {
                    seg["offMesh"] = new JsonObject { ["count"] = off, ["first"] = NavPointJson(firstOff!.Value) };
                    seg["deepest"] = deepest is { } dp ? NavPointJson(dp) : null;
                }

                if (zFixed > 0)
                    seg["zFixed"] = zFixed;
                lineDepth = Math.Max(lineDepth, segDepth);
                if (!double.IsNaN(min) && worst is { } ww)
                {
                    var isTight = segMin < min;
                    seg["tight"] = isTight;
                    if (isTight)
                    {
                        tight++;
                        if (ww.Wall is { } h)
                            seg["pushTo"] = NavPointJson(new WorldPoint(h.X + ww.NormalX * min, h.Y + ww.NormalY * min, ww.Ground.Z));
                    }
                }

                if (all != null)
                    seg["all"] = all;
                segments.Add(seg);
                lineOff += off;
                if (worst != null && segMin < lineMin)
                {
                    lineMin = segMin;
                    lineWorst = i - 1;
                }
            }

            outLines.Add(new JsonObject
            {
                ["id"] = id,
                ["points"] = points.Count,
                ["minWall"] = lineWorst == null ? null : J(lineMin, 2),
                ["worstSeg"] = lineWorst,
                ["offMesh"] = lineOff,
                ["maxDepth"] = J(lineDepth, 2),
                ["segments"] = segments,
            });
        }

        this.WriteJson(new JsonObject
        {
            ["step"] = step,
            ["max"] = max,
            ["min"] = J(min, 2),
            ["depthMax"] = depthMax,
            ["strictZ"] = strictZ,
            ["samples"] = total,
            ["tight"] = double.IsNaN(min) ? null : tight,
            ["openMs"] = openMs,
            ["ms"] = clock.ElapsedMilliseconds - openMs,
            ["lines"] = outLines,
        });
        return tight > 0 ? ExitFailed : ExitOk;
    }

    /// <summary>
    /// The polylines of a clearance request: {"lines":[{"id":..,"points":[[ew,ns,z?],..]}]}, a bare array of such lines,
    /// or one line object.  z is nav z (meters / 240) like nav path's; null or missing = on the lowest floor there.
    /// </summary>
    private static List<(string Id, List<WorldPoint> Points)> ClearanceLines(JsonNode input)
    {
        var raw = input switch
        {
            JsonObject o when o["lines"] is JsonArray a => a,
            JsonObject o when o["points"] is JsonArray => new JsonArray(o.DeepClone()),
            JsonArray a => a,
            _ => throw new RequestException("input has no 'lines'"),
        };
        var lines = new List<(string, List<WorldPoint>)>();
        var index = 0;
        foreach (var item in raw)
        {
            var o = item as JsonObject ?? throw new RequestException("each line must be an object with 'points'");
            var id = o["id"]?.ToString() ?? index.ToString(CultureInfo.InvariantCulture);
            var pts = new List<WorldPoint>();
            foreach (var p in o["points"] as JsonArray ?? throw new RequestException($"line {id} has no 'points'"))
            {
                var a = p as JsonArray ?? throw new RequestException($"line {id}: each point is [ew, ns, z?]");
                if (a.Count < 2)
                    throw new RequestException($"line {id}: each point is [ew, ns, z?]");
                var z = a.Count > 2 && a[2] is JsonValue zv ? (double)zv : double.NaN;
                pts.Add(WorldPoint.FromNav((double)a[0]!, (double)a[1]!, z));
            }

            if (pts.Count < 2)
                throw new RequestException($"line {id} needs at least 2 points");
            lines.Add((id, pts));
            index++;
        }

        return lines;
    }

    private static JsonObject WallJson(WorldPoint hit, double nx, double ny)
    {
        var o = NavPointJson(hit);
        o["nx"] = J(nx, 3);
        o["ny"] = J(ny, 3);
        return o;
    }

    /// <summary>On the mesh [ew, ns, z, wall distance]; off it [ew, ns, z, null, depth].</summary>
    private static JsonArray SampleJson(WorldPoint p, double? d, double depth = double.NaN)
    {
        var nav = p.ToNav();
        var a = new JsonArray(J(nav.Ew, 5), J(nav.Ns, 5), J(p.Z, 2), d is { } v ? J(v, 2) : null);
        if (d is null)
            a.Add(J(depth, 2));
        return a;
    }
}
