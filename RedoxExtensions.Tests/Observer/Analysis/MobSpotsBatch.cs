#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using RedoxExtensions.Nav;
using RedoxExtensions.Observer.Analysis;

namespace RedoxExtensions.Tests.Observer.Analysis;

/// <summary>A spawn spot: sightings of any names grouped within a few metres (MonsterRecorder.md §4.2).</summary>
internal sealed class BatchSpot
{
    public string Id { get; set; } = "";
    public int N { get; set; }
    public ushort Landblock { get; init; }
    public bool Indoor { get; init; }
    public List<MobSighting> Sightings { get; } = new();
    public double X { get; set; }
    public double Y { get; set; }
    public double Z { get; set; }
    public uint Cell { get; set; }
    public double Spread { get; set; }
    public string Kind { get; set; } = "unknown";
    public string Quality { get; set; } = "ok";
    public int Visits { get; set; }
    public DateTime First => Sightings.Min(s => s.Time);

    public CellPos Pos => new(Cell, X, Y, Z);
}

internal sealed class BatchResult
{
    public List<BatchSpot> Spots { get; } = new();
}

/// <summary>The grouping the Observer used before it became incremental (2026-12-16 to 12-23), kept as the reference the
/// incremental store is compared with: it regroups every sighting at once.</summary>
internal static class MobSpotsBatch
{
    public static BatchResult Analyse(IReadOnlyList<MobSighting> sightings, IReadOnlyList<VisitInfo> visits, ISet<string> mobFiles)
    {
        var result = new BatchResult();
        var kept = sightings;
        var ordered = kept.OrderBy(s => s.Time).ThenBy(s => s.File, StringComparer.Ordinal).ThenBy(s => s.ObjId).ToList();
        var groups = new Dictionary<(ushort, bool), List<BatchSpot>>();
        foreach (var s in ordered)
        {
            var key = (s.At.Landblock, s.At.IsIndoor);
            if (!groups.TryGetValue(key, out var list)) groups[key] = list = new List<BatchSpot>();
            BatchSpot? best = null;
            var bestD = double.MaxValue;
            foreach (var sp in list)
            {
                if (!ZClose(sp.Indoor, sp.Z, s.At.Z)) continue;
                var d = Dist(sp.X, sp.Y, s.At.X, s.At.Y);
                if (d <= ObserverRules.SpotRadius && d < bestD)
                {
                    best = sp;
                    bestD = d;
                }
            }

            if (best == null)
            {
                best = new BatchSpot { Landblock = key.Item1, Indoor = key.Item2, X = s.At.X, Y = s.At.Y, Z = s.At.Z };
                list.Add(best);
            }

            best.Sightings.Add(s);
            var n = best.Sightings.Count;
            if (n <= 32 || (n & (n - 1)) == 0) Recompute(best);
        }

        foreach (var list in groups.Values)
        {
            foreach (var sp in list) Recompute(sp);
            Merge(list);
            Split(list);
        }

        var spots = groups.OrderBy(g => g.Key.Item1).ThenBy(g => g.Key.Item2).SelectMany(g => g.Value).ToList();
        var coverage = new Coverage(visits, mobFiles);
        foreach (var sp in spots)
            Describe(sp, coverage);

        result.Spots.AddRange(spots);
        return result;
    }

    private static bool ZClose(bool indoor, double a, double b) =>
        Math.Abs(a - b) <= (indoor ? ObserverRules.SpotIndoorZ : ObserverRules.SpotOutdoorZ);

    private static double Dist(double x1, double y1, double x2, double y2) => Math.Sqrt((x1 - x2) * (x1 - x2) + (y1 - y2) * (y1 - y2));

    /// <summary>The weighted median of x, y and z and the spread (weighted 80th percentile of the x/y distance).</summary>
    private static void Recompute(BatchSpot sp)
    {
        sp.X = MobSpots.WeightedQuantile(sp.Sightings.Select(s => (s.At.X, s.Weight)), 0.5);
        sp.Y = MobSpots.WeightedQuantile(sp.Sightings.Select(s => (s.At.Y, s.Weight)), 0.5);
        sp.Z = MobSpots.WeightedQuantile(sp.Sightings.Select(s => (s.At.Z, s.Weight)), 0.5);
        sp.Spread = MobSpots.WeightedQuantile(sp.Sightings.Select(s => (Dist(s.At.X, s.At.Y, sp.X, sp.Y), s.Weight)), 0.8);
    }

    /// <summary>Spots closer than <see cref="ObserverRules.SpotMerge"/> become one; the one seen first keeps its place.</summary>
    private static void Merge(List<BatchSpot> list)
    {
        while (true)
        {
            BatchSpot? a = null, b = null;
            var bestD = double.MaxValue;
            for (var i = 0; i < list.Count; i++)
            for (var j = i + 1; j < list.Count; j++)
            {
                if (!ZClose(list[i].Indoor, list[i].Z, list[j].Z)) continue;
                var d = Dist(list[i].X, list[i].Y, list[j].X, list[j].Y);
                if (d < ObserverRules.SpotMerge && d < bestD)
                {
                    bestD = d;
                    a = list[i];
                    b = list[j];
                }
            }

            if (a == null || b == null) return;
            var (keep, gone) = a.First <= b.First ? (a, b) : (b, a);
            keep.Sightings.AddRange(gone.Sightings);
            keep.Sightings.Sort((x, y) => x.Time.CompareTo(y.Time));
            list.Remove(gone);
            Recompute(keep);
        }
    }

    /// <summary>A spot whose sightings form two groups of 2+ farther apart than <see cref="ObserverRules.SpotSplit"/>
    /// splits once; the larger group keeps the spot.</summary>
    private static void Split(List<BatchSpot> list)
    {
        foreach (var sp in list.ToList())
        {
            if (sp.Sightings.Count < 4) continue;
            var far = sp.Sightings.OrderByDescending(s => Dist(s.At.X, s.At.Y, sp.X, sp.Y)).ThenBy(s => s.Time).First();
            var other = sp.Sightings.OrderByDescending(s => Dist(s.At.X, s.At.Y, far.At.X, far.At.Y)).ThenBy(s => s.Time).First();
            double ax = far.At.X, ay = far.At.Y, bx = other.At.X, by = other.At.Y;
            List<MobSighting> ga = new(), gb = new();
            for (var round = 0; round < 3; round++)
            {
                ga = sp.Sightings.Where(s => Dist(s.At.X, s.At.Y, ax, ay) <= Dist(s.At.X, s.At.Y, bx, by)).ToList();
                gb = sp.Sightings.Where(s => Dist(s.At.X, s.At.Y, ax, ay) > Dist(s.At.X, s.At.Y, bx, by)).ToList();
                if (ga.Count == 0 || gb.Count == 0) break;
                ax = MobSpots.WeightedQuantile(ga.Select(s => (s.At.X, s.Weight)), 0.5);
                ay = MobSpots.WeightedQuantile(ga.Select(s => (s.At.Y, s.Weight)), 0.5);
                bx = MobSpots.WeightedQuantile(gb.Select(s => (s.At.X, s.Weight)), 0.5);
                by = MobSpots.WeightedQuantile(gb.Select(s => (s.At.Y, s.Weight)), 0.5);
            }

            if (ga.Count < 2 || gb.Count < 2 || Dist(ax, ay, bx, by) <= ObserverRules.SpotSplit) continue;
            var firstInA = ga.Min(s => s.Time) <= gb.Min(s => s.Time);
            var (stay, leave) = ga.Count > gb.Count || (ga.Count == gb.Count && firstInA) ? (ga, gb) : (gb, ga);
            sp.Sightings.Clear();
            sp.Sightings.AddRange(stay);
            Recompute(sp);
            var split = new BatchSpot { Landblock = sp.Landblock, Indoor = sp.Indoor };
            split.Sightings.AddRange(leave);
            Recompute(split);
            list.Add(split);
        }
    }

    /// <summary>Cell, quality, kind and visits.</summary>
    private static void Describe(BatchSpot sp, Coverage coverage)
    {
        if (sp.Indoor)
        {
            var known = sp.Sightings.Where(s => !s.CellGuess).ToList();
            var from = known.Count > 0 ? known : sp.Sightings;
            sp.Cell = from.GroupBy(s => s.At.Landcell).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).First().Key;
        }
        else
        {
            sp.Cell = MobSpots.OutdoorCell(sp.Landblock, sp.X, sp.Y);
        }

        var real = sp.Sightings.Where(s => !s.Seed).ToList();
        var repeated = real.Count(s => Dist(s.At.X, s.At.Y, sp.X, sp.Y) <= ObserverRules.RepeatMeters) >= ObserverRules.FixedMinSightings;
        sp.Quality = real.Count == 0 ? "seed" : real.All(s => s.Still == false) && !repeated ? "moving" : "ok";

        var names = NameCounts(sp);
        var total = sp.Sightings.Count;
        if (total >= ObserverRules.FixedMinSightings && names[0].Count >= ObserverRules.FixedShare * total)
            sp.Kind = "fixed";
        else if (names.Count(n => n.Count >= ObserverRules.MixedShare * total) >= 2)
            sp.Kind = "mixed";
        else
            sp.Kind = "unknown";

        sp.Visits = coverage.Visits(sp);
    }

    private static List<(string Name, int Count)> NameCounts(BatchSpot sp) =>
        sp.Sightings.GroupBy(s => s.Name, StringComparer.Ordinal).Select(g => (g.Key, g.Count()))
            .OrderByDescending(n => n.Item2).ThenBy(n => n.Key, StringComparer.Ordinal).ToList();

    /// <summary>Distinct spool files (sessions) whose player came near a spot (§4.5).</summary>
    private sealed class Coverage
    {
        private readonly Dictionary<(int, int), HashSet<string>> _squares = new();
        private readonly Dictionary<ushort, List<(string File, IReadOnlyList<uint> Cells)>> _indoor = new();

        public Coverage(IReadOnlyList<VisitInfo> visits, ISet<string> mobFiles)
        {
            foreach (var v in visits)
            {
                if (!mobFiles.Contains(v.File)) continue;
                if (v.Indoor)
                {
                    if (!_indoor.TryGetValue(v.Landblock, out var list)) _indoor[v.Landblock] = list = new();
                    list.Add((v.File, v.Cells));
                    continue;
                }

                foreach (var (gx, gy) in v.Grid)
                {
                    var key = (((v.Landblock >> 8) & 0xFF) * 8 + gx, (v.Landblock & 0xFF) * 8 + gy);
                    if (!_squares.TryGetValue(key, out var files)) _squares[key] = files = new(StringComparer.Ordinal);
                    files.Add(v.File);
                }
            }
        }

        public int Visits(BatchSpot sp)
        {
            var files = new HashSet<string>(StringComparer.Ordinal);
            if (sp.Indoor)
            {
                if (!_indoor.TryGetValue(sp.Landblock, out var list)) return 0;
                var cells = sp.Sightings.Where(s => !s.CellGuess).Select(s => s.At.Landcell & 0xFFFF).Append(sp.Cell & 0xFFFF).Distinct().ToList();
                foreach (var (file, visited) in list)
                    if (visited.Any(c => cells.Any(sc => Math.Abs((int)(c & 0xFFFF) - (int)sc) <= ObserverRules.AbsentIndoorCellDistance)))
                        files.Add(file);
                return files.Count;
            }

            var gx = ((sp.Landblock >> 8) & 0xFF) * 192.0 + sp.X;
            var gy = (sp.Landblock & 0xFF) * 192.0 + sp.Y;
            var r = ObserverRules.SpotVisitMeters;
            for (var sx = (int)Math.Floor((gx - r) / 24); sx <= (int)Math.Floor((gx + r) / 24); sx++)
            for (var sy = (int)Math.Floor((gy - r) / 24); sy <= (int)Math.Floor((gy + r) / 24); sy++)
            {
                if (!_squares.TryGetValue((sx, sy), out var f)) continue;
                if (Dist((sx + 0.5) * 24, (sy + 0.5) * 24, gx, gy) <= r) files.UnionWith(f);
            }

            return files.Count;
        }
    }
}
