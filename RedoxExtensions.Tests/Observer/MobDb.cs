#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using RedoxExtensions.Observer;
using RedoxExtensions.Observer.Analysis;

namespace RedoxExtensions.Tests.Observer;

/// <summary>A database with sightings put in directly, for tests of the spot store alone.</summary>
internal sealed class MobDb : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "obs-mob-" + Guid.NewGuid().ToString("N") + ".db");
    private readonly Dictionary<string, long> _files = new();

    public SqliteConnection Db { get; }

    public MobDb() => Db = ObserverDb.OpenWrite(_path, out _);

    public long File(string name, string? recorder = "1.1.0")
    {
        if (_files.TryGetValue(name, out var id)) return id;
        id = (long)ObserverDb.Scalar(Db, $"INSERT INTO spool_progress(name, first_line_hash, byte_offset) VALUES('{name}','h',1) RETURNING id")!;
        if (recorder != null) ObserverDb.Exec(Db, $"INSERT INTO session(file_id, t, recorder) VALUES({id},'2026-12-10T00:00:00.000Z','{recorder}')");
        return _files[name] = id;
    }

    public void Add(IEnumerable<MobSighting> sightings)
    {
        var list = sightings.ToList();
        foreach (var f in list.Select(s => s.File).Distinct()) File(f);
        using var tx = Db.BeginTransaction();
        using var c = Db.CreateCommand();
        c.Transaction = tx;
        c.CommandText = "INSERT INTO mob_sighting(file_id, t, obj_id, wcid, name, species, level, cell, x, y, z, game_hour, still, source) " +
                        "VALUES($f,$t,$o,$w,$n,$sp,$l,$c,$x,$y,$z,$h,$st,$src)";
        foreach (var p in new[] { "$f", "$t", "$o", "$w", "$n", "$sp", "$l", "$c", "$x", "$y", "$z", "$h", "$st", "$src" }) c.Parameters.AddWithValue(p, 0);
        foreach (var s in list)
        {
            void P(string n, object? v) => c.Parameters[n].Value = v ?? DBNull.Value;
            P("$f", _files[s.File]); P("$t", s.T); P("$o", s.ObjId); P("$w", s.Wcid); P("$n", s.Name); P("$sp", s.Species); P("$l", s.Level);
            P("$c", s.At.Landcell.ToString("X8", CultureInfo.InvariantCulture)); P("$x", s.At.X); P("$y", s.At.Y); P("$z", s.At.Z);
            P("$h", s.GameHour); P("$st", s.Still switch { true => 1, false => 0, _ => null }); P("$src", s.Source);
            c.ExecuteNonQuery();
        }

        tx.Commit();
    }

    public void Visit(string file, string lb, bool indoor, string places, string enter = "2026-12-10T18:00:00.000Z", string? recorder = "1.1.0") =>
        ObserverDb.Exec(Db, $"INSERT INTO visit(file_id, lb, indoor, enter, t, cells, grid) VALUES({File(file, recorder)},'{lb}',{(indoor ? 1 : 0)},'{enter}','{enter}'," +
                            $"'{(indoor ? places : "[]")}','{(indoor ? "[]" : places)}') ON CONFLICT(file_id, lb, enter) DO UPDATE SET cells=excluded.cells, grid=excluded.grid, counted=0");

    public MobUpdate Update(Func<string, bool>? ignore = null, IReadOnlyList<MobAnchor>? anchors = null) =>
        new MobSpotStore(Db).Update(ignore, anchors == null ? null : () => anchors);

    public List<MobSpotState> Spots => MobSpotStore.LoadSpots(Db).OrderBy(s => s.Id, StringComparer.Ordinal).ToList();

    public long Count(string sql) => (long)ObserverDb.Scalar(Db, sql)!;

    public void Dispose()
    {
        Db.Dispose();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            try { System.IO.File.Delete(_path + suffix); } catch (IOException) { }
    }
}
