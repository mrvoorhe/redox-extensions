using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RedoxExtensions.Observer.Publishing;

/// <summary>The hand-edited <c>observed.ignore.json</c> (Plan-WorldObserver.md §6.3): an ignored id, or an entry that
/// matches, is never published, and neither is anything else from the same entity.</summary>
public sealed class IgnoreList
{
    public const string Schema = "redox-navoverlay/observed-ignore/1";

    public sealed class Rule
    {
        public string? Id { get; init; }
        public string? Type { get; init; }
        public string? Name { get; init; }
        public Regex? NameRx { get; init; }
        public string? NameRxText { get; init; }
        public string Reason { get; init; } = "";

        public string Describe() => Id != null
            ? $"id {Id}"
            : "match " + string.Join(", ", new[]
            {
                Type != null ? $"type={Type}" : null, Name != null ? $"name={Name}" : null,
                NameRxText != null ? $"name~{NameRxText}" : null,
            }.Where(s => s != null));

        public bool Matches(PlannedItem item)
        {
            if (Id != null) return string.Equals(Id, item.Id, StringComparison.OrdinalIgnoreCase);
            if (Type != null && !string.Equals(Type, item.Type, StringComparison.OrdinalIgnoreCase)) return false;
            if (Name != null && !string.Equals(Name, item.Name, StringComparison.OrdinalIgnoreCase)) return false;
            if (NameRx != null)
            {
                try { if (!NameRx.IsMatch(item.Name ?? "")) return false; }
                catch (RegexMatchTimeoutException) { return false; }
            }

            return true;
        }
    }

    public List<Rule> Rules { get; } = new();

    /// <summary>Why the file is unusable.  Non-empty means the publisher writes nothing new.</summary>
    public List<string> Errors { get; } = new();

    public sealed record Hit(Rule Rule, string ItemId);

    /// <summary>Items that were dropped, with the rule that caught them (every item of an ignored entity is
    /// listed; the rule is the one that matched the entity).</summary>
    public sealed record Applied(List<PlannedItem> Kept, List<Hit> Dropped);

    public static IgnoreList Load(string path)
    {
        var list = new IgnoreList();
        if (!File.Exists(path)) return list;
        var rel = "observed.ignore.json";
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8),
                documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        }
        catch (JsonException e)
        {
            list.Errors.Add($"{rel}: not valid JSON ({e.Message})");
            return list;
        }

        if (root is not JsonObject obj)
        {
            list.Errors.Add($"{rel}: top level must be an object");
            return list;
        }

        if (obj["schema"]?.ToString() != Schema)
            list.Errors.Add($"{rel}: schema must be {Schema}");
        if (obj["ignore"] is not JsonArray items)
        {
            list.Errors.Add($"{rel}: needs an ignore list");
            return list;
        }

        for (var i = 0; i < items.Count; i++)
        {
            var where = $"{rel}[{i}]";
            if (items[i] is not JsonObject it)
            {
                list.Errors.Add($"{where}: must be an object");
                continue;
            }

            var reason = StringOf(it["reason"]);
            if (string.IsNullOrWhiteSpace(reason))
                list.Errors.Add($"{where}: needs a reason");
            var hasId = it.ContainsKey("id");
            var hasMatch = it.ContainsKey("match");
            if (hasId == hasMatch)
            {
                list.Errors.Add($"{where}: needs exactly one of id or match");
                continue;
            }

            if (hasId)
            {
                var id = StringOf(it["id"]);
                if (string.IsNullOrWhiteSpace(id)) list.Errors.Add($"{where}: id must be a non-empty string");
                else list.Rules.Add(new Rule { Id = id.Trim(), Reason = reason ?? "" });
                continue;
            }

            if (it["match"] is not JsonObject m || m.Count == 0)
            {
                list.Errors.Add($"{where}.match: match must be a non-empty object");
                continue;
            }

            string? type = null, name = null, rxText = null;
            Regex? rx = null;
            var ok = true;
            foreach (var (k, v) in m)
            {
                var s = StringOf(v);
                switch (k)
                {
                    case "type" when s != null: type = s; break;
                    case "name" when s != null: name = s; break;
                    case "name~" when s != null:
                        rxText = s;
                        try { rx = new Regex(s, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)); }
                        catch (ArgumentException)
                        {
                            list.Errors.Add($"{where}.match: bad regex in name~");
                            ok = false;
                        }

                        break;
                    case "type" or "name" or "name~":
                        list.Errors.Add($"{where}.match: {k} must be a string");
                        ok = false;
                        break;
                    default:
                        list.Errors.Add($"{where}.match: {k} is not supported by the Observer (type, name, name~)");
                        ok = false;
                        break;
                }
            }

            if (ok) list.Rules.Add(new Rule { Type = type, Name = name, NameRx = rx, NameRxText = rxText, Reason = reason ?? "" });
        }

        return list;
    }

    private static string? StringOf(JsonNode? n) =>
        n is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    /// <summary>The first <c>match</c> rule of <c>"type": "Monster"</c> that drops a monster name (MonsterRecorder.md §4.4):
    /// its sightings are left out everywhere.</summary>
    public Rule? MonsterRule(string name) => Rules.FirstOrDefault(r => r.Id == null
        && string.Equals(r.Type, "Monster", StringComparison.OrdinalIgnoreCase)
        && (r.Name != null || r.NameRx != null)
        && (r.Name == null || string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase))
        && (r.NameRx == null || SafeMatch(r.NameRx, name)));

    public bool DropsMonster(string name) => MonsterRule(name) != null;

    /// <summary>The <c>id</c> rule that drops one spawn spot, if any.</summary>
    public Rule? SpotRule(string spotId) =>
        Rules.FirstOrDefault(r => r.Id != null && string.Equals(r.Id, spotId, StringComparison.OrdinalIgnoreCase));

    private static bool SafeMatch(Regex rx, string text)
    {
        try { return rx.IsMatch(text); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    public Applied Apply(IEnumerable<PlannedItem> items)
    {
        var all = items.ToList();
        var byKey = new Dictionary<string, Rule>(StringComparer.Ordinal);
        foreach (var item in all)
        {
            if (byKey.ContainsKey(item.EntityKey)) continue;
            var rule = Rules.FirstOrDefault(r => r.Matches(item));
            if (rule != null) byKey[item.EntityKey] = rule;
        }

        var kept = new List<PlannedItem>();
        var dropped = new List<Hit>();
        foreach (var item in all)
        {
            if (byKey.TryGetValue(item.EntityKey, out var rule)) dropped.Add(new Hit(rule, item.Id));
            else kept.Add(item);
        }

        return new Applied(kept, dropped);
    }
}
