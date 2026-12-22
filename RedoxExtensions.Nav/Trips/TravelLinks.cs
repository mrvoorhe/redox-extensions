using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using RynthCore.Plugin.RynthNav;
using RynthNav.Routing;

namespace RedoxExtensions.Nav.Trips;

/// <summary>
/// A position a trip can start at, walk to or land at: the cell, and the world point when it is known.  For a dungeon
/// cell the world point is the landblock's origin plus the cell-local x/y, so it means something only inside that
/// dungeon.  <see cref="At"/> null = only the cell is known (most dungeon records of the Atlas).
/// </summary>
public readonly record struct TripPos(uint Cell, WorldPoint? At)
{
    public static TripPos Of(CellPos c) => new(c.Landcell, c.ToWorld());

    public static TripPos Of(WorldPoint p) => new(p.ToOutdoorCell().Landcell, p);

    /// <summary>The cell position, when the point is known.  Z stays NaN when unknown (the mesh picks the floor).</summary>
    public CellPos? CellPos => At is not { } p ? null
        : Cells.IsIndoor(Cell)
            ? new CellPos(Cell, p.X - (Cell >> 24) * WorldPoint.LandblockMeters, p.Y - ((Cell >> 16) & 0xFF) * WorldPoint.LandblockMeters, p.Z)
            : p.ToOutdoorCell();
}

public enum LinkKind { Portal, Recall, Gem, Npc }

/// <summary>One teleport.  <see cref="From"/> null = usable from anywhere (recalls and gems).</summary>
public sealed record TravelLink(string Id, LinkKind Kind, string Name, TripPos? From, TripPos Land)
{
    public int MinLevel { get; init; }

    public int MaxLevel { get; init; }

    public bool Quest { get; init; }

    public bool Closed { get; init; }

    public bool NoOlthoi { get; init; }

    public string Layer { get; init; } = "base";

    public string? Confidence { get; init; }

    public long? Guid { get; init; }

    public string? Item { get; init; }

    public int? SpellId { get; init; }

    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();

    /// <summary>One of the Town Network's own portals (into it or out of it).</summary>
    public bool TownNet { get; init; }

    /// <summary>A gem the overlay says is used up (false) or not (true); null = not said.</summary>
    public bool? Reusable { get; init; }

    /// <summary>Retail data that may differ on the server.  The Town Network is used there every day, so it doesn't count.</summary>
    public bool Retail => !TownNet && Layer is ("base" or "common");
}

/// <summary>A walk whose length is already known (the Town Network file's), so it needs no planning.</summary>
public readonly record struct KnownWalk(TripPos From, TripPos To, double Meters);

/// <summary>A portal or teleport the Atlas has that makes no link, and why.</summary>
public sealed record LeftOut(string Name, LinkKind Kind, string Layer, string Reason, string? Cell = null, string? Hint = null);

public sealed class TravelLinkSet
{
    public required IReadOnlyList<TravelLink> Links { get; init; }

    public required IReadOnlyList<LeftOut> LeftOut { get; init; }

    public required IReadOnlyList<KnownWalk> KnownWalks { get; init; }

    /// <summary>The Town Network's landblocks (where its arrivals and exits are): what --no-townnet keeps out.</summary>
    public required IReadOnlySet<ushort> TownNetLandblocks { get; init; }

    /// <summary>Records that were the same portal as another one (Town Network and Atlas, spawn spots, sightings).</summary>
    public int Merged { get; init; }
}

/// <summary>Builds the trip planner's links from the merged Atlas (Plan-TripPlanner §3).</summary>
public static class TravelLinks
{
    /// <summary>Two sightings of a portal this close, with the same name and landing, are one portal (base positions
    /// are ns/ew to two decimals, which is 2.4 m).</summary>
    private const double SamePortalMeters = 10.0;

    /// <summary>A portal seen with no destination borrows one from a same-named portal within this (§3.1).</summary>
    private const double BorrowMeters = 50.0;

    private sealed class Draft
    {
        public required string Name;
        public required TripPos From;
        public required TripPos? Land;
        public required string Layer;
        public bool TownNet;
        public int Min, Max;
        public bool Quest, Closed, NoOlthoi, Exact, ExactLand;
        public long? Guid;
        public string? Confidence;
        public List<string> Notes = new();
    }

    private static int Trust(string layer) => layer switch { "base" => 0, "common" => 1, _ => 2 };

    public static TravelLinkSet Build(NavAtlas atlas)
    {
        var leftOut = new List<LeftOut>();
        var merged = 0;
        var portals = new List<Draft>();
        var byName = new Dictionary<string, List<Draft>>(StringComparer.Ordinal);
        var walks = new List<KnownWalk>();
        var townLandblocks = new HashSet<ushort>();

        List<Draft> Named(string name)
        {
            var key = PlaceSearch.Key(name);
            if (!byName.TryGetValue(key, out var list))
                byName[key] = list = new List<Draft>();
            return list;
        }

        void Add(Draft d)
        {
            var named = Named(d.Name);
            var same = named.FirstOrDefault(o => SameSpot(o.From, d.From, SamePortalMeters)
                                                 // A Town Network portal and the Atlas portal in its cell with its name are one.
                                                 && (o.TownNet && o.From.Cell == d.From.Cell || SameLanding(o.Land!.Value, d.Land!.Value)));
            if (same == null)
            {
                named.Add(d);
                portals.Add(d);
                return;
            }

            merged++;
            Merge(same, d);
        }

        // The Town Network first: it has exact positions, and Atlas records of the same portal merge into these.
        var town = atlas.TownNet;
        var arrivals = new Dictionary<string, TripPos>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in town.Arrivals)
        {
            if (a.Cell is not { } c)
                continue;
            arrivals[a.Key] = TripPos.Of(c);
            townLandblocks.Add(c.Landblock);
        }

        foreach (var e in town.Entries)
        {
            var arrival = NavOverlay.Str(e.Record["arrival"]) ?? "";
            if (e.Cell is not { } c || !arrivals.TryGetValue(arrival, out var land))
            {
                leftOut.Add(new LeftOut(e.Name, LinkKind.Portal, e.Layer, e.Cell == null
                    ? "Town Network entry with no position"
                    : $"Town Network entry lands at an arrival point '{arrival}' that isn't known", NavOverlay.Str(e.Record["cell"])));
                continue;
            }

            Add(TownDraft(e, c, land));
        }

        var exits = new Dictionary<string, TripPos>(StringComparer.OrdinalIgnoreCase);
        foreach (var x in town.Exits)
        {
            var dest = x.Record["dest"] as JsonObject;
            var land = dest == null ? null : LandingOf(AtlasMerge.CellOf(dest), NavOverlay.Str(dest["cell"]), AtlasMerge.WorldOf(dest));
            if (x.Cell is not { } c || land == null)
            {
                leftOut.Add(new LeftOut(x.Name, LinkKind.Portal, x.Layer,
                    x.Cell == null ? "Town Network exit with no position" : "Town Network exit with no destination", NavOverlay.Str(x.Record["cell"])));
                continue;
            }

            townLandblocks.Add(c.Landblock);
            exits[x.Key] = TripPos.Of(c);
            Add(TownDraft(x, c, land.Value));
        }

        foreach (var w in town.Walks)
        {
            if (arrivals.TryGetValue(NavOverlay.Str(w.Record["from"]) ?? "", out var from)
                && exits.TryGetValue(NavOverlay.Str(w.Record["to"]) ?? "", out var to)
                && NavOverlay.Num(w.Record["length"]) is { } length)
                walks.Add(new KnownWalk(from, to, length));
        }

        var noDestination = new List<PortalRecord>();
        foreach (var r in atlas.PortalRecords)
        {
            var from = LandingOf(r.Cell, r.CellId, r.At);
            var land = LandingOf(r.DestCell, r.DestCellId, r.To);
            if (from == null)
            {
                leftOut.Add(new LeftOut(r.Name, LinkKind.Portal, r.Layer, "no cell and no map position: it can't be walked to", r.CellId));
                continue;
            }

            if (land == null)
            {
                noDestination.Add(r);
                continue;
            }

            Add(RecordDraft(r, from.Value, land));
        }

        // Portals seen with no destination (§3.1): after all that have one, so the order of records doesn't matter.
        foreach (var r in noDestination)
        {
            var from = LandingOf(r.Cell, r.CellId, r.At)!.Value;
            var sameName = Named(r.Name);
            var near = sameName.Where(d => d.Land != null && SameSpot(d.From, from, BorrowMeters)).ToList();
            if (near.Count > 0 && near.All(d => SameLanding(d.Land!.Value, near[0].Land!.Value)))
            {
                merged++;
                Merge(near.OrderByDescending(d => d.From.Cell == from.Cell).First(), RecordDraft(r, from, null));
                continue;
            }

            var bases = sameName.Where(d => d.Land != null && d.Layer == "base").Select(d => d.Land!.Value.Cell >> 16).Distinct().ToList();
            leftOut.Add(new LeftOut(r.Name, LinkKind.Portal, r.Layer,
                near.Count > 0
                    ? "no destination, and the same-named portals near it lead to different places"
                    : $"no destination, and no portal of that name within {BorrowMeters:0} m (or in its cell) has one",
                r.CellId ?? r.Cell?.Landcell.ToString("X8"),
                bases.Count == 1 ? $"portals of that name lead to landblock {bases[0]:X4}" : null));
        }

        var links = new List<TravelLink>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        string Unique(string id)
        {
            var result = id;
            for (var n = 2; !ids.Add(result); n++)
                result = id + "~" + n.ToString(CultureInfo.InvariantCulture);
            return result;
        }

        foreach (var d in portals.OrderBy(d => d.From.Cell).ThenBy(d => PlaceSearch.Key(d.Name), StringComparer.Ordinal).ThenBy(d => d.Land!.Value.Cell))
        {
            links.Add(new TravelLink(Unique($"portal:{d.From.Cell:X8}:{PlaceSearch.Key(d.Name)}"), LinkKind.Portal, d.Name.Trim(), d.From, d.Land!.Value)
            {
                MinLevel = d.Min, MaxLevel = d.Max, Quest = d.Quest, Closed = d.Closed, NoOlthoi = d.NoOlthoi, Layer = d.Layer,
                Confidence = d.Confidence, Guid = d.Guid, Notes = d.Notes, TownNet = d.TownNet,
            });
        }

        foreach (var r in atlas.Recalls)
        {
            var land = LandingOf(r.Cell, NavOverlay.Str(r.Record["cell"]), r.At);
            if (land == null || r.Spell <= 0)
            {
                leftOut.Add(new LeftOut(r.Name, LinkKind.Recall, r.Layer, r.Spell <= 0 ? "recall with no spell id" : "recall with no landing"));
                continue;
            }

            links.Add(new TravelLink(Unique($"recall:{r.Spell}"), LinkKind.Recall, r.Name, null, land.Value) { SpellId = r.Spell, Layer = r.Layer });
        }

        foreach (var t in atlas.Teleports)
            AddTeleport(atlas, t, links, leftOut, Unique);

        return new TravelLinkSet
        {
            Links = links, LeftOut = leftOut, KnownWalks = walks, TownNetLandblocks = townLandblocks, Merged = merged,
        };
    }

    private static Draft TownDraft(TownNetItem item, CellPos cell, TripPos land)
    {
        var d = new Draft
        {
            Name = item.Name, From = TripPos.Of(cell), Land = land, Layer = item.Layer, TownNet = true, Exact = true, ExactLand = true,
            Min = (int)(NavOverlay.Num(item.Record["minLevel"]) ?? 0), Max = (int)(NavOverlay.Num(item.Record["maxLevel"]) ?? 0),
            Quest = item.Record["quest"]?.GetValueKind() == JsonValueKind.True,
            NoOlthoi = item.Record["noOlthoi"]?.GetValueKind() == JsonValueKind.True,
        };
        if (item.Record["accountRequirements"] != null)
            d.Notes.Add("the server has an account requirement on it");
        return d;
    }

    private static Draft RecordDraft(PortalRecord r, TripPos from, TripPos? land)
    {
        var d = new Draft
        {
            Name = r.Name, From = from, Land = land, Layer = r.Layer, Exact = r.Cell != null, ExactLand = r.DestCell != null,
            Min = r.MinLevel, Max = r.MaxLevel, Quest = r.Quest, Closed = r.Closed, Guid = r.Guid, Confidence = r.Confidence,
        };
        if (r.Tags?.Contains("spawn-spot") == true)
            d.Notes.Add("spawns at one of several spots: it may not be here");
        return d;
    }

    /// <summary>One portal seen through two records: the best position of each end, the most trusted layer, and every
    /// restriction either record states (a sighting's 0 means "not said").</summary>
    private static void Merge(Draft into, Draft other)
    {
        var better = Trust(other.Layer) > Trust(into.Layer);
        if (other.Exact && (!into.Exact || better && !into.TownNet) || into.From.At == null && other.From.At != null)
        {
            into.From = other.From;
            into.Exact = other.Exact;
        }

        if (other.Land != null && (other.ExactLand && !into.ExactLand || into.Land!.Value.At == null && other.Land.Value.At != null))
        {
            into.Land = other.Land;
            into.ExactLand = other.ExactLand;
        }

        if (better)
        {
            into.Layer = other.Layer;
            into.Confidence = other.Confidence;
        }

        into.Min = Math.Max(into.Min, other.Min);
        into.Max = into.Max == 0 ? other.Max : into.Max;
        into.Quest |= other.Quest;
        into.Closed |= other.Closed;
        into.NoOlthoi |= other.NoOlthoi;
        into.TownNet |= other.TownNet;
        into.Guid ??= other.Guid;
        foreach (var n in other.Notes)
            if (!into.Notes.Contains(n))
                into.Notes.Add(n);
    }

    /// <summary>Position from a record: its exact cell position, else its map point, else only the cell.  A dungeon
    /// cell's map point (if a record has one) is the entrance's, so the trip walker ignores it there.</summary>
    private static TripPos? LandingOf(CellPos? exact, string? cellId, WorldPoint? map)
    {
        if (exact is { } c)
            return TripPos.Of(c);
        var cell = NavAtlas.CellOfId(null, cellId);
        if (map is { } p)
            return new TripPos(cell ?? p.ToOutdoorCell().Landcell, p);
        return cell is { } only ? new TripPos(only, null) : null;
    }

    private static bool SameSpot(TripPos a, TripPos b, double meters)
    {
        if (a.Cell == b.Cell && (a.At == null || b.At == null))
            return true;
        if (a.At is not { } p || b.At is not { } q)
            return false;
        if ((Cells.IsIndoor(a.Cell) || Cells.IsIndoor(b.Cell)) && a.Cell >> 16 != b.Cell >> 16)
            return false;
        return p.FlatDistanceTo(q) <= meters && (!p.HasZ || !q.HasZ || Math.Abs(p.Z - q.Z) <= 3);
    }

    private static bool SameLanding(TripPos a, TripPos b) =>
        a.Cell == b.Cell || !Cells.IsIndoor(a.Cell) && !Cells.IsIndoor(b.Cell) && a.At is { } p && b.At is { } q
        && p.FlatDistanceTo(q) <= SamePortalMeters;

    private static void AddTeleport(NavAtlas atlas, MapTeleport t, List<TravelLink> links, List<LeftOut> leftOut, Func<string, string> unique)
    {
        var kind = t.Kind == "npc" ? LinkKind.Npc : LinkKind.Gem;
        void Out(string reason) => leftOut.Add(new LeftOut(t.Name, kind, t.Layer, reason));

        if (t.Kind is not ("gem" or "npc"))
        {
            Out($"teleport kind '{t.Kind}' isn't planned with");
            return;
        }

        if (t.PerCharacter)
        {
            Out("it lands somewhere different for each character");
            return;
        }

        var to = t.Record["to"] as JsonObject;
        var land = to == null ? null : LandingOf(t.ToCell, NavOverlay.Str(to["cell"]), t.To);
        if (land == null)
        {
            Out("no landing recorded");
            return;
        }

        var trigger = t.Record["trigger"] as JsonObject;
        if (kind == LinkKind.Gem)
        {
            var item = NavOverlay.Str(trigger?["item"]) ?? NavOverlay.Str((t.Record["requires"] as JsonObject)?["item"]) ?? t.Name;
            links.Add(new TravelLink(unique($"gem:{PlaceSearch.Key(item)}"), LinkKind.Gem, item, null, land.Value)
            {
                Item = item, Layer = t.Layer, Confidence = NavOverlay.Str(t.Record["_confidence"]),
                Reusable = t.Record["reusable"]?.GetValueKind() switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null },
            });
            return;
        }

        var npc = NavOverlay.Str(trigger?["npc"]) ?? t.Name;
        var key = PlaceSearch.Key(npc);
        var spots = new List<TripPos>();
        long? guid = null;
        foreach (var l in atlas.Locations)
        {
            if (l.Type is not ("NPC" or "Portal" or "Vendor") || PlaceSearch.Key(l.Name) != key)
                continue;
            if (LandingOf(l.Cell, l.CellId, l.CellOnly ? null : l.At) is not { } at || spots.Any(s => SameSpot(s, at, SamePortalMeters)))
                continue;
            spots.Add(at);
            guid = l.Guid;
        }

        if (spots.Count != 1)
        {
            Out(spots.Count == 0
                ? $"the Atlas has no NPC, portal or vendor named '{npc}', so where it is isn't known"
                : $"the Atlas has {spots.Count} places named '{npc}', so which one it is isn't known");
            return;
        }

        links.Add(new TravelLink(unique($"npc:{key}"), LinkKind.Npc, npc, spots[0], land.Value)
        {
            Layer = t.Layer, Confidence = NavOverlay.Str(t.Record["_confidence"]), Guid = guid,
            Notes = new[] { "talk to the NPC: what it asks for first isn't recorded" },
        });
    }
}
