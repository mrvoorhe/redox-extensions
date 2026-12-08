using System.Text.Json;
using System.Text.Json.Nodes;

namespace RedoxExtensions.Observer.Publishing;

/// <summary>Observed items that collide with a hand-written op or entry of the same layer: the same id, or the same
/// name within 3 m.  The observed op still goes out (it has priority); the report lists these.</summary>
public static class Conflicts
{
    public const double Meters = 3.0;

    private sealed record Spot(uint Cell, double X, double Y);

    private sealed record Hand(string Id, string File, List<string> Names, Spot? At);

    public static List<ReportItem> Find(IEnumerable<PlannedItem> items, OverlayLayout layout, IReadOnlyDictionary<string, string> handIds)
    {
        var hand = new List<Hand>();
        foreach (var (rel, root) in ObservedLint.HandWrittenFiles(layout))
        {
            if (!rel.StartsWith(layout.Server + "/", StringComparison.Ordinal)) continue;
            foreach (var e in ObservedLint.Entries(root))
            {
                var id = e["id"]?.ToString() ?? "";
                var names = new List<string>();
                foreach (var holder in new[] { e, e["entry"], e["match"], e["set"] })
                {
                    if (holder is not JsonObject h) continue;
                    if (h["name"] is JsonValue v && v.GetValueKind() == JsonValueKind.String) names.Add(v.GetValue<string>());
                    if (h["names"] is JsonArray a)
                        names.AddRange(a.Select(n => n?.ToString() ?? "").Where(s => s.Length > 0));
                }

                hand.Add(new Hand(id, rel, names, FindSpot(e)));
            }
        }

        var found = new List<ReportItem>();
        foreach (var item in items.OrderBy(i => i.Id, StringComparer.Ordinal))
        {
            if (handIds.TryGetValue(item.Id, out var file))
                found.Add(new ReportItem("conflict", item.Id, $"same id as a hand-written entry in {file}"));
            var spot = FindSpot(item.Json);
            if (spot == null || string.IsNullOrEmpty(item.Name)) continue;
            foreach (var h in hand)
            {
                if (h.At == null || !h.Names.Any(n => string.Equals(n, item.Name, StringComparison.OrdinalIgnoreCase))) continue;
                var d = Distance(spot, h.At);
                if (d <= Meters)
                    found.Add(new ReportItem("conflict", item.Id,
                        $"'{item.Name}' is {d:0.0} m from hand-written {(h.Id.Length > 0 ? h.Id : "entry")} in {h.File}"));
            }
        }

        return found;
    }

    private static Spot? FindSpot(JsonObject o)
    {
        foreach (var holder in new JsonNode?[] { o, o["entry"], o["set"], o["at"], o["entry"]?["at"], o["set"]?["at"], o["match"]?["near"] })
        {
            if (holder is not JsonObject h) continue;
            if (h["cell"] is JsonValue c && c.GetValueKind() == JsonValueKind.String &&
                h["x"] is JsonValue x && x.GetValueKind() == JsonValueKind.Number &&
                h["y"] is JsonValue y && y.GetValueKind() == JsonValueKind.Number)
            {
                try { return new Spot(Convert.ToUInt32(c.GetValue<string>(), 16), x.GetValue<double>(), y.GetValue<double>()); }
                catch (FormatException) { }
            }
        }

        return null;
    }

    private static double Distance(Spot a, Spot b)
    {
        var aOut = (a.Cell & 0xFFFF) < 0x100;
        var bOut = (b.Cell & 0xFFFF) < 0x100;
        if (aOut && bOut)
        {
            var ax = (a.Cell >> 24) * 192.0 + a.X;
            var ay = ((a.Cell >> 16) & 0xFF) * 192.0 + a.Y;
            var bx = (b.Cell >> 24) * 192.0 + b.X;
            var by = ((b.Cell >> 16) & 0xFF) * 192.0 + b.Y;
            return Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by));
        }

        if (a.Cell != b.Cell) return double.PositiveInfinity;
        return Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
    }
}
