#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using RedoxExtensions.Nav;
using RedoxExtensions.Observer;
using RedoxExtensions.Observer.Analysis;

namespace RedoxExtensions.Tests.Observer.Analysis;

/// <summary>The incremental spot store against the batch grouping it replaced, and what can go wrong between passes.</summary>
[TestFixture]
public class MobSpotStoreTests
{
    private static readonly DateTime T0 = new(2026, 12, 10, 18, 0, 0, DateTimeKind.Utc);

    private static MobSighting S(int i, string name, uint cell, double x, double y, double z = 40, bool? still = true, string file = "2026-12-10.1.jsonl", string source = "spool")
    {
        var t = T0.AddSeconds(i * 7);
        return new MobSighting(file, t.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture), t, 1000 + i, name.Length, name, "Drudge", 20 + i % 5,
            new CellPos(cell, Math.Round(x, 2), Math.Round(y, 2), z), i % 16, still, source);
    }

    /// <summary>Spawn points at least 12 m apart, sightings within 1.2 m: no borderline cases, so every way of grouping must agree.</summary>
    private static List<MobSighting> Clear(int seed, int points, int perPoint)
    {
        var rnd = new Random(seed);
        var list = new List<MobSighting>();
        var names = new[] { "Drudge", "Grievver", "Rabbit", "Olthoi" };
        for (var i = 0; i < points * perPoint; i++)
        {
            var p = rnd.Next(points);
            var indoor = p % 4 == 3;
            var cell = indoor ? 0x01A30100u + (uint)p : (p % 2 == 0 ? 0xA9B40022u : 0xA9B50022u);
            var name = p % 3 == 0 && rnd.Next(5) == 0 ? "Olthoi" : names[p % 3];
            list.Add(S(i, name, cell, 6 + p % 12 * 14 + rnd.NextDouble() * 1.2, 6 + p / 12 * 14 + rnd.NextDouble() * 1.2, 40,
                rnd.Next(4) switch { 0 => false, 1 => null, _ => true }, $"2026-12-10.{rnd.Next(1, 5)}.jsonl"));
        }

        return list;
    }

    private static string Text(MobSpotState s, bool id = true)
    {
        var j = MobSpots.SpotJson(s);
        if (!id) j.Remove("id");
        return j.ToJsonString();
    }

    [TestCase(1, 60, 6)]
    [TestCase(2, 24, 40)]
    public void ManySmallPassesAgreeWithTheBatchGrouping(int seed, int points, int perPoint)
    {
        var all = Clear(seed, points, perPoint);
        using var db = new MobDb();
        var rnd = new Random(seed);
        for (var i = 0; i < all.Count;)
        {
            var n = rnd.Next(1, 40);
            db.Add(all.Skip(i).Take(n));
            db.Update();
            i += n;
        }

        var batch = MobSpotsBatch.Analyse(all, new List<VisitInfo>(), new HashSet<string>()).Spots
            .OrderBy(b => b.Landblock).ThenBy(b => b.Indoor).ThenBy(b => b.X).ThenBy(b => b.Y).ToList();
        var mine = db.Spots.OrderBy(b => b.Landblock).ThenBy(b => b.Indoor).ThenBy(b => b.X).ThenBy(b => b.Y).ToList();
        Assert.That(mine, Has.Count.EqualTo(batch.Count));
        for (var i = 0; i < mine.Count; i++)
        {
            var (m, b) = (mine[i], batch[i]);
            Assert.That(m.Total, Is.EqualTo(b.Sightings.Count));
            Assert.That(m.Names.ToDictionary(n => n.Key, n => n.Value.Count), Is.EquivalentTo(b.Sightings.GroupBy(s => s.Name).ToDictionary(g => g.Key, g => g.Count())));
            Assert.That((m.Kind, m.Quality, m.Cell), Is.EqualTo((b.Kind, b.Quality, b.Cell)));
            Assert.That(MobSpots.Dist(m.X, m.Y, b.X, b.Y), Is.LessThan(0.5));
            Assert.That(m.First, Is.EqualTo(b.First));
        }
    }

    [Test]
    public void TheOrderAndSizeOfPassesDoesNotMatterForClearSpots()
    {
        var all = Clear(3, 40, 100);
        using var one = new MobDb();
        one.Add(all);
        one.Update();
        using var many = new MobDb();
        foreach (var file in all.GroupBy(s => s.File).OrderByDescending(g => g.Key)) // one client's spool after the other: late data
        {
            many.Add(file);
            many.Update();
        }

        Assert.That(many.Spots.Select(s => Text(s, false)).Order(), Is.EqualTo(one.Spots.Select(s => Text(s, false)).Order()));
    }

    [Test]
    public void BorderlineDataKeepsEverySightingInExactlyOneSpot()
    {
        // Overlapping scatter over 60 x 60 m: spots merge and split all the time.
        var rnd = new Random(5);
        using var db = new MobDb();
        var n = 0;
        for (var pass = 0; pass < 30; pass++)
        {
            db.Add(Enumerable.Range(0, 100).Select(_ => S(n++, "Drudge", 0xA9B40022, rnd.NextDouble() * 60, rnd.NextDouble() * 60)));
            db.Update();
            Assert.That(db.Spots.Sum(s => s.Total), Is.EqualTo(n));
        }

        Assert.That(db.Count("SELECT COUNT(*) FROM mob_sighting m LEFT JOIN mob_spot s ON s.id = m.spot_id WHERE s.id IS NULL"), Is.Zero);
        Assert.That(db.Count("SELECT COUNT(*) FROM mob_spot s WHERE s.sightings <> (SELECT COUNT(*) FROM mob_sighting m WHERE m.spot_id = s.id)"), Is.Zero);
        var spots = db.Spots;
        Assert.That(spots.Select(s => s.Id), Is.Unique);
        var batch = MobSpotsBatch.Analyse(Read(db), new List<VisitInfo>(), new HashSet<string>()).Spots.Count;
        Assert.That(spots.Count, Is.InRange(batch * 0.7, batch * 1.3));
    }

    private static List<MobSighting> Read(MobDb db) => db.Spots.SelectMany(s => MobSpotStore.SightingsOf(db.Db, s)).ToList();

    [Test]
    public void SpotsThatDriftTogetherMergeAndKeepTheOlderId()
    {
        using var db = new MobDb();
        db.Add(new[] { S(0, "Drudge", 0xA9B40022, 20, 20), S(1, "Rabbit", 0xA9B40022, 24.5, 20) });
        db.Update();
        Assert.That(db.Spots, Has.Count.EqualTo(2));
        db.Add(Enumerable.Range(2, 6).Select(i => S(i, "Rabbit", 0xA9B40022, 22.3, 20)));
        var u = db.Update();
        var spot = db.Spots.Single();
        Assert.That(spot.Id, Is.EqualTo("obs-mobspot-a9b4-1"));
        Assert.That(spot.Total, Is.EqualTo(8));
        Assert.That(u.Report.Select(r => r.Code), Does.Contain("mobspot-merged"));
        Assert.That(MobSpotStore.SightingsOf(db.Db, spot), Has.Count.EqualTo(8));
        db.Add(new[] { S(20, "Olthoi", 0xA9B40022, 100, 100) });
        db.Update();
        Assert.That(db.Spots.Select(s => s.Id), Does.Contain("obs-mobspot-a9b4-3"), "a merged id is not given out again elsewhere");
    }

    [Test]
    public void ASpotThatIsTwoGroupsSplitsWithExactCounts()
    {
        using var db = new MobDb();
        // A chain of positions walks the median along, so both ends join one spot; then the middle is outnumbered.
        db.Add(Enumerable.Range(0, 5).Select(i => S(i, "Drudge", 0xA9B40022, 20, 20)));
        db.Update();
        db.Add(Enumerable.Range(5, 7).Select(i => S(i, "Rabbit", 0xA9B40022, 20 + 3.9, 20)));
        db.Update();
        var state = MobSpotStore.LoadSpots(db.Db).Single();
        Assert.That(state.Total, Is.EqualTo(12));
        db.Add(Enumerable.Range(12, 9).Select(i => S(i, "Olthoi", 0xA9B40022, 23.9 + 3.9, 20)));
        db.Update();
        db.Add(Enumerable.Range(21, 30).Select(i => S(i, "Olthoi", 0xA9B40022, 27.8 + 3.9, 20)));
        db.Update();
        var spots = db.Spots;
        Assert.That(spots.Count, Is.GreaterThanOrEqualTo(2));
        Assert.That(spots.Sum(s => s.Total), Is.EqualTo(51));
        foreach (var s in spots)
            Assert.That(MobSpotStore.SightingsOf(db.Db, s).GroupBy(x => x.Name).ToDictionary(g => g.Key, g => g.Count()),
                Is.EquivalentTo(s.Names.ToDictionary(n => n.Key, n => n.Value.Count)));
    }

    [Test]
    public void SavedStateReadsBackTheSame()
    {
        using var db = new MobDb();
        db.Add(Clear(9, 20, 100));
        db.Update();
        foreach (var s in db.Spots)
        {
            Assert.That(s.Sample, Has.Count.LessThanOrEqualTo(MobSpotState.SampleSize));
            Assert.That(MobSpotState.FromState(s.ToState()).ToState(), Is.EqualTo(s.ToState()));
        }
    }

    [Test]
    public void AFailedPassLeavesEverythingForTheNext()
    {
        using var db = new MobDb();
        db.Add(Clear(4, 10, 5));
        db.Update();
        db.Add(new[] { S(900, "Newcomer", 0xA9B40022, 6, 6) });
        var before = db.Spots.Select(s => Text(s)).ToList();
        Assert.Throws<InvalidOperationException>(() => db.Update(n => n == "Rabbit" ? throw new InvalidOperationException() : false));
        Assert.That(db.Spots.Select(s => Text(s)), Is.EqualTo(before));
        db.Update();
        Assert.That(db.Spots.Sum(s => s.Total), Is.EqualTo(51));
    }

    [Test]
    public void ARestartedSpoolFileTakesItsSightingsAndVisitsBack()
    {
        using var sb = new ObserverSandbox();
        using var db = sb.OpenDb();
        string Mob(int id, double x) => $"{{\"v\":2,\"type\":\"mob\",\"t\":\"2026-12-10T18:00:{id:00}.000Z\",\"id\":{id},\"name\":\"Drudge\",\"at\":{{\"cell\":\"A9B40022\",\"x\":{x.ToString(CultureInfo.InvariantCulture)},\"y\":30,\"z\":40}},\"still\":true}}";
        string Start(int pid) => $"{{\"v\":1,\"type\":\"session\",\"t\":\"2026-12-10T18:00:00.000Z\",\"event\":\"start\",\"recorder\":\"1.1.0\",\"pid\":{pid},\"server\":\"Test\"}}";
        const string visit = "{\"v\":1,\"type\":\"visit\",\"t\":\"2026-12-10T18:00:01.000Z\",\"lb\":\"A9B4\",\"indoor\":false,\"enter\":\"2026-12-10T18:00:00.000Z\",\"leave\":null,\"cells\":[],\"grid\":[[4,1]]}";
        Spool.Write(sb.SpoolFile("2026-12-10.1.jsonl"), Start(1), visit, Mob(1, 100), Mob(2, 100), Mob(3, 20));
        Spool.Write(sb.SpoolFile("2026-12-10.2.jsonl"), Start(2), visit, Mob(4, 100));
        var ingestor = new Ingestor(db, sb.Spool);
        ingestor.IngestAll(false);
        var store = new MobSpotStore(db);
        store.Update();
        var at100 = MobSpotStore.LoadSpots(db).Single(s => s.X > 50);
        Assert.That((at100.Total, at100.Visits), Is.EqualTo((3, 2)));

        // Its size and first line change: the file started over, without a visit.
        Spool.Write(sb.SpoolFile("2026-12-10.1.jsonl"), Start(9), Mob(5, 100));
        ingestor.IngestAll(false);
        store.Update();
        var spot = MobSpotStore.LoadSpots(db).Single();
        Assert.That((spot.Id, spot.Total, spot.Visits), Is.EqualTo((at100.Id, 2, 1)));
    }

    [Test]
    public void VisitCountsAgreeWithTheBatchCount()
    {
        var rnd = new Random(11);
        using var db = new MobDb();
        var all = Clear(6, 48, 5);
        var visits = new List<VisitInfo>();
        for (var pass = 0; pass < 12; pass++)
        {
            db.Add(all.Skip(pass * 20).Take(20));
            var file = $"2026-12-10.{pass % 6}.jsonl";
            var indoor = pass % 3 == 0;
            var enter = T0.AddMinutes(pass);
            var lb = indoor ? (ushort)0x01A3 : (ushort)(pass % 2 == 0 ? 0xA9B4 : 0xA9B5);
            var cells = Enumerable.Range(0, 3).Select(_ => ((uint)lb << 16) | (uint)(0x100 + rnd.Next(60))).ToList();
            var grid = Enumerable.Range(0, 3).Select(_ => (rnd.Next(8), rnd.Next(8))).ToList();
            var places = indoor ? "[" + string.Join(",", cells.Select(c => $"\"{c:X8}\"")) + "]" : "[" + string.Join(",", grid.Select(g => $"[{g.Item1},{g.Item2}]")) + "]";
            var recorder = file.Contains(".5.") ? "1.0.0" : "1.1.0";
            db.Visit(file, lb.ToString("X4"), indoor, places, enter.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"), recorder);
            visits.Add(new VisitInfo(file, lb, indoor, enter.ToString("O"), enter, indoor ? cells : new List<uint>(), indoor ? new List<(int, int)>() : grid));
            db.Update();
        }

        var files = Enumerable.Range(0, 5).Select(i => $"2026-12-10.{i}.jsonl").ToHashSet();
        // The recorder version is per file, and file 5 was made by the sightings first with a recording version.
        if (db.Count("SELECT COUNT(*) FROM session s JOIN spool_progress p ON p.id=s.file_id WHERE p.name LIKE '%.5.%' AND recorder='1.1.0'") > 0) files.Add("2026-12-10.5.jsonl");
        var batch = MobSpotsBatch.Analyse(all, visits, files).Spots;
        foreach (var m in db.Spots)
        {
            var b = batch.Where(b => b.Landblock == m.Landblock && b.Indoor == m.Indoor).MinBy(b => MobSpots.Dist(b.X, b.Y, m.X, m.Y))!;
            Assert.That(m.Visits, Is.EqualTo(b.Visits), m.Id);
        }

        Assert.That(db.Spots.Max(s => s.Visits), Is.GreaterThan(1));
    }

    [Test]
    public void AVersion2DatabaseIsChangedInPlaceAndKeepsItsHistoryAndIds()
    {
        var path = Path.Combine(Path.GetTempPath(), "obs-v2-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            using (var old = new SqliteConnection(ObserverDb.ConnectionString(path, false)))
            {
                old.Open();
                ObserverDb.Exec(old, """
                    CREATE TABLE spool_progress(id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL UNIQUE, first_line_hash TEXT NOT NULL, byte_offset INTEGER NOT NULL,
                      archived INTEGER NOT NULL DEFAULT 0, lines INTEGER NOT NULL DEFAULT 0, skipped_unknown INTEGER NOT NULL DEFAULT 0, skipped_malformed INTEGER NOT NULL DEFAULT 0, updated TEXT);
                    CREATE TABLE session(id INTEGER PRIMARY KEY, file_id INTEGER NOT NULL, pid INTEGER, t TEXT NOT NULL, event TEXT, recorder TEXT, server TEXT);
                    CREATE TABLE visit(id INTEGER PRIMARY KEY, file_id INTEGER NOT NULL, pid INTEGER, lb TEXT NOT NULL, indoor INTEGER NOT NULL, enter TEXT NOT NULL, leave TEXT, t TEXT NOT NULL,
                      cells TEXT, grid TEXT, UNIQUE(file_id, lb, enter));
                    CREATE TABLE mob_sighting(id INTEGER PRIMARY KEY, file_id INTEGER NOT NULL, t TEXT NOT NULL, obj_id INTEGER NOT NULL, wcid INTEGER, name TEXT NOT NULL, species TEXT, level INTEGER,
                      cell TEXT NOT NULL, x REAL NOT NULL, y REAL NOT NULL, z REAL NOT NULL, heading REAL, game_hour REAL, still INTEGER, source TEXT NOT NULL);
                    CREATE TABLE mob_spot(id INTEGER PRIMARY KEY, stable_id TEXT NOT NULL);
                    CREATE TABLE mob_spot_name(spot_id INTEGER NOT NULL, name TEXT NOT NULL);
                    CREATE TABLE mob_spot_hours(spot_id INTEGER NOT NULL);
                    CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT);
                    INSERT INTO spool_progress(id, name, first_line_hash, byte_offset, archived) VALUES(1, '2026-12-01.1.jsonl', 'h', 500, 1);
                    INSERT INTO session(file_id, t, recorder) VALUES(1, '2026-12-01T00:00:00Z', '1.1.0');
                    INSERT INTO visit(file_id, lb, indoor, enter, t, cells, grid) VALUES(1, 'A9B4', 0, '2026-12-01T00:00:00Z', '2026-12-01T00:00:00Z', '[]', '[[0,0]]');
                    INSERT INTO mob_sighting(file_id, t, obj_id, name, cell, x, y, z, still, source) VALUES(1, '2026-12-01T00:00:05.000Z', 7, 'Drudge', 'A9B40001', 10, 10, 40, 1, 'spool');
                    PRAGMA user_version=2;
                    """);
            }

            using var db = ObserverDb.OpenWrite(path, out var rebuilt);
            Assert.That(rebuilt, Is.False);
            Assert.That(ObserverDb.UserVersion(db), Is.EqualTo(ObserverDb.SchemaVersion));
            Assert.That(Ingestor.HasPendingMobWork(db), Is.True);
            new MobSpotStore(db).Update(anchors: () => new[] { new MobAnchor("obs-mobspot-a9b4-12", 0xA9B4, 12, false, 11, 10, 40) });
            var spot = MobSpotStore.LoadSpots(db).Single();
            Assert.That((spot.Id, spot.Total, spot.Visits), Is.EqualTo(("obs-mobspot-a9b4-12", 1, 1)));
        }
        finally
        {
            foreach (var s in new[] { "", "-wal", "-shm" }) File.Delete(path + s);
        }
    }
}
