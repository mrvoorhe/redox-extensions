using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using RedoxExtensions.Nav;
using R = RedoxExtensions.Observer.Analysis.ObserverRules;

namespace RedoxExtensions.Observer.Analysis;

/// <summary>What one <see cref="MobSpotStore.Update"/> did.  The counts are what the performance tests hold it to: they
/// follow the new data, never the history.</summary>
public sealed class MobUpdate
{
    public int Sightings { get; set; }
    public int Ignored { get; set; }
    public int Landblocks { get; set; }
    public int SpotsLoaded { get; set; }
    public int SpotsSaved { get; set; }
    public int NewSpots { get; set; }
    public int VisitsRecounted { get; set; }
    public int Regrouped { get; set; }
    public List<string> NewNames { get; } = new();
    public List<ReportItem> Report { get; } = new();
}

/// <summary>
/// The monster spawn spots in the database, kept up to date from what is new (MonsterRecorder.md §12).  A pass takes the
/// sightings and visits no earlier pass has seen, loads the spots of just their landblocks, and saves those that changed,
/// all in one transaction: a crash leaves everything for the next pass.
/// </summary>
public sealed class MobSpotStore
{
    private readonly SqliteConnection _db;
    private SqliteTransaction _tx = null!;
    private MobUpdate _u = new();

    public MobSpotStore(SqliteConnection db) => _db = db;

    /// <param name="ignoreName">True for a monster name an ignore rule drops.</param>
    /// <param name="anchors">Ids given out before this database existed; read only while it knows none.</param>
    public MobUpdate Update(Func<string, bool>? ignoreName = null, Func<IReadOnlyList<MobAnchor>>? anchors = null)
    {
        _u = new MobUpdate();
        using var tx = _db.BeginTransaction();
        _tx = tx;
        ImportAnchors(anchors);
        var dropped = Names(ignoreName ?? (_ => false));
        var visitedBy = CountVisits();
        Regroup(dropped);
        foreach (var group in LoadSightings("m.spot_id IS NULL").GroupBy(s => s.S.At.Landblock).OrderBy(g => g.Key))
            UpdateLandblock(group.Key, group, dropped, fresh: false);
        RecountVisits(visitedBy);
        tx.Commit();
        return _u;
    }

    // -------------------------------------------------------------------------------------------- reading

    /// <summary>All spots, or those of some landblocks.  Works on a read-only connection.</summary>
    public static List<MobSpotState> LoadSpots(SqliteConnection db, string? landblock = null, SqliteTransaction? tx = null)
    {
        var list = new List<MobSpotState>();
        using var c = db.CreateCommand();
        c.Transaction = tx;
        c.CommandText = "SELECT id, stable_id, landblock, indoor, x, y, z, visits, state FROM mob_spot" + (landblock == null ? "" : " WHERE landblock=$lb") + " ORDER BY id";
        if (landblock != null) c.Parameters.AddWithValue("$lb", landblock);
        using var r = c.ExecuteReader();
        while (r.Read())
        {
            var sp = MobSpotState.FromState(r.GetString(8));
            sp.Row = r.GetInt64(0);
            sp.Id = r.GetString(1);
            sp.Landblock = ushort.Parse(r.GetString(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            sp.Indoor = r.GetInt64(3) != 0;
            sp.X = r.GetDouble(4);
            sp.Y = r.GetDouble(5);
            sp.Z = r.GetDouble(6);
            sp.Visits = (int)r.GetInt64(7);
            list.Add(sp);
        }

        return list;
    }

    /// <summary>The sightings behind one spot, oldest first.</summary>
    public static List<MobSighting> SightingsOf(SqliteConnection db, MobSpotState spot) =>
        ReadSightings(db, null, $"m.spot_id={spot.Row}", null).Select(s => s.S).ToList();

    private List<(long Row, MobSighting S)> LoadSightings(string where) => ReadSightings(_db, _tx, where, row => Exec($"UPDATE mob_sighting SET spot_id=0 WHERE id={row}"));

    /// <param name="bad">Called with rows that can't be read (after the query is done).</param>
    private static List<(long Row, MobSighting S)> ReadSightings(SqliteConnection db, SqliteTransaction? tx, string where, Action<long>? bad)
    {
        var list = new List<(long, MobSighting)>();
        var unreadable = new List<long>();
        using (var c = db.CreateCommand())
        {
            c.Transaction = tx;
            c.CommandText = "SELECT p.name, m.t, m.obj_id, m.wcid, m.name, m.species, m.level, m.cell, m.x, m.y, m.z, m.game_hour, m.still, m.source, m.id " +
                            $"FROM mob_sighting m JOIN spool_progress p ON p.id = m.file_id WHERE {where} ORDER BY m.t, p.name, m.obj_id, m.id";
            using var r = c.ExecuteReader();
            while (r.Read())
            {
                var t = r.GetString(1);
                if (!uint.TryParse(r.GetString(7), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var cell)
                    || !DateTime.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time))
                {
                    unreadable.Add(r.GetInt64(14));
                    continue;
                }

                list.Add((r.GetInt64(14), new MobSighting(r.GetString(0), t, time, r.GetInt64(2), r.IsDBNull(3) ? null : r.GetInt64(3), r.GetString(4),
                    r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : (int)r.GetInt64(6),
                    new CellPos(cell, r.GetDouble(8), r.GetDouble(9), r.GetDouble(10)),
                    r.IsDBNull(11) ? null : r.GetDouble(11), r.IsDBNull(12) ? null : r.GetInt64(12) != 0, r.GetString(13))));
            }
        }

        if (bad != null) unreadable.ForEach(bad);
        return list;
    }

    // -------------------------------------------------------------------------------------------- names, anchors

    private void ImportAnchors(Func<IReadOnlyList<MobAnchor>>? anchors)
    {
        if (anchors == null || Scalar("SELECT EXISTS(SELECT 1 FROM mob_anchor)") is not 0L) return;
        foreach (var a in anchors()) SaveAnchor(a);
    }

    private void SaveAnchor(MobAnchor a) =>
        Exec("INSERT INTO mob_anchor(stable_id, landblock, n, indoor, x, y, z) VALUES($s,$lb,$n,$i,$x,$y,$z) " +
             "ON CONFLICT(stable_id) DO UPDATE SET x=$x, y=$y, z=$z",
            ("$s", a.Id), ("$lb", Hex(a.Landblock)), ("$n", a.N), ("$i", a.Indoor ? 1 : 0),
            ("$x", Math.Round(a.X, 2)), ("$y", Math.Round(a.Y, 2)), ("$z", Math.Round(a.Z, 2)));

    public static List<MobAnchor> LoadAnchors(SqliteConnection db, string? landblock = null, SqliteTransaction? tx = null)
    {
        var list = new List<MobAnchor>();
        using var c = db.CreateCommand();
        c.Transaction = tx;
        c.CommandText = "SELECT stable_id, landblock, n, indoor, x, y, z FROM mob_anchor" + (landblock == null ? "" : " WHERE landblock=$lb") + " ORDER BY landblock, n";
        if (landblock != null) c.Parameters.AddWithValue("$lb", landblock);
        using var r = c.ExecuteReader();
        while (r.Read())
            list.Add(new MobAnchor(r.GetString(0), ushort.Parse(r.GetString(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture), (int)r.GetInt64(2),
                r.GetInt64(3) != 0, r.GetDouble(4), r.GetDouble(5), r.GetDouble(6)));
        return list;
    }

    /// <summary>Records names seen for the first time and returns the dropped ones.  A name whose ignore rule came or went
    /// has the landblocks it was seen in grouped again.</summary>
    private HashSet<string> Names(Func<string, bool> ignore)
    {
        var known = new Dictionary<string, bool>(StringComparer.Ordinal);
        Read("SELECT name, dropped FROM mob_name", r => known[r.GetString(0)] = r.GetInt64(1) != 0);
        var arrived = new List<string>();
        Read("SELECT DISTINCT name FROM mob_sighting WHERE spot_id IS NULL ORDER BY name", r => arrived.Add(r.GetString(0)));
        foreach (var name in arrived.Where(n => !known.ContainsKey(n)))
        {
            known[name] = ignore(name);
            Exec("INSERT INTO mob_name(name, dropped) VALUES($n,$d)", ("$n", name), ("$d", known[name] ? 1 : 0));
            if (!known[name]) _u.NewNames.Add(name);
        }

        foreach (var (name, was) in known.ToList())
        {
            var now = ignore(name);
            if (now == was) continue;
            known[name] = now;
            Exec("UPDATE mob_name SET dropped=$d WHERE name=$n", ("$n", name), ("$d", now ? 1 : 0));
            Exec("INSERT OR IGNORE INTO mob_regroup(landblock) SELECT DISTINCT upper(substr(cell, 1, 4)) FROM mob_sighting WHERE name=$n", ("$n", name));
        }

        if (_u.NewNames.Count > 0)
            _u.Report.Add(new ReportItem("mob-new-names", "monsters", $"{_u.NewNames.Count} monster name(s) seen for the first time (observer mobs new)"));
        return known.Where(k => k.Value).Select(k => k.Key).ToHashSet(StringComparer.Ordinal);
    }

    // -------------------------------------------------------------------------------------------- spots

    /// <summary>Drops the spots of the landblocks asked for and groups all their sightings again.  Ids come back from the
    /// anchors.</summary>
    private void Regroup(HashSet<string> dropped)
    {
        var landblocks = new List<string>();
        Read("SELECT landblock FROM mob_regroup ORDER BY landblock", r => landblocks.Add(r.GetString(0)));
        foreach (var hex in landblocks)
        {
            _u.Regrouped++;
            Exec("DELETE FROM mob_spot WHERE landblock=$lb", ("$lb", hex));
            MarkDirty(hex);
            if (!ushort.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var lb)) continue;
            UpdateLandblock(lb, LoadSightings($"upper(substr(m.cell, 1, 4))='{lb:X4}'"), dropped, fresh: true);
        }

        Exec("DELETE FROM mob_regroup");
    }

    private void UpdateLandblock(ushort lb, IEnumerable<(long Row, MobSighting S)> sightings, HashSet<string> dropped, bool fresh)
    {
        _u.Landblocks++;
        var hex = Hex(lb);
        var spots = fresh ? new List<MobSpotState>() : LoadSpots(_db, hex, _tx);
        _u.SpotsLoaded += spots.Count;
        foreach (var (row, s) in sightings)
        {
            if (dropped.Contains(s.Name))
            {
                _u.Ignored++;
                Exec("UPDATE mob_sighting SET spot_id=0 WHERE id=$i", ("$i", row));
                continue;
            }

            _u.Sightings++;
            var spot = Nearest(spots, s.At.IsIndoor, s.At.X, s.At.Y, s.At.Z, R.SpotRadius, null);
            if (spot == null)
            {
                spot = new MobSpotState { Landblock = lb, Indoor = s.At.IsIndoor };
                spots.Add(spot);
            }

            spot.Add(row, s);
        }

        var gone = Merge(spots);
        Split(spots);
        var changed = spots.Where(s => s.Changed).ToList();
        if (changed.Count == 0 && gone.Count == 0) return;
        foreach (var sp in changed) sp.Describe();
        AssignIds(hex, spots);
        foreach (var g in gone.Where(g => g.Row != 0))
        {
            Exec("DELETE FROM mob_spot WHERE id=$i", ("$i", g.Row));
            _u.Report.Add(new ReportItem("mobspot-merged", g.Id, "spawn spot gone: merged into a nearby spot"));
        }

        foreach (var sp in changed) Save(sp);
        MarkDirty(hex);
    }

    private static MobSpotState? Nearest(List<MobSpotState> spots, bool indoor, double x, double y, double z, double within, MobSpotState? not)
    {
        MobSpotState? best = null;
        var bestD = double.MaxValue;
        foreach (var sp in spots)
        {
            if (sp.Indoor != indoor || sp == not || !MobSpots.ZClose(indoor, sp.Z, z)) continue;
            var d = MobSpots.Dist(sp.X, sp.Y, x, y);
            if (d <= within && d < bestD)
            {
                best = sp;
                bestD = d;
            }
        }

        return best;
    }

    /// <summary>Changed spots that ended up closer than <see cref="ObserverRules.SpotMerge"/> to another become one with it;
    /// the one seen first keeps its place.  Returns the spots that are gone.</summary>
    private static List<MobSpotState> Merge(List<MobSpotState> spots)
    {
        var gone = new List<MobSpotState>();
        var dead = new HashSet<MobSpotState>();
        var todo = new Queue<MobSpotState>(spots.Where(s => s.Changed));
        while (todo.TryDequeue(out var sp))
        {
            if (dead.Contains(sp)) continue;
            var near = Nearest(spots, sp.Indoor, sp.X, sp.Y, sp.Z, Math.BitDecrement(R.SpotMerge), sp);
            if (near == null) continue;
            var (keep, lose) = sp.First <= near.First ? (sp, near) : (near, sp);
            keep.Merge(lose);
            spots.Remove(lose);
            dead.Add(lose);
            gone.Add(lose);
            todo.Enqueue(keep);
        }

        return gone;
    }

    /// <summary>A changed spot whose sightings form two groups far apart splits once; the larger group keeps the spot.  Rare,
    /// so it reads that spot's sightings again to keep both counts exact.</summary>
    private void Split(List<MobSpotState> spots)
    {
        foreach (var sp in spots.Where(s => s.Changed).ToList())
        {
            if (sp.SplitCenters() is not { } c) continue;
            var rows = new List<(long Row, MobSighting S)>(sp.Joined);
            foreach (var old in sp.MergedRows.Append(sp.Row).Where(r => r != 0))
                rows.AddRange(LoadSightings($"m.spot_id={old}"));
            var a = new List<(long Row, MobSighting S)>();
            var b = new List<(long Row, MobSighting S)>();
            foreach (var r in rows.OrderBy(r => r.S.Time).ThenBy(r => r.Row))
                (MobSpots.Dist(r.S.At.X, r.S.At.Y, c.A.X, c.A.Y) <= MobSpots.Dist(r.S.At.X, r.S.At.Y, c.B.X, c.B.Y) ? a : b).Add(r);
            var aFirst = a.Min(r => r.S.Time) <= b.Min(r => r.S.Time);
            var (stay, leave) = a.Count > b.Count || (a.Count == b.Count && aFirst) ? (a, b) : (b, a);
            MobSpotState Of(List<(long Row, MobSighting S)> part)
            {
                var n = new MobSpotState { Landblock = sp.Landblock, Indoor = sp.Indoor };
                foreach (var (row, s) in part) n.Add(row, s);
                return n;
            }

            var kept = Of(stay);
            kept.Row = sp.Row;
            kept.Id = sp.Id;
            kept.Visits = sp.Visits;
            spots[spots.IndexOf(sp)] = kept;
            var split = Of(leave);
            spots.Add(split);
        }
    }

    /// <summary>A new spot takes the nearest id no spot holds within <see cref="ObserverRules.SpotRadius"/>, else the next
    /// number of its landblock, in the order they were first seen.</summary>
    private void AssignIds(string hex, List<MobSpotState> spots)
    {
        var fresh = spots.Where(s => s.Id.Length == 0).ToList();
        if (fresh.Count == 0) return;
        var anchors = LoadAnchors(_db, hex, _tx);
        var held = spots.Where(s => s.Id.Length > 0).Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        var pairs = new List<(double D, MobSpotState Spot, MobAnchor Anchor)>();
        foreach (var a in anchors.Where(a => !held.Contains(a.Id)))
        foreach (var sp in fresh)
        {
            if (a.Indoor != sp.Indoor || !MobSpots.ZClose(sp.Indoor, a.Z, sp.Z)) continue;
            var d = MobSpots.Dist(a.X, a.Y, sp.X, sp.Y);
            if (d <= R.SpotRadius) pairs.Add((d, sp, a));
        }

        foreach (var (_, sp, a) in pairs.OrderBy(p => p.D).ThenBy(p => p.Anchor.N).ThenBy(p => p.Spot.First))
            if (sp.Id.Length == 0 && held.Add(a.Id))
                sp.Id = a.Id;

        var next = anchors.Count == 0 ? 0 : anchors.Max(a => a.N);
        var saved = spots.Where(s => s.Row != 0).ToList();
        foreach (var sp in fresh.Where(s => s.Id.Length == 0).OrderBy(s => s.First).ThenBy(s => s.X).ThenBy(s => s.Y))
        {
            sp.Id = MobSpots.IdFor(sp.Landblock, ++next);
            _u.NewSpots++;
            var near = Nearest(saved, sp.Indoor, sp.X, sp.Y, sp.Z, R.SpotSplit * 1.5, sp);
            if (near != null)
                _u.Report.Add(new ReportItem("mobspot-split", sp.Id, $"new spawn spot {MobSpots.Dist(near.X, near.Y, sp.X, sp.Y):0.0} m from {near.Id} (a split, or a new spawn point next to it)"));
        }
    }

    private void Save(MobSpotState sp)
    {
        _u.SpotsSaved++;
        sp.Visits = Visits(sp);
        var ps = new (string, object?)[]
        {
            ("$i", sp.Row), ("$s", sp.Id), ("$lb", Hex(sp.Landblock)), ("$in", sp.Indoor ? 1 : 0), ("$x", sp.X), ("$y", sp.Y), ("$z", sp.Z),
            ("$n", sp.Total), ("$v", sp.Visits), ("$st", sp.ToState()),
        };
        if (sp.Row == 0)
            sp.Row = (long)Scalar("INSERT INTO mob_spot(stable_id, landblock, indoor, x, y, z, sightings, visits, state) VALUES($s,$lb,$in,$x,$y,$z,$n,$v,$st) RETURNING id", ps[1..])!;
        else
            Exec("UPDATE mob_spot SET x=$x, y=$y, z=$z, sightings=$n, visits=$v, state=$st WHERE id=$i", ps);
        foreach (var old in sp.MergedRows)
            Exec("UPDATE mob_sighting SET spot_id=$i WHERE spot_id=$o", ("$i", sp.Row), ("$o", old));
        foreach (var (row, _) in sp.Joined)
            Exec("UPDATE mob_sighting SET spot_id=$i WHERE id=$r", ("$i", sp.Row), ("$r", row));
        MobSpots.TryParseId(sp.Id, out _, out var idNumber);
        SaveAnchor(new MobAnchor(sp.Id, sp.Landblock, idNumber, sp.Indoor, sp.X, sp.Y, sp.Z));
        sp.Changed = false;
        sp.Joined.Clear();
        sp.MergedRows.Clear();
    }

    // -------------------------------------------------------------------------------------------- visits (§4.5)

    /// <summary>The squares and cells some file's player was in for the first time.</summary>
    private sealed class NewlyVisited
    {
        public HashSet<(int X, int Y)> Squares { get; } = new();
        public Dictionary<int, HashSet<int>> Cells { get; } = new();
        public bool All { get; set; }
    }

    private NewlyVisited CountVisits()
    {
        var found = new NewlyVisited();
        if (Scalar("SELECT value FROM meta WHERE key='mob_recount'") is "1")
        {
            found.All = true;
            Exec("DELETE FROM meta WHERE key='mob_recount'");
        }

        var visits = new List<(long File, bool Indoor, int Lb, string? Cells, string? Grid)>();
        Read("SELECT file_id, indoor, lb, cells, grid FROM visit WHERE counted=0", r =>
        {
            if (int.TryParse(r.GetString(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var lb))
                visits.Add((r.GetInt64(0), r.GetInt64(1) != 0, lb, r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4)));
        });
        if (visits.Count == 0) return found;

        // Only a recorder that records monsters can miss one.
        var records = new Dictionary<long, bool>();
        foreach (var v in visits)
        {
            if (!records.TryGetValue(v.File, out var mobs))
            {
                mobs = false;
                Read($"SELECT DISTINCT recorder FROM session WHERE recorder IS NOT NULL AND file_id={v.File}", r => mobs |= MobSpots.RecordsMobs(r.GetString(0)));
                records[v.File] = mobs;
            }

            if (!mobs) continue;
            foreach (var (a, b) in Places(v.Indoor, v.Lb, v.Cells, v.Grid))
            {
                if (Exec("INSERT OR IGNORE INTO mob_visited(indoor, a, b, file_id) VALUES($i,$a,$b,$f)", ("$i", v.Indoor ? 1 : 0), ("$a", a), ("$b", b), ("$f", v.File)) == 0)
                    continue;
                if (!v.Indoor) found.Squares.Add((a, b));
                else if (found.Cells.TryGetValue(a, out var cells)) cells.Add(b);
                else found.Cells[a] = new HashSet<int> { b };
            }
        }

        Exec("UPDATE visit SET counted=1 WHERE counted=0");
        return found;
    }

    private static List<(int A, int B)> Places(bool indoor, int lb, string? cells, string? grid)
    {
        var places = new List<(int, int)>();
        try
        {
            if (indoor && cells != null)
            {
                using var doc = JsonDocument.Parse(cells);
                foreach (var e in doc.RootElement.EnumerateArray())
                    if (uint.TryParse(e.GetString(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var cell))
                        places.Add((lb, (int)(cell & 0xFFFF)));
            }
            else if (!indoor && grid != null)
            {
                using var doc = JsonDocument.Parse(grid);
                foreach (var e in doc.RootElement.EnumerateArray())
                    places.Add(((lb >> 8) * 8 + e[0].GetInt32(), (lb & 0xFF) * 8 + e[1].GetInt32()));
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or IndexOutOfRangeException)
        {
            places.Clear();
        }

        return places;
    }

    /// <summary>Takes the visit count again of the saved spots near a newly visited place.</summary>
    private void RecountVisits(NewlyVisited found)
    {
        var landblocks = new SortedSet<string>(StringComparer.Ordinal);
        if (found.All)
        {
            Read("SELECT DISTINCT landblock FROM mob_spot", r => landblocks.Add(r.GetString(0)));
        }
        else
        {
            foreach (var lb in found.Cells.Keys) landblocks.Add(Hex((ushort)lb));
            foreach (var (sx, sy) in found.Squares)
            {
                double x = (sx + 0.5) * R.GridSquareMeters, y = (sy + 0.5) * R.GridSquareMeters;
                for (var bx = Block(x - R.SpotVisitMeters); bx <= Block(x + R.SpotVisitMeters); bx++)
                for (var by = Block(y - R.SpotVisitMeters); by <= Block(y + R.SpotVisitMeters); by++)
                    landblocks.Add(Hex((ushort)((bx << 8) | by)));
            }
        }

        foreach (var hex in landblocks)
        {
            foreach (var sp in LoadPlaces(hex))
            {
                if (!found.All && !Near(sp, found)) continue;
                _u.VisitsRecounted++;
                var n = Visits(sp);
                if (n == sp.Visits) continue;
                Exec("UPDATE mob_spot SET visits=$v WHERE id=$i", ("$v", n), ("$i", sp.Row));
                MarkDirty(hex);
            }
        }

        static int Block(double meters) => Math.Clamp((int)Math.Floor(meters / 192), 0, 255);
    }

    /// <summary>The spots of a landblock with just what a visit count needs: outdoors the position is enough.</summary>
    private List<MobSpotState> LoadPlaces(string hex)
    {
        var list = new List<MobSpotState>();
        Read($"SELECT id, indoor, x, y, visits, CASE WHEN indoor THEN state END FROM mob_spot WHERE landblock='{hex}'", r =>
        {
            var sp = r.IsDBNull(5) ? new MobSpotState() : MobSpotState.FromState(r.GetString(5));
            sp.Row = r.GetInt64(0);
            sp.Landblock = ushort.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            sp.Indoor = r.GetInt64(1) != 0;
            sp.X = r.GetDouble(2);
            sp.Y = r.GetDouble(3);
            sp.Visits = (int)r.GetInt64(4);
            list.Add(sp);
        });
        return list;
    }

    private static (double X, double Y) Global(MobSpotState sp) => ((sp.Landblock >> 8) * 192.0 + sp.X, (sp.Landblock & 0xFF) * 192.0 + sp.Y);

    private static bool InReach(int sx, int sy, double gx, double gy) =>
        MobSpots.Dist((sx + 0.5) * R.GridSquareMeters, (sy + 0.5) * R.GridSquareMeters, gx, gy) <= R.SpotVisitMeters;

    private static bool Near(MobSpotState sp, NewlyVisited found)
    {
        if (sp.Indoor)
            return found.Cells.TryGetValue(sp.Landblock, out var cells) && CellRanges(sp).Any(c => cells.Any(v => v >= c.Lo && v <= c.Hi));
        var (gx, gy) = Global(sp);
        var (x0, x1, y0, y1) = SquareRange(gx, gy);
        for (var sx = x0; sx <= x1; sx++)
        for (var sy = y0; sy <= y1; sy++)
            if (found.Squares.Contains((sx, sy)) && InReach(sx, sy, gx, gy))
                return true;
        return false;
    }

    private static (int X0, int X1, int Y0, int Y1) SquareRange(double gx, double gy)
    {
        const double r = R.SpotVisitMeters, g = R.GridSquareMeters;
        return ((int)Math.Floor((gx - r) / g), (int)Math.Floor((gx + r) / g), (int)Math.Floor((gy - r) / g), (int)Math.Floor((gy + r) / g));
    }

    private static IEnumerable<(int Lo, int Hi)> CellRanges(MobSpotState sp) =>
        sp.Cells.Keys.Append(sp.Cell).Select(c => (int)(c & 0xFFFF)).Distinct().Select(c => (c - R.AbsentIndoorCellDistance, c + R.AbsentIndoorCellDistance));

    /// <summary>Distinct spool files (sessions) whose player came near a spot.</summary>
    private int Visits(MobSpotState sp)
    {
        var files = new HashSet<long>();
        if (sp.Indoor)
        {
            foreach (var (lo, hi) in CellRanges(sp))
                Read($"SELECT file_id FROM mob_visited WHERE indoor=1 AND a={(int)sp.Landblock} AND b BETWEEN {lo} AND {hi}", r => files.Add(r.GetInt64(0)));
            return files.Count;
        }

        var (gx, gy) = Global(sp);
        var (x0, x1, y0, y1) = SquareRange(gx, gy);
        for (var sx = x0; sx <= x1; sx++)
        {
            var x = sx;
            Read($"SELECT b, file_id FROM mob_visited WHERE indoor=0 AND a={x} AND b BETWEEN {y0} AND {y1}", r =>
            {
                if (InReach(x, (int)r.GetInt64(0), gx, gy)) files.Add(r.GetInt64(1));
            });
        }

        return files.Count;
    }

    // -------------------------------------------------------------------------------------------- database

    public static string Hex(ushort landblock) => landblock.ToString("X4", CultureInfo.InvariantCulture);

    private void MarkDirty(string hex) => Exec("INSERT OR IGNORE INTO mob_dirty(landblock) VALUES($lb)", ("$lb", hex));

    /// <summary>Prepared statements by text: a pass runs a few of them thousands of times.</summary>
    private readonly Dictionary<string, SqliteCommand> _commands = new(StringComparer.Ordinal);

    private SqliteCommand Command(string sql, (string Name, object? Value)[] ps)
    {
        if (ps.Length == 0 || !_commands.TryGetValue(sql, out var c))
        {
            c = _db.CreateCommand();
            c.CommandText = sql;
            foreach (var (n, v) in ps) c.Parameters.AddWithValue(n, v ?? DBNull.Value);
            if (ps.Length > 0) _commands[sql] = c;
        }
        else
        {
            foreach (var (n, v) in ps) c.Parameters[n].Value = v ?? DBNull.Value;
        }

        c.Transaction = _tx;
        return c;
    }

    private int Exec(string sql, params (string, object?)[] ps)
    {
        var c = Command(sql, ps);
        try { return c.ExecuteNonQuery(); }
        finally { if (ps.Length == 0) c.Dispose(); }
    }

    private object? Scalar(string sql, params (string, object?)[] ps)
    {
        var c = Command(sql, ps);
        try { return c.ExecuteScalar() is { } v and not DBNull ? v : null; }
        finally { if (ps.Length == 0) c.Dispose(); }
    }

    private void Read(string sql, Action<SqliteDataReader> row)
    {
        using var c = _db.CreateCommand();
        c.Transaction = _tx;
        c.CommandText = sql;
        using var r = c.ExecuteReader();
        while (r.Read()) row(r);
    }
}
