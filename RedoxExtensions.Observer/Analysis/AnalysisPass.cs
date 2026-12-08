using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using RedoxExtensions.Nav;
using R = RedoxExtensions.Observer.Analysis.ObserverRules;

namespace RedoxExtensions.Observer.Analysis;

/// <summary>One run of the analysis (see <see cref="Analyzer"/>).</summary>
internal sealed class AnalysisPass
{
    private const string LocationsFile = "atlas/locations.observed.json";
    private const string PortalsFile = "atlas/portals.observed.json";
    private const string RecallsFile = "atlas/recalls.observed.json";
    private const string TeleportsFile = "atlas/teleports.observed.json";
    private const string AvoidFile = "geometry/avoid.observed.json";

    private readonly NavAtlas _atlas;
    private readonly DateTime _now;
    private readonly List<Obs> _obs = new();
    private readonly List<VisitInfo> _visits = new();
    private readonly Dictionary<(ushort Lb, bool Indoor), List<VisitInfo>> _visitIndex = new();
    private readonly HashSet<string> _usedIds = new(StringComparer.Ordinal);
    private readonly HashSet<MapLocation> _seenLocations = new();
    private readonly HashSet<MapPortal> _seenPortals = new();
    private readonly List<(string Id, string Name, string First, string Reason, int Have, int Need)> _stuck = new();

    public AnalysisPass(string server, NavAtlas atlas, DateTime nowUtc)
    {
        _atlas = atlas;
        _now = nowUtc;
        Result = new AnalysisResult { Plan = new PublishPlan { Server = server } };
    }

    public AnalysisResult Result { get; }

    private PublishPlan Plan => Result.Plan;

    // ---------------------------------------------------------------------------------------------------------
    // Loading

    public void Load(SqliteConnection db)
    {
        using (var c = db.CreateCommand())
        {
            c.CommandText = "SELECT p.name, s.t, s.obj_id, s.wcid, s.name, s.class, s.cell, s.x, s.y, s.z FROM sighting s " +
                            "JOIN spool_progress p ON p.id = s.file_id ORDER BY s.t, s.obj_id, s.cell, s.x, s.y, p.name";
            using var r = c.ExecuteReader();
            while (r.Read())
            {
                if (r.IsDBNull(4) || r.IsDBNull(5) || !TryCell(r.GetString(6), out var cell))
                    continue;
                var t = r.GetString(1);
                if (!TryTime(t, out var time))
                    continue;
                _obs.Add(new Obs(r.GetString(0), t, time, r.GetInt64(2), r.IsDBNull(3) ? null : r.GetInt64(3), r.GetString(4),
                    r.GetString(5), new CellPos(cell, r.GetDouble(7), r.GetDouble(8), r.GetDouble(9))));
            }
        }

        using (var c = db.CreateCommand())
        {
            c.CommandText = "SELECT p.name, t.t, t.settled, t.from_cell, t.from_x, t.from_y, t.from_z, t.to_cell, t.to_x, t.to_y, t.to_z, " +
                            "t.via_kind, t.via_id, t.via_wcid, t.via_name, t.via_class, t.via_cell, t.via_x, t.via_y, t.via_z, " +
                            "t.via_spell, t.via_spell_name FROM teleport t JOIN spool_progress p ON p.id = t.file_id " +
                            "ORDER BY t.t, t.to_cell, t.to_x, t.to_y, p.name";
            using var r = c.ExecuteReader();
            while (r.Read())
            {
                if (!TryCell(r.GetString(3), out var fc) || !TryCell(r.GetString(7), out var tc) || !TryTime(r.GetString(1), out var time))
                    continue;
                CellPos? via = !r.IsDBNull(16) && TryCell(r.GetString(16), out var vc)
                    ? new CellPos(vc, r.GetDouble(17), r.GetDouble(18), r.GetDouble(19))
                    : null;
                Result.Teleports.Add(new TeleportRow(r.GetString(0), r.GetString(1), time, r.GetInt64(2) != 0,
                    new CellPos(fc, r.GetDouble(4), r.GetDouble(5), r.GetDouble(6)),
                    new CellPos(tc, r.GetDouble(8), r.GetDouble(9), r.GetDouble(10)),
                    Str(r, 11), Lng(r, 12), Lng(r, 13), Str(r, 14), Str(r, 15), via, Lng(r, 20), Str(r, 21)));
            }
        }

        using (var c = db.CreateCommand())
        {
            c.CommandText = "SELECT p.name, v.lb, v.indoor, v.enter, v.cells, v.grid FROM visit v JOIN spool_progress p ON p.id = v.file_id " +
                            "ORDER BY v.enter, v.lb, p.name";
            using var r = c.ExecuteReader();
            while (r.Read())
            {
                if (!ushort.TryParse(r.GetString(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var lb)
                    || !TryTime(r.GetString(3), out var enter))
                    continue;
                var cells = new List<uint>();
                var grid = new List<(int, int)>();
                try
                {
                    if (!r.IsDBNull(4))
                        foreach (var e in JsonDocument.Parse(r.GetString(4)).RootElement.EnumerateArray())
                            if (TryCell(e.GetString() ?? "", out var cell))
                                cells.Add(cell);
                    if (!r.IsDBNull(5))
                        foreach (var e in JsonDocument.Parse(r.GetString(5)).RootElement.EnumerateArray())
                            grid.Add((e[0].GetInt32(), e[1].GetInt32()));
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
                {
                    continue;
                }

                var v = new VisitInfo(r.GetString(0), lb, r.GetInt64(2) != 0, r.GetString(3), enter, cells, grid);
                _visits.Add(v);
                Result.Visits.Add(v);
                if (!_visitIndex.TryGetValue((lb, v.Indoor), out var list))
                    _visitIndex[(lb, v.Indoor)] = list = new List<VisitInfo>();
                list.Add(v);
            }
        }
    }

    private static string? Str(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    private static long? Lng(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt64(i);

    private static bool TryCell(string s, out uint cell) =>
        uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out cell);

    private static bool TryTime(string s, out DateTime t) =>
        DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out t);

    // ---------------------------------------------------------------------------------------------------------
    // Geometry helpers

    private static double Round2(double v)
    {
        var r = Math.Round(v, 2, MidpointRounding.AwayFromZero);
        return r == 0 ? 0 : r;
    }

    private static JsonObject PosJson(CellPos p) => new()
    {
        ["cell"] = p.Landcell.ToString("X8"), ["x"] = Round2(p.X), ["y"] = Round2(p.Y), ["z"] = Round2(double.IsNaN(p.Z) ? 0 : p.Z),
    };

    private static double Median(List<double> v)
    {
        v.Sort();
        return v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2.0;
    }

    private static uint OutdoorCell(ushort lb, double x, double y)
    {
        var cx = Math.Clamp((int)(x / R.GridSquareMeters), 0, 7);
        var cy = Math.Clamp((int)(y / R.GridSquareMeters), 0, 7);
        return ((uint)lb << 16) | (uint)(cx * 8 + cy + 1);
    }

    internal static CellPos MedianPos(IReadOnlyList<CellPos> pts)
    {
        var lb = pts.GroupBy(p => p.Landblock).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).First().Key;
        var set = pts.Where(p => p.Landblock == lb).ToList();
        var outs = set.Where(p => !p.IsIndoor).ToList();
        var ins = set.Where(p => p.IsIndoor).ToList();
        if (outs.Count >= ins.Count)
        {
            var x = Median(outs.Select(p => p.X).ToList());
            var y = Median(outs.Select(p => p.Y).ToList());
            return new CellPos(OutdoorCell(lb, x, y), x, y, Median(outs.Select(p => p.Z).ToList()));
        }

        var cell = ins.GroupBy(p => p.Landcell).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).First().Key;
        var same = ins.Where(p => p.Landcell == cell).ToList();
        return new CellPos(cell, Median(same.Select(p => p.X).ToList()), Median(same.Select(p => p.Y).ToList()),
            Median(same.Select(p => p.Z).ToList()));
    }

    /// <summary>The position of an atlas record as a <see cref="CellPos"/> (the record's own cell when it has x/y).</summary>
    private static CellPos? RecPos(WorldPoint? at, CellPos? cell)
    {
        if (cell != null)
            return cell;
        if (at == null || at.Value.Landblock == 0xFFFF)
            return null;
        var c = at.Value.ToOutdoorCell();
        return c with { Z = double.IsNaN(c.Z) ? 0 : c.Z };
    }

    private static List<T> BestCluster<T>(IReadOnlyList<T> items, Func<T, WorldPoint> pos, double meters)
    {
        var best = new List<T>();
        foreach (var seed in items)
        {
            var sp = pos(seed);
            var members = items.Where(i => pos(i).FlatDistanceTo(sp) <= meters).ToList();
            if (members.Count > best.Count)
                best = members;
        }

        return best;
    }

    // Game names can end in a space ("Oi-Tong Ye " in game, "Oi-Tong Ye" in the base Atlas): compare them trimmed.
    private static bool NameEq(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    // ---------------------------------------------------------------------------------------------------------
    // Run

    public void Run()
    {
        BuildEntities();
        AssignIds();
        var items = new List<PlannedItem>();
        NpcLikeVerdicts(items);
        PortalVerdicts(items);
        TeleportVerdicts(items);
        AbsentVerdicts(items);
        DoorList();
        StuckReport();

        items.Sort((a, b) =>
        {
            var c = string.CompareOrdinal(a.File, b.File);
            return c != 0 ? c : string.CompareOrdinal(a.Id, b.Id);
        });
        Plan.Items.AddRange(items);
        SortLists();
    }

    private void SortLists()
    {
        var doors = Plan.Doors.OrderBy(d => d.ToJsonString(), StringComparer.Ordinal).ToList();
        Plan.Doors.Clear();
        Plan.Doors.AddRange(doors);
        var pending = Plan.Pending.OrderBy(d => d.ToJsonString(), StringComparer.Ordinal).ToList();
        Plan.Pending.Clear();
        Plan.Pending.AddRange(pending);
        var report = Plan.Report.OrderBy(r => r.Code, StringComparer.Ordinal).ThenBy(r => r.Id, StringComparer.Ordinal)
            .ThenBy(r => r.Text, StringComparer.Ordinal).ToList();
        Plan.Report.Clear();
        Plan.Report.AddRange(report);
    }

    private void Count(string code) => Plan.Counts[code] = Plan.Counts.GetValueOrDefault(code) + 1;

    private void Verdict(EntityInfo? e, string? atlasId, string code, JsonObject evidence, string first, string last, string? publishedId)
    {
        Count(code);
        e?.Codes.Add(code);
        Result.Verdicts.Add(new VerdictInfo(e, atlasId, code, evidence.ToJsonString(), first, last, publishedId));
    }

    private static JsonObject Evidence(int sightings, int days, string first, string last, string? extraKey = null, int extra = 0)
    {
        var ev = new JsonObject { ["sightings"] = sightings, ["days"] = days, ["first"] = first, ["last"] = last };
        if (extraKey != null)
            ev[extraKey] = extra;
        return ev;
    }

    private static JsonObject EntityEvidence(EntityInfo e) => Evidence(e.Sightings.Count, e.Days, e.FirstDate, e.LastDate);

    private static JsonObject Op(string op, string id) => new() { ["op"] = op, ["id"] = id };

    private static void Stamp(JsonObject op, string added, JsonObject evidence)
    {
        op["source"] = "observer";
        op["confidence"] = "observed";
        op["added"] = added;
        op["evidence"] = evidence;
    }

    private static JsonObject NearMatch(string type, string name, CellPos near) => new()
    {
        ["type"] = type, ["name"] = name, ["near"] = PosJson(near), ["radius"] = 1.0,
    };

    // ---------------------------------------------------------------------------------------------------------
    // 5.1 entities

    private static string? KindOf(Obs o)
    {
        switch (o.Class.ToLowerInvariant())
        {
            case "npc": return "npc";
            case "vendor": return "vendor";
            case "portal": return "portal";
            case "lifestone": return "lifestone";
            case "door": return "door";
            case "misc":
                if (o.Name.Contains("bindstone", StringComparison.OrdinalIgnoreCase)) return "bindstone";
                if (o.Name.Contains("buffer", StringComparison.OrdinalIgnoreCase)) return "npc";
                return null;
            default: return null;
        }
    }

    private static string TypeOf(string kind) => kind switch
    {
        "npc" => "NPC", "vendor" => "Vendor", "portal" => "Portal", "lifestone" => "Lifestone", "bindstone" => "Bindstone",
        _ => "Door",
    };

    private void BuildEntities()
    {
        var groups = new List<(string Kind, bool Fixed, List<Obs> List)>();
        var byId = new Dictionary<long, int>();
        var clusters = new Dictionary<string, List<(WorldPoint Anchor, int Group)>>(StringComparer.Ordinal);
        foreach (var o in _obs)
        {
            var kind = KindOf(o);
            if (kind == null)
                continue;
            int g;
            if (kind != "portal" && R.IsFixedObjectId(o.ObjId))
            {
                if (!byId.TryGetValue(o.ObjId, out g))
                {
                    g = groups.Count;
                    byId[o.ObjId] = g;
                    groups.Add((kind, true, new List<Obs>()));
                }
            }
            else
            {
                var key = $"{kind}|{o.Wcid}|{o.Name.ToLowerInvariant()}|{o.At.Landblock:x4}";
                if (!clusters.TryGetValue(key, out var list))
                    clusters[key] = list = new List<(WorldPoint, int)>();
                var w = o.At.ToWorld();
                g = -1;
                foreach (var (anchor, gi) in list)
                {
                    if (anchor.FlatDistanceTo(w) <= R.GroupingMeters)
                    {
                        g = gi;
                        break;
                    }
                }

                if (g < 0)
                {
                    g = groups.Count;
                    groups.Add((kind, false, new List<Obs>()));
                    list.Add((w, g));
                }
            }

            groups[g].List.Add(o);
        }

        var built = new List<EntityInfo>();
        foreach (var (kind, isFixed, list) in groups)
        {
            var pos = MedianPos(list.Select(o => o.At).ToList());
            var mw = pos.ToWorld();
            var spread = list.Max(o => o.At.ToWorld().FlatDistanceTo(mw));
            var name = list.GroupBy(o => o.Name).OrderByDescending(x => x.Count()).ThenBy(x => x.Key, StringComparer.Ordinal).First().Key;
            built.Add(new EntityInfo
            {
                Kind = kind, Type = TypeOf(kind), Name = name, Wcid = list.Select(o => o.Wcid).FirstOrDefault(w => w != null),
                Pos = pos, Spread = Math.Round(spread, 2), Roaming = spread > R.RoamingMeters && kind != "door", Fixed = isFixed,
                Sightings = list, Days = list.Select(o => o.Date).Distinct().Count(),
                FirstDate = list.Min(o => o.Date)!, LastDate = list.Max(o => o.Date)!,
            });
        }

        var ordered = built
            .OrderBy(e => e.Sightings[0].Time).ThenBy(e => e.Kind, StringComparer.Ordinal)
            .ThenBy(e => e.Name, StringComparer.Ordinal).ThenBy(e => e.Pos.Landcell).ThenBy(e => e.Pos.X).ThenBy(e => e.Pos.Y).ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            var e = ordered[i];
            Result.Entities.Add(new EntityInfo
            {
                Index = i, Kind = e.Kind, Type = e.Type, Name = e.Name, Wcid = e.Wcid, Pos = e.Pos, Spread = e.Spread,
                Roaming = e.Roaming, Fixed = e.Fixed, Sightings = e.Sightings, Days = e.Days, FirstDate = e.FirstDate,
                LastDate = e.LastDate,
            });
        }
    }

    private string Alloc(string baseId)
    {
        var id = baseId;
        for (var n = 2; !_usedIds.Add(id); n++)
            id = $"{baseId}-{n}";
        return id;
    }

    private void AssignIds()
    {
        foreach (var e in Result.Entities)
        {
            if (e.Kind == "door")
                continue;
            var token = e.Kind switch { "npc" or "vendor" => "npc", "portal" => "portal", _ => "lifestone" };
            e.StableId = Alloc($"obs-{token}-{R.LandblockHex(e.Pos.Landcell)}-{R.Slug(e.Name)}");
        }
    }

    /// <summary>The id of the avoid circle that goes with an NPC item: <c>obs-npc-da55-x</c> gives <c>obs-avoid-da55-x</c>.</summary>
    internal static string AvoidId(string entityId) => "obs-avoid-" + entityId[(entityId.IndexOf('-', 4) + 1)..];

    // ---------------------------------------------------------------------------------------------------------
    // 5.2 NPCs, vendors, lifestones

    private static bool IsNpcType(string t) => t.Equals("NPC", StringComparison.OrdinalIgnoreCase) || t.Equals("Vendor", StringComparison.OrdinalIgnoreCase);

    private static bool IsStoneType(string t) => t.Equals("Lifestone", StringComparison.OrdinalIgnoreCase) || t.Equals("Bindstone", StringComparison.OrdinalIgnoreCase);

    private static bool SameLandblock(MapLocation r, ushort lb)
    {
        if (r.CellId != null && TryCell(r.CellId, out var c) && (ushort)(c >> 16) == lb)
            return true;
        return r.At != null && r.At.Value.Landblock == lb;
    }

    private void NpcLikeVerdicts(List<PlannedItem> items)
    {
        var npcRecs = _atlas.Locations.Where(l => l.At != null && IsNpcType(l.Type)).ToList();
        var stoneRecs = _atlas.Locations.Where(l => l.At != null && IsStoneType(l.Type)).ToList();
        foreach (var e in Result.Entities)
        {
            if (e.Kind is not ("npc" or "vendor" or "lifestone" or "bindstone"))
                continue;
            var w = e.Pos.ToWorld();
            var stone = e.Kind is "lifestone" or "bindstone";
            var recs = stone ? stoneRecs : npcRecs;
            var named = stone ? recs : recs.Where(r => NameEq(r.Name, e.Name)).ToList();

            if (e.Roaming)
            {
                foreach (var r in named)
                    if (r.At!.Value.FlatDistanceTo(w) <= R.NpcMovedMaxMeters)
                        _seenLocations.Add(r);
                e.Note = $"roaming: spread {e.Spread:0.0} m";
                e.Codes.Add("roaming");
                Result.Verdicts.Add(new VerdictInfo(e, null, "roaming", EntityEvidence(e).ToJsonString(), e.FirstDate, e.LastDate, null));
                Plan.Pending.Add(new JsonObject
                {
                    ["kind"] = e.Kind, ["name"] = e.Name, ["at"] = PosJson(e.Pos), ["reason"] = "roaming",
                    ["spread"] = e.Spread, ["sightings"] = e.Sightings.Count, ["first"] = e.FirstDate, ["last"] = e.LastDate,
                });
                continue;
            }

            var near = named.Select(r => (Rec: r, D: r.At!.Value.FlatDistanceTo(w))).OrderBy(x => x.D).ToList();
            var match = near.FirstOrDefault(x => x.D <= R.NpcMatchMeters);
            if (match.Rec != null)
            {
                _seenLocations.Add(match.Rec);
                Verdict(e, match.Rec.OpId ?? match.Rec.Name, "confirmed", EntityEvidence(e), e.FirstDate, e.LastDate, null);
                // A known NPC blocks a walk as much as a new one (field test 2026-12-07: a route up the stairs stuck on
                // a confirmed NPC twice), so every fixed NPC gets a circle; the Atlas record itself stays as it is.
                if (!stone)
                    EmitAvoid(items, e, "npc-confirmed");
                // A base record has the map spot only: add the exact cell, floor and object id, so a walk to it by name
                // (rectl nav find, place:<name>) reaches the right floor.
                if (!stone && match.Rec.Cell == null)
                    EmitRefine(items, e, match.Rec);
                continue;
            }

            if (!stone)
            {
                var moved = near.FirstOrDefault(x => x.D <= R.NpcMovedMaxMeters && SameLandblock(x.Rec, e.Pos.Landblock));
                if (moved.Rec != null)
                {
                    EmitMoved(items, e, moved.Rec, moved.D);
                    continue;
                }
            }

            EmitNew(items, e, stone ? "lifestone-new" : "npc-new");
        }
    }

    private static JsonObject LocationEntry(EntityInfo e)
    {
        var entry = new JsonObject { ["name"] = e.Name, ["type"] = e.Type, ["cell"] = e.Pos.Landcell.ToString("X8") };
        if (!e.Pos.IsIndoor)
            entry["place"] = "outdoor";
        if (e.Wcid != null)
            entry["wcid"] = e.Wcid.Value;
        // Fixed objects keep their id, and /ub usel takes an id in place of a name (names can end in a space).
        if (e.Fixed && e.Sightings.Count > 0)
            entry["guid"] = e.Sightings[^1].ObjId;
        if (!e.Pos.IsIndoor)
        {
            var nav = e.Pos.ToNav();
            entry["ns"] = Math.Round(nav.Ns, 4);
            entry["ew"] = Math.Round(nav.Ew, 4);
        }

        entry["x"] = Round2(e.Pos.X);
        entry["y"] = Round2(e.Pos.Y);
        entry["z"] = Round2(e.Pos.Z);
        return entry;
    }

    private static void EmitAvoid(List<PlannedItem> items, EntityInfo e, string? code = null)
    {
        var id = AvoidId(e.StableId);
        var circle = new JsonObject
        {
            ["id"] = id, ["kind"] = "npc", ["shape"] = "circle", ["at"] = PosJson(e.Pos), ["radius"] = R.AvoidRadius,
            ["zRange"] = new JsonArray(R.AvoidZLow, R.AvoidZHigh), ["names"] = new JsonArray(e.Name), ["use"] = R.AvoidUse,
        };
        Stamp(circle, e.FirstDate, EntityEvidence(e));
        items.Add(new PlannedItem(AvoidFile, id, circle, e.StableId, code ?? e.Codes.LastOrDefault() ?? "npc-new", e.Type, e.Name));
    }

    private void EmitNew(List<PlannedItem> items, EntityInfo e, string code)
    {
        var op = Op("add", e.StableId);
        op["entry"] = LocationEntry(e);
        Stamp(op, e.FirstDate, EntityEvidence(e));
        Verdict(e, null, code, EntityEvidence(e), e.FirstDate, e.LastDate, e.StableId);
        items.Add(new PlannedItem(LocationsFile, e.StableId, op, e.StableId, code, e.Type, e.Name));
        if (code == "npc-new")
            EmitAvoid(items, e);
    }

    private static void EmitRefine(List<PlannedItem> items, EntityInfo e, MapLocation rec)
    {
        var op = Op("override", e.StableId);
        op["match"] = NearMatch(rec.Type, rec.Name, RecPos(rec.At, rec.Cell)!.Value);
        var set = new JsonObject
        {
            ["cell"] = e.Pos.Landcell.ToString("X8"), ["x"] = Round2(e.Pos.X), ["y"] = Round2(e.Pos.Y), ["z"] = Round2(e.Pos.Z),
        };
        if (e.Fixed && e.Sightings.Count > 0)
            set["guid"] = e.Sightings[^1].ObjId;
        op["set"] = set;
        Stamp(op, e.FirstDate, EntityEvidence(e));
        items.Add(new PlannedItem(LocationsFile, e.StableId, op, e.StableId, "npc-refined", e.Type, e.Name));
    }

    private void EmitMoved(List<PlannedItem> items, EntityInfo e, MapLocation rec, double distance)
    {
        _seenLocations.Add(rec);
        var recPos = RecPos(rec.At, rec.Cell)!.Value;
        var op = Op("override", e.StableId);
        op["match"] = NearMatch(rec.Type, rec.Name, recPos);
        var nav = e.Pos.ToNav();
        op["set"] = new JsonObject
        {
            ["cell"] = e.Pos.Landcell.ToString("X8"), ["x"] = Round2(e.Pos.X), ["y"] = Round2(e.Pos.Y), ["z"] = Round2(e.Pos.Z),
            ["ns"] = Math.Round(nav.Ns, 4), ["ew"] = Math.Round(nav.Ew, 4),
        };
        Stamp(op, e.FirstDate, EntityEvidence(e));
        Verdict(e, rec.OpId ?? rec.Name, "npc-moved", EntityEvidence(e), e.FirstDate, e.LastDate, e.StableId);
        items.Add(new PlannedItem(LocationsFile, e.StableId, op, e.StableId, "npc-moved", e.Type, e.Name));
        EmitAvoid(items, e);
        if (distance > R.MovedReportMeters)
            Plan.Report.Add(new ReportItem("moved-far", e.StableId, $"{e.Name} is {distance:0.0} m from its atlas record ({rec.Layer}); published the new position"));
        if (rec.Layer != "base")
            Plan.Report.Add(new ReportItem("conflict", e.StableId, $"{e.Name} seen {distance:0.0} m from the hand-written record {rec.OpId ?? rec.Name} ({rec.Layer})"));
    }

    // ---------------------------------------------------------------------------------------------------------
    // 5.2 / 5.4 portals

    private sealed record PortalMatch(string Key, MapPortal? Atlas, bool TownNet);

    private void PortalVerdicts(List<PlannedItem> items)
    {
        var portals = Result.Entities.Where(e => e.Kind == "portal").ToList();
        if (portals.Count == 0)
            return;
        var tn = _atlas.TownNet.Entries.Concat(_atlas.TownNet.Exits).Where(i => i.Cell != null).Select(i => i.Cell!.Value.ToWorld()).ToList();

        var matches = new Dictionary<EntityInfo, PortalMatch?>();
        foreach (var e in portals)
        {
            var w = e.Pos.ToWorld();
            MapPortal? best = null;
            var bestIndex = -1;
            var bestD = double.MaxValue;
            for (var i = 0; i < _atlas.Portals.Count; i++)
            {
                var d = _atlas.Portals[i].At.FlatDistanceTo(w);
                if (d <= R.PortalMatchMeters && d < bestD)
                {
                    best = _atlas.Portals[i];
                    bestIndex = i;
                    bestD = d;
                }
            }

            if (best != null)
            {
                matches[e] = new PortalMatch("p:" + bestIndex, best, false);
                continue;
            }

            var tnIndex = -1;
            bestD = double.MaxValue;
            for (var i = 0; i < tn.Count; i++)
            {
                var d = tn[i].FlatDistanceTo(w);
                if (d <= R.PortalMatchMeters && d < bestD)
                {
                    tnIndex = i;
                    bestD = d;
                }
            }

            matches[e] = tnIndex >= 0 ? new PortalMatch("t:" + tnIndex, null, true) : null;
        }

        AssignPortalLandings(portals);
        var groups = BuildSpawnGroups(portals, matches);

        foreach (var e in portals)
        {
            var m = matches[e];
            groups.TryGetValue(e, out var group);
            if (m is { TownNet: true })
            {
                Verdict(e, "townnet", "confirmed", EntityEvidence(e), e.FirstDate, e.LastDate, null);
                continue;
            }

            if (m?.Atlas != null)
                _seenPortals.Add(m.Atlas);

            var pool = group != null ? group.SelectMany(g => g.Landings).OrderBy(l => l.Time).ToList() : e.Landings;
            var cluster = pool.Count == 0 ? new List<Landing>() : BestCluster(pool, l => l.To.ToWorld(), R.LandingAgreementMeters);
            CellPos? dst = cluster.Count >= R.MinTeleports ? MedianPos(cluster.Select(l => l.To).ToList()) : null;
            if (dst == null && pool.Count > 0)
                AddPending("portal-dst", e.Name, e.StableId, e.Pos, cluster.Count, R.MinTeleports, pool.Min(l => l.Date)!, pool.Max(l => l.Date)!,
                    "landings do not agree yet");

            if (m == null)
                EmitPortalAdd(items, e, group, dst, cluster);
            else
                EmitPortalOverride(items, e, m.Atlas!, group, dst, cluster);
        }
    }

    private void AssignPortalLandings(List<EntityInfo> portals)
    {
        foreach (var t in Result.Teleports)
        {
            if (!t.Settled || t.ViaKind != "use" || t.ViaAt == null || !string.Equals(t.ViaClass, "Portal", StringComparison.OrdinalIgnoreCase))
                continue;
            var vw = t.ViaAt.Value.ToWorld();
            EntityInfo? best = null;
            var bestD = double.MaxValue;
            foreach (var e in portals)
            {
                if (t.ViaName != null && !NameEq(e.Name, t.ViaName))
                    continue;
                if (t.ViaWcid != null && e.Wcid != null && t.ViaWcid != e.Wcid)
                    continue;
                var d = e.Pos.ToWorld().FlatDistanceTo(vw);
                if (d <= R.PortalMatchMeters && d < bestD)
                {
                    best = e;
                    bestD = d;
                }
            }

            best?.Landings.Add(new Landing(t.File, t.T, t.Time, t.To, t.ViaAt));
        }
    }

    private static bool CoPresent(EntityInfo a, EntityInfo b)
    {
        var limit = TimeSpan.FromMinutes(R.CoPresenceMinutes);
        var x = a.Sightings.Select(s => s.Time).OrderBy(t => t).ToList();
        var y = b.Sightings.Select(s => s.Time).OrderBy(t => t).ToList();
        int i = 0, j = 0;
        while (i < x.Count && j < y.Count)
        {
            if ((x[i] - y[j]).Duration() <= limit)
                return true;
            if (x[i] < y[j]) i++;
            else j++;
        }

        return false;
    }

    /// <summary>Portal entities of one wcid and name, within 500 m, never up together: each member maps to its group.
    /// Two portals that both match (different) atlas portals are known separate portals and never group.</summary>
    private Dictionary<EntityInfo, List<EntityInfo>> BuildSpawnGroups(List<EntityInfo> portals, Dictionary<EntityInfo, PortalMatch?> matches)
    {
        var result = new Dictionary<EntityInfo, List<EntityInfo>>();
        var buckets = portals.Where(e => matches[e] is not { TownNet: true })
            .GroupBy(e => (e.Wcid, Name: e.Name.ToLowerInvariant()));
        foreach (var bucket in buckets.OrderBy(b => b.Key.Name, StringComparer.Ordinal).ThenBy(b => b.Key.Wcid))
        {
            var groups = new List<List<EntityInfo>>();
            foreach (var e in bucket.OrderBy(x => x.Index))
            {
                List<EntityInfo>? home = null;
                foreach (var g in groups)
                {
                    var ok = true;
                    foreach (var o in g)
                    {
                        if (e.Pos.ToWorld().FlatDistanceTo(o.Pos.ToWorld()) > R.SpawnGroupMeters
                            || (matches[e] != null && matches[o] != null) || CoPresent(e, o))
                        {
                            ok = false;
                            break;
                        }
                    }

                    if (ok)
                    {
                        home = g;
                        break;
                    }
                }

                if (home == null)
                    groups.Add(home = new List<EntityInfo>());
                home.Add(e);
            }

            foreach (var g in groups.Where(g => g.Count >= 2))
            {
                var id = Alloc($"obs-portalgroup-{R.LandblockHex(g[0].Pos.Landcell)}-{R.Slug(g[0].Name)}");
                foreach (var e in g)
                {
                    e.GroupId = id;
                    result[e] = g;
                }
            }
        }

        return result;
    }

    private static JsonArray TagsWith(IReadOnlyList<string>? existing)
    {
        var tags = new JsonArray();
        foreach (var t in (existing ?? Array.Empty<string>()).Append(R.SpawnGroupTag).Distinct(StringComparer.Ordinal))
            tags.Add(t);
        return tags;
    }

    private void EmitPortalAdd(List<PlannedItem> items, EntityInfo e, List<EntityInfo>? group, CellPos? dst, List<Landing> cluster)
    {
        var entry = new JsonObject { ["name"] = e.Name };
        if (e.Wcid != null)
            entry["wcid"] = e.Wcid.Value;
        entry["src"] = PosJson(e.Pos);
        if (dst != null)
            entry["dst"] = PosJson(dst.Value);
        entry["minLevel"] = 0;
        entry["maxLevel"] = 0;
        if (e.GroupId != null)
        {
            entry["spawnGroup"] = e.GroupId;
            entry["tags"] = TagsWith(null);
        }

        var evidence = dst != null ? Evidence(e.Sightings.Count, e.Days, e.FirstDate, e.LastDate, "landings", cluster.Count) : EntityEvidence(e);
        var op = Op("add", e.StableId);
        op["entry"] = entry;
        Stamp(op, e.FirstDate, evidence);
        var code = group != null ? "portal-spots" : "portal-missing";
        Verdict(e, null, code, evidence, e.FirstDate, e.LastDate, e.StableId);
        items.Add(new PlannedItem(PortalsFile, e.StableId, op, e.GroupId ?? e.StableId, code, "Portal", e.Name));
    }

    private void EmitPortalOverride(List<PlannedItem> items, EntityInfo e, MapPortal atlas, List<EntityInfo>? group, CellPos? dst, List<Landing> cluster)
    {
        var set = new JsonObject();
        var codes = new List<string>();
        if (group != null && atlas.SpawnGroup == null)
        {
            set["spawnGroup"] = e.GroupId;
            set["tags"] = TagsWith(atlas.Tags);
            codes.Add("portal-spots");
        }

        if (dst != null && atlas.Destination != null && dst.Value.ToWorld().FlatDistanceTo(atlas.Destination.Value) > R.DestMismatchMeters)
        {
            set["dest"] = PosJson(dst.Value);
            codes.Add("dest-mismatch");
            var d = dst.Value.ToWorld().FlatDistanceTo(atlas.Destination.Value);
            Plan.Report.Add(new ReportItem("moved-far", e.StableId, $"{e.Name}: landings are {d:0.0} m from the atlas destination; published the new one"));
            if (atlas.Layer != "base")
                Plan.Report.Add(new ReportItem("conflict", e.StableId, $"{e.Name}: {cluster.Count} landings are {d:0.0} m from the hand-written destination ({atlas.Layer})"));
        }

        if (codes.Count == 0)
        {
            Verdict(e, atlas.OpId ?? atlas.Name, "confirmed", EntityEvidence(e), e.FirstDate, e.LastDate, null);
            return;
        }

        var evidence = Evidence(e.Sightings.Count, e.Days, e.FirstDate, e.LastDate, dst != null ? "landings" : null, cluster.Count);
        var op = Op("override", e.StableId);
        op["match"] = NearMatch("Portal", atlas.Name, RecPos(atlas.At, atlas.Cell)!.Value);
        op["set"] = set;
        Stamp(op, e.FirstDate, evidence);
        foreach (var c in codes)
            Verdict(e, atlas.OpId ?? atlas.Name, c, evidence, e.FirstDate, e.LastDate, e.StableId);
        items.Add(new PlannedItem(PortalsFile, e.StableId, op, e.GroupId ?? e.StableId, codes[0], "Portal", e.Name));
    }

    // ---------------------------------------------------------------------------------------------------------
    // 5.2 recalls and gem / NPC teleports

    private static void AddTo<TKey>(SortedDictionary<TKey, List<Landing>> d, TKey key, Landing l) where TKey : notnull
    {
        if (!d.TryGetValue(key, out var list))
            d[key] = list = new List<Landing>();
        list.Add(l);
    }

    private void TeleportVerdicts(List<PlannedItem> items)
    {
        var gems = new SortedDictionary<string, List<Landing>>(StringComparer.Ordinal);
        var gemNames = new Dictionary<string, string>(StringComparer.Ordinal);
        var npcs = new SortedDictionary<string, List<Landing>>(StringComparer.Ordinal);
        var npcNames = new Dictionary<string, string>(StringComparer.Ordinal);
        var recalls = new SortedDictionary<long, List<Landing>>();
        foreach (var t in Result.Teleports)
        {
            if (!t.Settled)
                continue;
            var landing = new Landing(t.File, t.T, t.Time, t.To, t.ViaAt);
            if (t.ViaKind == "useItem" && !string.IsNullOrEmpty(t.ViaName))
            {
                var key = t.ViaName.ToLowerInvariant();
                gemNames[key] = t.ViaName;
                AddTo(gems, key, landing);
            }
            else if (t.ViaKind == "use" && !string.IsNullOrEmpty(t.ViaName) && t.ViaClass is { } cls
                     && (cls.Equals("Npc", StringComparison.OrdinalIgnoreCase) || cls.Equals("Vendor", StringComparison.OrdinalIgnoreCase)))
            {
                var key = t.ViaName.ToLowerInvariant();
                npcNames[key] = t.ViaName;
                AddTo(npcs, key, landing);
            }
            else if (t.ViaKind == "cast" && t.ViaSpell != null)
            {
                AddTo(recalls, t.ViaSpell.Value, landing);
            }
        }

        foreach (var (key, list) in gems)
            if (!R.IsTiedGem(gemNames[key]))
                TeleportKind(items, "gem", gemNames[key], list);
        foreach (var (key, list) in npcs)
            TeleportKind(items, "npc", npcNames[key], list);

        foreach (var (spell, list) in recalls)
        {
            var rec = _atlas.Recalls.FirstOrDefault(r => r.Spell == spell);
            if (rec == null)
                continue; // not a fixed-destination recall (tied recalls are not in the atlas)
            var cluster = BestCluster(list, l => l.To.ToWorld(), R.LandingAgreementMeters);
            var first = cluster.Count > 0 ? cluster.Min(l => l.Date)! : list.Min(l => l.Date)!;
            var last = cluster.Count > 0 ? cluster.Max(l => l.Date)! : list.Max(l => l.Date)!;
            if (cluster.Count < R.MinTeleports)
            {
                if (rec.At != null && MedianPos(list.Select(l => l.To).ToList()).ToWorld().FlatDistanceTo(rec.At.Value) > R.DestMismatchMeters)
                    AddPending("recall", rec.Name, $"recall:{spell}", MedianPos(list.Select(l => l.To).ToList()), cluster.Count, R.MinTeleports,
                        first, last, "landings do not agree yet");
                continue;
            }

            var land = MedianPos(cluster.Select(l => l.To).ToList());
            var evidence = Evidence(0, cluster.Select(l => l.Date).Distinct().Count(), first, last, "landings", cluster.Count);
            if (rec.At == null || land.ToWorld().FlatDistanceTo(rec.At.Value) <= R.DestMismatchMeters)
            {
                Verdict(null, $"recall:{spell}", "confirmed", evidence, first, last, null);
                continue;
            }

            var d = land.ToWorld().FlatDistanceTo(rec.At.Value);
            var id = Alloc($"obs-recall-{R.LandblockHex(land.Landcell)}-{R.Slug(rec.Name)}");
            var op = Op("override", id);
            op["match"] = new JsonObject { ["spell"] = spell };
            var nav = land.ToNav();
            op["set"] = new JsonObject
            {
                ["cell"] = land.Landcell.ToString("X8"), ["x"] = Round2(land.X), ["y"] = Round2(land.Y), ["z"] = Round2(land.Z),
                ["ns"] = Math.Round(nav.Ns, 4), ["ew"] = Math.Round(nav.Ew, 4),
            };
            Stamp(op, first, evidence);
            Verdict(null, $"recall:{spell}", "recall-mismatch", evidence, first, last, id);
            items.Add(new PlannedItem(RecallsFile, id, op, id, "recall-mismatch", "recall", rec.Name));
            Plan.Report.Add(new ReportItem("moved-far", id, $"{rec.Name}: {cluster.Count} landings are {d:0.0} m from the atlas recall; published the new position"));
            if (rec.Layer != "base")
                Plan.Report.Add(new ReportItem("conflict", id, $"{rec.Name}: landings differ from the hand-written recall {rec.OpId} ({rec.Layer})"));
        }
    }

    private void TeleportKind(List<PlannedItem> items, string kind, string name, List<Landing> list)
    {
        var cluster = BestCluster(list, l => l.To.ToWorld(), R.LandingAgreementMeters);
        var first = cluster.Count > 0 ? cluster.Min(l => l.Date)! : list.Min(l => l.Date)!;
        var last = cluster.Count > 0 ? cluster.Max(l => l.Date)! : list.Max(l => l.Date)!;
        if (cluster.Count < R.MinTeleports)
        {
            AddPending("teleport", name, $"teleport:{kind}:{name.ToLowerInvariant()}", MedianPos(list.Select(l => l.To).ToList()), cluster.Count,
                R.MinTeleports, first, last, "landings do not agree yet");
            return;
        }

        var land = MedianPos(cluster.Select(l => l.To).ToList());
        var evidence = Evidence(0, cluster.Select(l => l.Date).Distinct().Count(), first, last, "landings", cluster.Count);
        var known = _atlas.Teleports.FirstOrDefault(t => t.Kind == kind && NameEq(t.Name, name));
        if (known != null && (known.To == null || land.ToWorld().FlatDistanceTo(known.To.Value) <= R.DestMismatchMeters))
        {
            Verdict(null, known.OpId ?? known.Name, "confirmed", evidence, first, last, null);
            return;
        }

        var id = Alloc($"obs-teleport-{R.LandblockHex(land.Landcell)}-{R.Slug(name)}");
        if (known != null)
        {
            var d = land.ToWorld().FlatDistanceTo(known.To!.Value);
            var ov = Op("override", id);
            ov["match"] = new JsonObject { ["type"] = kind, ["name"] = name };
            ov["set"] = new JsonObject { ["to"] = PosJson(land) };
            Stamp(ov, first, evidence);
            Verdict(null, known.OpId ?? known.Name, "dest-mismatch", evidence, first, last, id);
            items.Add(new PlannedItem(TeleportsFile, id, ov, id, "dest-mismatch", "teleport", name));
            Plan.Report.Add(new ReportItem("moved-far", id, $"{kind} teleport {name}: landings are {d:0.0} m from the atlas entry; published the new one"));
            if (known.Layer != "base")
                Plan.Report.Add(new ReportItem("conflict", id, $"{kind} teleport {name}: landings differ from the hand-written entry {known.OpId} ({known.Layer})"));
            return;
        }

        var entry = new JsonObject { ["kind"] = kind };
        if (kind == "gem")
        {
            entry["trigger"] = new JsonObject { ["item"] = name };
            entry["from"] = "anywhere";
        }
        else
        {
            entry["trigger"] = new JsonObject { ["npc"] = name };
            var from = list.Where(l => l.Via != null).Select(l => l.Via!.Value).ToList();
            if (from.Count > 0)
            {
                var f = PosJson(MedianPos(from));
                f["radius"] = 5.0;
                entry["from"] = f;
            }
        }

        entry["to"] = PosJson(land);
        if (kind == "gem")
            entry["requires"] = new JsonObject { ["item"] = name };
        entry["perCharacter"] = false;
        var op = Op("add", id);
        op["entry"] = entry;
        Stamp(op, first, evidence);
        Verdict(null, null, "teleport-new", evidence, first, last, id);
        items.Add(new PlannedItem(TeleportsFile, id, op, id, "teleport-new", "teleport", name));
    }

    // ---------------------------------------------------------------------------------------------------------
    // 5.3 absent

    private static bool Covers(VisitInfo v, uint cell, double lx, double ly)
    {
        if (v.Indoor)
        {
            foreach (var c in v.Cells)
                if ((ushort)(c >> 16) == (ushort)(cell >> 16) && Math.Abs((int)(c & 0xFFFF) - (int)(cell & 0xFFFF)) <= R.AbsentIndoorCellDistance)
                    return true;
            return false;
        }

        foreach (var (gx, gy) in v.Grid)
        {
            var cx = (gx + 0.5) * R.GridSquareMeters;
            var cy = (gy + 0.5) * R.GridSquareMeters;
            if (Math.Sqrt((cx - lx) * (cx - lx) + (cy - ly) * (cy - ly)) <= R.AbsentOutdoorMeters)
                return true;
        }

        return false;
    }

    private List<VisitInfo> CoveringVisits(WorldPoint at, CellPos? cell, string? cellId)
    {
        uint? id = cellId != null && TryCell(cellId, out var parsed) ? parsed : cell?.Landcell;
        if (id != null && Cells.IsIndoor(id.Value))
        {
            var lb = (ushort)(id.Value >> 16);
            return _visitIndex.TryGetValue((lb, true), out var l) ? l.Where(v => Covers(v, id.Value, 0, 0)).ToList() : new List<VisitInfo>();
        }

        var p = RecPos(at, cell);
        if (p == null)
            return new List<VisitInfo>();
        return _visitIndex.TryGetValue((p.Value.Landblock, false), out var list)
            ? list.Where(v => Covers(v, p.Value.Landcell, p.Value.X, p.Value.Y)).ToList()
            : new List<VisitInfo>();
    }

    private void AbsentVerdicts(List<PlannedItem> items)
    {
        var spawnPortals = Result.Entities.Where(e => e.GroupId != null).ToList();
        var candidates = new List<(string Name, string Type, WorldPoint At, CellPos? Cell, string? CellId, string Layer, string? OpId, bool Spawn)>();
        foreach (var l in _atlas.Locations.Where(l => l.At != null && IsNpcType(l.Type) && !_seenLocations.Contains(l)))
            candidates.Add((l.Name, l.Type, l.At!.Value, l.Cell, l.CellId, l.Layer, l.OpId, false));
        foreach (var p in _atlas.Portals.Where(p => !_seenPortals.Contains(p)))
        {
            var spawn = p.SpawnGroup != null || (p.Tags?.Contains(R.SpawnGroupTag) ?? false)
                        || spawnPortals.Any(e => NameEq(e.Name, p.Name) && e.Pos.ToWorld().FlatDistanceTo(p.At) <= R.SpawnGroupMeters);
            candidates.Add((p.Name, "Portal", p.At, p.Cell, p.CellId, p.Layer, p.OpId, spawn));
        }

        foreach (var c in candidates.OrderBy(c => c.At.X).ThenBy(c => c.At.Y).ThenBy(c => c.Name, StringComparer.Ordinal).ThenBy(c => c.Type, StringComparer.Ordinal))
        {
            if (c.Spawn)
                continue;
            var visits = CoveringVisits(c.At, c.Cell, c.CellId);
            if (visits.Count == 0)
                continue;
            visits = visits.OrderBy(v => v.EnterTime).ThenBy(v => v.File, StringComparer.Ordinal).ToList();
            var pos = RecPos(c.At, c.Cell)!.Value;
            var met = false;
            var days = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < visits.Count && !met; i++)
            {
                days.Add(visits[i].Date);
                met = i + 1 >= R.AbsentMinVisits && days.Count >= R.AbsentMinDays;
            }

            var first = visits[0].Date;
            var last = visits[^1].Date;
            var dayCount = visits.Select(v => v.Date).Distinct().Count();
            var provisional = $"obs-absent-{R.LandblockHex(pos.Landcell)}-{R.Slug(c.Name)}";
            if (!met)
            {
                Result.Absent.Add(new AbsentCandidate(provisional, c.Name, c.Type, c.Layer, c.OpId, pos, visits, false));
                AddPending("absent", c.Name, provisional, pos, visits.Count, R.AbsentMinVisits, first, last,
                    $"{visits.Count} covering visit(s) on {dayCount} day(s), need {R.AbsentMinVisits} on {R.AbsentMinDays}");
                continue;
            }

            var id = Alloc(provisional);
            Result.Absent.Add(new AbsentCandidate(id, c.Name, c.Type, c.Layer, c.OpId, pos, visits, true));
            var evidence = Evidence(0, dayCount, first, last, "visits", visits.Count);
            var op = Op("remove", id);
            op["match"] = NearMatch(c.Type, c.Name, pos);
            op["reason"] = $"not seen on {visits.Count} visits over {dayCount} days that covered its spot";
            Stamp(op, first, evidence);
            Verdict(null, c.OpId ?? c.Name, "absent", evidence, first, last, id);
            items.Add(new PlannedItem(c.Type == "Portal" ? PortalsFile : LocationsFile, id, op, id, "absent", c.Type, c.Name));
            Plan.Report.Add(new ReportItem("absent", id, $"{c.Type} {c.Name} ({c.Layer}) removed: never seen on {visits.Count} covering visits over {dayCount} days"));
            if (c.Layer != "base")
                Plan.Report.Add(new ReportItem("conflict", id, $"{c.Name}: the hand-written record {c.OpId} ({c.Layer}) is removed because it was never seen"));
        }
    }

    // ---------------------------------------------------------------------------------------------------------
    // doors, pending, stuck

    private void DoorList()
    {
        foreach (var e in Result.Entities.Where(e => e.Kind == "door"))
        {
            Count("door");
            var d = new JsonObject { ["name"] = e.Name, ["at"] = PosJson(e.Pos) };
            if (e.Wcid != null)
                d["wcid"] = e.Wcid.Value;
            d["sightings"] = e.Sightings.Count;
            d["first"] = e.FirstDate;
            d["last"] = e.LastDate;
            Plan.Doors.Add(d);
            e.Codes.Add("door");
            Result.Verdicts.Add(new VerdictInfo(e, null, "door", EntityEvidence(e).ToJsonString(), e.FirstDate, e.LastDate, null));
        }
    }

    private void AddPending(string kind, string name, string id, CellPos at, int have, int need, string first, string last, string reason)
    {
        Plan.Pending.Add(new JsonObject
        {
            ["kind"] = kind, ["name"] = name, ["id"] = id, ["at"] = PosJson(at), ["have"] = have, ["need"] = need,
            ["first"] = first, ["last"] = last, ["reason"] = reason,
        });
        _stuck.Add((id, name, first, reason, have, need));
    }

    private void StuckReport()
    {
        foreach (var s in _stuck)
        {
            if (!DateTime.TryParse(s.First, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var first))
                continue;
            var days = (_now.Date - first.Date).TotalDays;
            if (days >= R.StuckBelowThresholdDays)
                Plan.Report.Add(new ReportItem("stuck-below-threshold", s.Id, $"{s.Name}: {s.Have} of {s.Need} since {s.First} ({(int)days} days): {s.Reason}"));
        }
    }
}
