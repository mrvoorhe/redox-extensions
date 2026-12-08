using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace RedoxExtensions.Observer.Publishing;

/// <summary>
/// <c>navdata/learned/&lt;server&gt;/coverage.json</c>: the outdoor 24 m squares some client stood in, with the last day
/// (UTC) one did.  <c>rectl nav scout</c> skips the parts of an area seen from them lately (Plan-WorldObserver §7.3).
/// One row per square, sorted, dates only, so it changes at most once a day per square.
/// </summary>
public static class CoverageWriter
{
    public const string FileName = "coverage.json";
    public const string Schema = "redox-observer/coverage/1";

    public static string Render(SqliteConnection db)
    {
        var last = new SortedDictionary<(string Lb, int I, int J), string>();
        using (var c = db.CreateCommand())
        {
            c.CommandText = "SELECT lb, grid, COALESCE(leave, t) FROM visit WHERE indoor=0 AND grid IS NOT NULL AND grid <> '[]'";
            using var r = c.ExecuteReader();
            while (r.Read())
            {
                var lb = r.GetString(0).ToUpperInvariant();
                var day = r.GetString(2).Length >= 10 ? r.GetString(2)[..10] : r.GetString(2);
                JsonNode? grid;
                try { grid = JsonNode.Parse(r.GetString(1)); }
                catch (JsonException) { continue; }
                if (grid is not JsonArray squares) continue;
                foreach (var s in squares)
                {
                    if (s is not JsonArray { Count: 2 } ij) continue;
                    var key = (lb, ij[0]!.GetValue<int>(), ij[1]!.GetValue<int>());
                    if (!last.TryGetValue(key, out var seen) || string.CompareOrdinal(day, seen) > 0)
                        last[key] = day;
                }
            }
        }

        // One row per line (an indented array puts every number on its own line: 5x the size, unreadable diffs).
        var sb = new System.Text.StringBuilder();
        sb.Append("{\n  \"schema\": \"").Append(Schema).Append("\",\n");
        sb.Append("  \"note\": \"outdoor 24 m squares a client stood in: [landblock, floor(x/24), floor(y/24), last UTC day]\",\n");
        sb.Append("  \"squares\": [");
        var first = true;
        foreach (var ((lb, i, j), day) in last)
        {
            sb.Append(first ? "\n    " : ",\n    ").Append(PublishJson.RenderLine(new JsonArray(lb, i, j, day)));
            first = false;
        }

        sb.Append(first ? "]\n}\n" : "\n  ]\n}\n");
        return sb.ToString();
    }

    public static void Write(OverlayLayout layout, SqliteConnection db) =>
        PublishJson.WriteIfChanged(Path.Combine(layout.LearnedDir, FileName), Render(db));
}
