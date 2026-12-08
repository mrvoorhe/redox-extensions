using System.Globalization;
using RedoxExtensions.Nav;

namespace RedoxExtensions.Observer.Analysis;

/// <summary>The <c>analyse</c> and <c>explain</c> commands (Plan-WorldObserver.md §4.1).  Static methods that
/// <c>Program.cs</c> calls; the caller has already resolved <see cref="ObserverOptions"/> and holds the single-instance
/// mutex when the command writes.</summary>
public static class AnalysisCommands
{
    public const int Ok = 0;
    public const int Error = 1;

    /// <summary>One analysis pass.  A dry run opens the database read-only and prints what would be published (counts by
    /// code, then each item) without writing anything; otherwise it also replaces the <c>entity</c> and <c>verdict</c>
    /// tables.  Returns the exit code.</summary>
    public static int Analyse(ObserverOptions o, TextWriter output, bool dryRun) => Analyse(o, output, dryRun, null, null);

    internal static int Analyse(ObserverOptions o, TextWriter output, bool dryRun, NavAtlas? atlas, DateTime? nowUtc)
    {
        if (string.IsNullOrEmpty(o.DbPath) || !File.Exists(o.DbPath))
        {
            output.WriteLine($"no database at {o.DbPath}: run the Observer first");
            return Error;
        }

        using var db = dryRun ? ObserverDb.OpenRead(o.DbPath) : ObserverDb.OpenWrite(o.DbPath, out _);
        var result = Analyzer.Analyse(o, db, nowUtc ?? DateTime.UtcNow, atlas ?? Analyzer.LoadAtlas(o), persist: !dryRun);
        var plan = result.Plan;
        output.WriteLine(dryRun ? "analysis (dry run, nothing written)" : "analysis");
        output.WriteLine($"server {plan.Server}: {result.Entities.Count} entities, {plan.Items.Count} items, " +
                         $"{plan.Doors.Count} doors, {plan.Pending.Count} pending, {plan.Report.Count} report lines");
        output.WriteLine("counts by code:");
        foreach (var (code, n) in plan.Counts)
            output.WriteLine($"  {code,-16} {n}");
        output.WriteLine("items:");
        foreach (var item in plan.Items)
            output.WriteLine($"  {item.Id}  {item.Code}  {item.Name}");
        if (plan.Report.Count > 0)
        {
            output.WriteLine("report:");
            foreach (var r in plan.Report)
                output.WriteLine($"  {r.Code}  {r.Id}  {r.Text}");
        }

        return Ok;
    }

    /// <summary>The evidence behind one output id or entity name: sightings, days, visits and teleports.  Read-only.
    /// Returns 0 when something matched, 1 when nothing did.</summary>
    public static int Explain(ObserverOptions o, string idOrName, TextWriter output) => Explain(o, idOrName, output, null, null);

    internal static int Explain(ObserverOptions o, string idOrName, TextWriter output, NavAtlas? atlas, DateTime? nowUtc)
    {
        if (string.IsNullOrEmpty(o.DbPath) || !File.Exists(o.DbPath))
        {
            output.WriteLine($"no database at {o.DbPath}: run the Observer first");
            return Error;
        }

        using var db = ObserverDb.OpenRead(o.DbPath);
        var result = Analyzer.Analyse(o, db, nowUtc ?? DateTime.UtcNow, atlas ?? Analyzer.LoadAtlas(o), persist: false);
        var needle = idOrName.Trim();
        var items = result.Plan.Items.Where(i => string.Equals(i.Id, needle, StringComparison.OrdinalIgnoreCase)).ToList();
        var entities = result.Entities.Where(e => e.Kind != "door" && (
            string.Equals(e.StableId, needle, StringComparison.OrdinalIgnoreCase)
            || string.Equals(e.GroupId, needle, StringComparison.OrdinalIgnoreCase)
            || items.Any(i => i.EntityKey == e.StableId || i.EntityKey == e.GroupId)
            || (items.Count == 0 && e.Name.Contains(needle, StringComparison.OrdinalIgnoreCase)))).ToList();
        var absent = result.Absent.Where(a => string.Equals(a.Id, needle, StringComparison.OrdinalIgnoreCase)
                                               || (items.Count == 0 && entities.Count == 0 && a.Name.Contains(needle, StringComparison.OrdinalIgnoreCase))).ToList();
        var teleportItems = items.Where(i => i.Type is "teleport" or "recall").ToList();
        if (entities.Count == 0 && absent.Count == 0 && teleportItems.Count == 0)
        {
            output.WriteLine($"nothing matches '{idOrName}'");
            return Error;
        }

        foreach (var e in entities)
            ExplainEntity(result, e, output);
        foreach (var a in absent)
        {
            output.WriteLine($"{a.Id}  {(a.Met ? "absent" : "absent (below threshold)")}  {a.Type} \"{a.Name}\" ({a.Layer})");
            output.WriteLine($"  atlas spot {a.Pos.Format()}; never seen; {a.Visits.Count} covering visits on {a.Visits.Select(v => v.Date).Distinct().Count()} days");
            foreach (var v in a.Visits.Take(30))
                output.WriteLine($"    visit {v.Enter} {v.File} {v.Landblock:X4}{(v.Indoor ? " indoor" : " outdoor")}");
        }

        foreach (var t in teleportItems)
        {
            output.WriteLine($"{t.Id}  {t.Code}  {t.Type} \"{t.Name}\"");
            foreach (var row in result.Teleports.Where(r => string.Equals(r.ViaName, t.Name, StringComparison.OrdinalIgnoreCase)
                                                            || string.Equals(r.ViaSpellName, t.Name, StringComparison.OrdinalIgnoreCase)))
                output.WriteLine($"    {row.T} {row.File} {row.ViaKind} -> {row.To.Format()}{(row.Settled ? "" : " (not settled)")}");
        }

        return Ok;
    }

    private static void ExplainEntity(AnalysisResult result, EntityInfo e, TextWriter output)
    {
        var codes = e.Codes.Count == 0 ? "-" : string.Join(", ", e.Codes);
        output.WriteLine($"{(e.StableId.Length > 0 ? e.StableId : "(no id)")}  {codes}  {e.Kind} \"{e.Name}\"" + (e.Wcid != null ? $" wcid {e.Wcid}" : ""));
        output.WriteLine($"  position {e.Pos.Format()}; spread {e.Spread:0.00} m{(e.Roaming ? " (roaming, withdrawn)" : "")}{(e.Fixed ? "; fixed object id" : "")}");
        if (e.GroupId != null)
            output.WriteLine($"  spawn group {e.GroupId}: {string.Join(", ", result.Entities.Where(x => x.GroupId == e.GroupId).Select(x => x.Pos.Format()))}");
        output.WriteLine($"  {e.Sightings.Count} sightings on {e.Days} day(s), {e.FirstDate} to {e.LastDate}");
        foreach (var s in e.Sightings.Take(20))
            output.WriteLine($"    {s.T} {s.File} id {s.ObjId} {s.At.Format()}");
        if (e.Sightings.Count > 20)
            output.WriteLine($"    ... {e.Sightings.Count - 20} more");
        foreach (var l in e.Landings.OrderBy(l => l.Time))
            output.WriteLine($"  teleport {l.T} {l.File} -> {l.To.Format()}");
        foreach (var v in result.Verdicts.Where(v => v.Entity == e))
            output.WriteLine($"  verdict {v.Code}: {v.Evidence}");
        var lb = (ushort)(e.Pos.Landcell >> 16);
        var near = result.Visits.Where(v => v.Landblock == lb && v.Indoor == e.Pos.IsIndoor).ToList();
        output.WriteLine($"  {near.Count} visit(s) of landblock {lb:X4} on {near.Select(v => v.Date).Distinct().Count()} day(s)");
        foreach (var v in near.Take(10))
            output.WriteLine($"    visit {v.Enter} {v.File}");
    }
}
