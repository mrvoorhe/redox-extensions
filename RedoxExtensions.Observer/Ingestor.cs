using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace RedoxExtensions.Observer;

public sealed record SpoolFile(string Key, string Path, bool Gz);

public sealed class IngestResult
{
    /// <summary>Records inserted or merged this pass.</summary>
    public long Records { get; set; }
    /// <summary>Of those, monster sightings and visits.</summary>
    public long MobRecords { get; set; }
    public long VisitRecords { get; set; }
    /// <summary>Files opened to look for new lines (the rest had not changed).</summary>
    public int FilesOpened { get; set; }
    public long SkippedUnknown { get; set; }
    public long SkippedMalformed { get; set; }
    public int FilesTouched { get; set; }
    /// <summary>Files that could not be read this pass (locked, IO error).  They are retried next pass.</summary>
    public int Failed { get; set; }
    public List<string> Errors { get; } = new();
}

/// <summary>Reads spool files into the database.  Per file it remembers a byte offset and the SHA-256 of the first
/// line; only complete lines (ending in \n) are read, and the offset advances in the same transaction as the rows.</summary>
public sealed class Ingestor
{
    private const int FirstLineChunk = 16 * 1024;

    private readonly SqliteConnection _db;
    private readonly string _spoolDir;

    /// <summary>A file fully read at this size and write time needs no opening.</summary>
    private readonly Dictionary<string, (long Length, DateTime Written)> _read = new(StringComparer.Ordinal);
    private int _passes;

    /// <summary>Every this many passes all files are opened anyway, in case the file system reported a stale size.</summary>
    public const int FullCheckEvery = 100;

    /// <summary>Test hook: runs just before each file's transaction commits (throw to simulate a crash).</summary>
    public Action? FaultBeforeCommit { get; set; }

    public Ingestor(SqliteConnection db, string spoolDir)
    {
        _db = db;
        _spoolDir = spoolDir;
    }

    public static string ArchiveDir(string spoolDir) => System.IO.Path.Combine(spoolDir, "archive");

    /// <summary>Spool files sorted by name.  A live file wins over an archived copy of the same name.</summary>
    public static List<SpoolFile> Enumerate(string spoolDir, bool includeArchive)
    {
        var files = new Dictionary<string, SpoolFile>(StringComparer.Ordinal);
        if (Directory.Exists(spoolDir))
        {
            foreach (var p in Directory.GetFiles(spoolDir, "*.jsonl"))
                files[System.IO.Path.GetFileName(p)] = new SpoolFile(System.IO.Path.GetFileName(p), p, false);
        }

        var archive = ArchiveDir(spoolDir);
        if (includeArchive && Directory.Exists(archive))
        {
            foreach (var p in Directory.GetFiles(archive, "*.jsonl.gz", SearchOption.AllDirectories))
            {
                var key = System.IO.Path.GetFileName(p)[..^3];
                files.TryAdd(key, new SpoolFile(key, p, true));
            }
        }

        return files.Values.OrderBy(f => f.Key, StringComparer.Ordinal).ToList();
    }

    public IngestResult IngestAll(bool includeArchive)
    {
        var result = new IngestResult();
        var checkAll = _passes++ % FullCheckEvery == 0;
        foreach (var file in Enumerate(_spoolDir, includeArchive))
        {
            try
            {
                if (file.Gz)
                {
                    IngestFile(file, result);
                    continue;
                }

                var info = new FileInfo(file.Path);
                var stamp = (info.Length, info.LastWriteTimeUtc);
                if (!checkAll && _read.TryGetValue(file.Key, out var seen) && seen == stamp) continue;
                result.FilesOpened++;
                _read.Remove(file.Key);
                if (IngestFile(file, result) == stamp.Length) _read[file.Key] = stamp;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or SqliteException)
            {
                result.Failed++;
                result.Errors.Add($"{file.Key}: {e.Message}");
            }
        }

        return result;
    }

    private sealed record Progress(long Id, string Hash, long Offset);

    /// <returns>How far the file has been read, or -1 when that is not known.</returns>
    private long IngestFile(SpoolFile file, IngestResult result)
    {
        byte[] buffer;
        long length;
        string hash;
        long start;
        Progress? progress = GetProgress(file.Key);
        bool reset;

        if (file.Gz)
        {
            using var fs = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var gz = new GZipStream(fs, CompressionMode.Decompress);
            using var ms = new MemoryStream();
            gz.CopyTo(ms);
            var all = ms.ToArray();
            length = all.Length;
            var nl = Array.IndexOf(all, (byte)'\n');
            if (nl < 0) return -1;
            hash = HashLine(all.AsSpan(0, nl));
            reset = progress != null && (progress.Hash != hash || length < progress.Offset);
            start = progress == null || reset ? 0 : progress.Offset;
            buffer = all[(int)start..];
        }
        else
        {
            using var fs = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            length = fs.Length;
            var head = new byte[(int)Math.Min(length, FirstLineChunk)];
            fs.ReadExactly(head);
            var nl = Array.IndexOf(head, (byte)'\n');
            if (nl < 0)
            {
                if (length < FirstLineChunk) return -1; // the first line is not complete yet
                nl = head.Length;
            }

            hash = HashLine(head.AsSpan(0, nl));
            reset = progress != null && (progress.Hash != hash || length < progress.Offset);
            start = progress == null || reset ? 0 : progress.Offset;
            if (length <= start) return start;
            fs.Seek(start, SeekOrigin.Begin);
            buffer = new byte[length - start];
            var read = 0;
            while (read < buffer.Length)
            {
                var n = fs.Read(buffer, read, buffer.Length - read);
                if (n == 0) break;
                read += n;
            }

            if (read < buffer.Length) Array.Resize(ref buffer, read);
        }

        if (!reset && progress != null && length <= progress.Offset) return progress.Offset;

        var lastNl = Array.LastIndexOf(buffer, (byte)'\n');
        if (lastNl < 0) return -1; // only a partial line: do not advance

        var pid = PidFromName(file.Key);
        using var tx = _db.BeginTransaction();
        long fileId;
        long lines = 0, unknown = 0, malformed = 0;
        if (progress == null)
        {
            fileId = Insert(tx, "INSERT INTO spool_progress(name, first_line_hash, byte_offset, archived) VALUES($n,$h,0,$a) RETURNING id",
                ("$n", file.Key), ("$h", hash), ("$a", file.Gz ? 1 : 0));
        }
        else
        {
            fileId = progress.Id;
            if (reset)
            {
                MarkMobsForRegrouping(tx, fileId);
                foreach (var table in ObserverDb.FileTables)
                    ObserverDb.Exec(_db, $"DELETE FROM \"{table}\" WHERE file_id={fileId}", tx);
            }
            else
            {
                using var c = _db.CreateCommand();
                c.Transaction = tx;
                c.CommandText = "SELECT lines, skipped_unknown, skipped_malformed FROM spool_progress WHERE id=$i";
                c.Parameters.AddWithValue("$i", fileId);
                using var r = c.ExecuteReader();
                if (r.Read()) { lines = r.GetInt64(0); unknown = r.GetInt64(1); malformed = r.GetInt64(2); }
            }
        }

        var writer = new RecordWriter(_db, tx, fileId, pid);
        var pos = 0;
        long batchUnknown = 0, batchMalformed = 0, batchRecords = 0;
        while (pos <= lastNl)
        {
            var end = Array.IndexOf(buffer, (byte)'\n', pos);
            var lineEnd = end > pos && buffer[end - 1] == '\r' ? end - 1 : end;
            var span = buffer.AsMemory(pos, lineEnd - pos);
            pos = end + 1;
            if (span.Length == 0) continue;
            switch (writer.Write(span))
            {
                case LineResult.Ok: batchRecords++; break;
                case LineResult.Unknown: batchUnknown++; break;
                default: batchMalformed++; break;
            }
        }

        using (var u = _db.CreateCommand())
        {
            u.Transaction = tx;
            u.CommandText = "UPDATE spool_progress SET first_line_hash=$h, byte_offset=$o, archived=$a, lines=$l, " +
                            "skipped_unknown=$su, skipped_malformed=$sm, updated=$u WHERE id=$i";
            u.Parameters.AddWithValue("$h", hash);
            u.Parameters.AddWithValue("$o", start + lastNl + 1);
            u.Parameters.AddWithValue("$a", file.Gz ? 1 : 0);
            u.Parameters.AddWithValue("$l", lines + batchRecords);
            u.Parameters.AddWithValue("$su", unknown + batchUnknown);
            u.Parameters.AddWithValue("$sm", malformed + batchMalformed);
            u.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("O"));
            u.Parameters.AddWithValue("$i", fileId);
            u.ExecuteNonQuery();
        }

        using (var m = _db.CreateCommand())
        {
            m.Transaction = tx;
            m.CommandText = "INSERT INTO meta(key, value) VALUES('last_ingest', $v) ON CONFLICT(key) DO UPDATE SET value=$v";
            m.Parameters.AddWithValue("$v", DateTime.UtcNow.ToString("O"));
            m.ExecuteNonQuery();
        }

        FaultBeforeCommit?.Invoke();
        tx.Commit();

        result.Records += batchRecords;
        result.MobRecords += writer.Mobs;
        result.VisitRecords += writer.Visits;
        result.SkippedUnknown += batchUnknown;
        result.SkippedMalformed += batchMalformed;
        result.FilesTouched++;
        return start + lastNl + 1;
    }

    /// <summary>A restarted file takes its sightings and visits with it: the spots of those landblocks are grouped again
    /// from what is left, and every visit count is taken again.</summary>
    private void MarkMobsForRegrouping(SqliteTransaction tx, long fileId)
    {
        ObserverDb.Exec(_db, $"INSERT OR IGNORE INTO mob_regroup(landblock) SELECT DISTINCT upper(substr(cell, 1, 4)) FROM mob_sighting WHERE file_id={fileId}", tx);
        ObserverDb.Exec(_db, "INSERT INTO meta(key, value) VALUES('mob_recount', '1') ON CONFLICT(key) DO UPDATE SET value='1'", tx);
    }

    /// <summary>Sightings or visits not yet worked into the spots, or spots not yet published.</summary>
    public static bool HasPendingMobWork(SqliteConnection db) =>
        ObserverDb.Scalar(db, "SELECT EXISTS(SELECT 1 FROM mob_sighting WHERE spot_id IS NULL) OR EXISTS(SELECT 1 FROM visit WHERE counted=0) " +
                              "OR EXISTS(SELECT 1 FROM mob_regroup) OR EXISTS(SELECT 1 FROM mob_dirty)") is long and not 0;

    private Progress? GetProgress(string key)
    {
        using var c = _db.CreateCommand();
        c.CommandText = "SELECT id, first_line_hash, byte_offset FROM spool_progress WHERE name=$n";
        c.Parameters.AddWithValue("$n", key);
        using var r = c.ExecuteReader();
        return r.Read() ? new Progress(r.GetInt64(0), r.GetString(1), r.GetInt64(2)) : null;
    }

    private long Insert(SqliteTransaction tx, string sql, params (string, object)[] ps)
    {
        using var c = _db.CreateCommand();
        c.Transaction = tx;
        c.CommandText = sql;
        foreach (var (n, v) in ps) c.Parameters.AddWithValue(n, v);
        return (long)c.ExecuteScalar()!;
    }

    private static string HashLine(ReadOnlySpan<byte> line)
    {
        if (line.Length > 0 && line[^1] == '\r') line = line[..^1];
        return Convert.ToHexString(SHA256.HashData(line)).ToLowerInvariant();
    }

    /// <summary>The pid in a name like 2026-12-01.4242.jsonl, or null.</summary>
    public static long? PidFromName(string name)
    {
        var parts = name.Split('.');
        return parts.Length >= 3 && long.TryParse(parts[1], out var pid) ? pid : null;
    }
}

public enum LineResult { Ok, Unknown, Malformed }

/// <summary>Turns one spool line into rows.  Fields are all read before anything is written, so a bad line adds no
/// partial row.</summary>
internal sealed class RecordWriter
{
    private readonly SqliteConnection _db;
    private readonly SqliteTransaction _tx;
    private readonly long _fileId;
    private readonly long? _filePid;

    private string? _recorder;

    public long Mobs { get; private set; }
    public long Visits { get; private set; }

    public RecordWriter(SqliteConnection db, SqliteTransaction tx, long fileId, long? filePid)
    {
        _db = db;
        _tx = tx;
        _fileId = fileId;
        _filePid = filePid;
    }

    public LineResult Write(ReadOnlyMemory<byte> line)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return LineResult.Malformed;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return LineResult.Malformed;
            if (!root.TryGetProperty("v", out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var ver))
                return LineResult.Malformed;
            if (ver is not (1 or 2)) return LineResult.Unknown;
            if (!root.TryGetProperty("type", out var ty) || ty.ValueKind != JsonValueKind.String) return LineResult.Malformed;
            try
            {
                // Version 2 adds the mob record (MonsterRecorder.md §3.2); every other type is still version 1.
                if (ver == 2)
                {
                    if (ty.GetString() != "mob") return LineResult.Unknown;
                    Mob(root);
                    return LineResult.Ok;
                }

                switch (ty.GetString())
                {
                    case "session": Session(root); break;
                    case "sight": Sight(root); break;
                    case "visit": Visit(root); break;
                    case "portal": Portal(root); break;
                    case "use": Use(root); break;
                    case "useItem": UseItem(root); break;
                    case "cast": Cast(root); break;
                    default: return LineResult.Unknown;
                }
            }
            catch (Exception e) when (e is FormatException or InvalidOperationException or KeyNotFoundException or OverflowException)
            {
                return LineResult.Malformed;
            }
        }

        return LineResult.Ok;
    }

    // ---- field helpers (throw FormatException for missing required fields) ----

    private static JsonElement Req(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var p) || p.ValueKind == JsonValueKind.Null)
            throw new FormatException(name);
        return p;
    }

    private static string ReqStr(JsonElement e, string name)
    {
        var p = Req(e, name);
        return p.ValueKind == JsonValueKind.String ? p.GetString()! : throw new FormatException(name);
    }

    private static string? OptStr(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static long ReqLong(JsonElement e, string name) => Req(e, name).GetInt64();

    private static long? OptLong(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt64() : null;

    private static double? OptDouble(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble() : null;

    private readonly record struct Pos(string Cell, double X, double Y, double Z);

    private static Pos ReqPos(JsonElement e, string name) => ParsePos(Req(e, name));

    private static Pos? OptPos(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Object ? ParsePos(p) : null;

    private static Pos ParsePos(JsonElement p) =>
        new(ReqStr(p, "cell"), Req(p, "x").GetDouble(), Req(p, "y").GetDouble(), Req(p, "z").GetDouble());

    private static object V(object? o) => o ?? DBNull.Value;

    private void Run(string sql, params (string, object?)[] ps)
    {
        using var c = _db.CreateCommand();
        c.Transaction = _tx;
        c.CommandText = sql;
        c.Parameters.AddWithValue("$f", _fileId);
        foreach (var (n, v) in ps) c.Parameters.AddWithValue(n, V(v));
        c.ExecuteNonQuery();
    }

    // ---- record types ----

    private void Session(JsonElement r)
    {
        var t = ReqStr(r, "t");
        Run("INSERT INTO session(file_id, pid, t, event, recorder, server) VALUES($f,$pid,$t,$e,$rec,$s)",
            ("$pid", OptLong(r, "pid") ?? _filePid), ("$t", t), ("$e", OptStr(r, "event")),
            ("$rec", OptStr(r, "recorder")), ("$s", OptStr(r, "server")));
        // Only visits by a recorder that records monsters count for spots; look at this file's earlier ones again.
        if (OptStr(r, "recorder") is { } rec && rec != _recorder && Analysis.MobSpots.RecordsMobs(rec))
            Run("UPDATE visit SET counted=0 WHERE file_id=$f AND counted=1");
        _recorder = OptStr(r, "recorder");
    }

    private void Sight(JsonElement r)
    {
        var t = ReqStr(r, "t");
        var id = ReqLong(r, "id");
        var at = ReqPos(r, "at");
        Run("INSERT INTO sighting(file_id, t, obj_id, wcid, name, class, cell, x, y, z, heading) " +
            "VALUES($f,$t,$id,$w,$n,$c,$cell,$x,$y,$z,$h)",
            ("$t", t), ("$id", id), ("$w", OptLong(r, "wcid")), ("$n", OptStr(r, "name")), ("$c", OptStr(r, "class")),
            ("$cell", at.Cell), ("$x", at.X), ("$y", at.Y), ("$z", at.Z), ("$h", OptDouble(r, "heading")));
    }

    private static bool? OptBool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) ? p.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null } : null;

    private void Mob(JsonElement r)
    {
        var t = ReqStr(r, "t");
        var id = ReqLong(r, "id");
        var name = ReqStr(r, "name");
        var at = ReqPos(r, "at");
        var still = OptBool(r, "still");
        Run("INSERT INTO mob_sighting(file_id, t, obj_id, wcid, name, species, level, cell, x, y, z, heading, game_hour, still, source) " +
            "VALUES($f,$t,$id,$w,$n,$sp,$lv,$cell,$x,$y,$z,$h,$gh,$st,$src)",
            ("$t", t), ("$id", id), ("$w", OptLong(r, "wcid")), ("$n", name), ("$sp", OptStr(r, "species")),
            ("$lv", OptLong(r, "level")), ("$cell", at.Cell), ("$x", at.X), ("$y", at.Y), ("$z", at.Z),
            ("$h", OptDouble(r, "heading")), ("$gh", OptDouble(r, "gameHour")),
            ("$st", still.HasValue ? (still.Value ? 1 : 0) : null), ("$src", OptStr(r, "source") ?? "spool"));
        Mobs++;
    }

    private void Visit(JsonElement r)
    {
        var t = ReqStr(r, "t");
        var lb = ReqStr(r, "lb");
        var indoor = Req(r, "indoor").GetBoolean();
        var enter = ReqStr(r, "enter");
        var cells = r.TryGetProperty("cells", out var c) && c.ValueKind == JsonValueKind.Array ? c.GetRawText() : "[]";
        var grid = r.TryGetProperty("grid", out var g) && g.ValueKind == JsonValueKind.Array ? g.GetRawText() : "[]";
        Run("INSERT INTO visit(file_id, pid, lb, indoor, enter, leave, t, cells, grid) VALUES($f,$pid,$lb,$in,$en,$lv,$t,$c,$g) " +
            "ON CONFLICT(file_id, lb, enter) DO UPDATE SET indoor=excluded.indoor, leave=excluded.leave, t=excluded.t, " +
            "cells=excluded.cells, grid=excluded.grid, counted=0 WHERE excluded.t >= visit.t",
            ("$pid", _filePid), ("$lb", lb), ("$in", indoor ? 1 : 0), ("$en", enter), ("$lv", OptStr(r, "leave")),
            ("$t", t), ("$c", cells), ("$g", grid));
        Visits++;
    }

    private void Portal(JsonElement r)
    {
        var t = ReqStr(r, "t");
        var from = ReqPos(r, "from");
        var to = ReqPos(r, "to");
        var settled = r.TryGetProperty("settled", out var s) && s.ValueKind == JsonValueKind.True;
        JsonElement via = default;
        var hasVia = r.TryGetProperty("via", out via) && via.ValueKind == JsonValueKind.Object;
        var vat = hasVia ? OptPos(via, "at") : null;
        Run("INSERT INTO teleport(file_id, t, enter, exit, settled, from_cell, from_x, from_y, from_z, to_cell, to_x, to_y, to_z, " +
            "via_kind, via_t, via_id, via_wcid, via_name, via_class, via_cell, via_x, via_y, via_z, via_spell, via_spell_name, via_target) " +
            "VALUES($f,$t,$en,$ex,$st,$fc,$fx,$fy,$fz,$tc,$tx,$ty,$tz,$vk,$vt,$vid,$vw,$vn,$vcl,$vc,$vx,$vy,$vz,$vs,$vsn,$vtg)",
            ("$t", t), ("$en", OptStr(r, "enter")), ("$ex", OptStr(r, "exit")), ("$st", settled ? 1 : 0),
            ("$fc", from.Cell), ("$fx", from.X), ("$fy", from.Y), ("$fz", from.Z),
            ("$tc", to.Cell), ("$tx", to.X), ("$ty", to.Y), ("$tz", to.Z),
            ("$vk", hasVia ? OptStr(via, "type") : null), ("$vt", hasVia ? OptStr(via, "t") : null),
            ("$vid", hasVia ? OptLong(via, "id") : null), ("$vw", hasVia ? OptLong(via, "wcid") : null),
            ("$vn", hasVia ? OptStr(via, "name") : null), ("$vcl", hasVia ? OptStr(via, "class") : null),
            ("$vc", vat?.Cell), ("$vx", vat?.X), ("$vy", vat?.Y), ("$vz", vat?.Z),
            ("$vs", hasVia ? OptLong(via, "spell") : null), ("$vsn", hasVia ? OptStr(via, "spellName") : null),
            ("$vtg", hasVia ? OptLong(via, "target") : null));
    }

    private void Use(JsonElement r)
    {
        var t = ReqStr(r, "t");
        var id = ReqLong(r, "id");
        var at = OptPos(r, "at");
        Run("INSERT INTO use_event(file_id, t, obj_id, wcid, name, class, cell, x, y, z) VALUES($f,$t,$id,$w,$n,$c,$cell,$x,$y,$z)",
            ("$t", t), ("$id", id), ("$w", OptLong(r, "wcid")), ("$n", OptStr(r, "name")), ("$c", OptStr(r, "class")),
            ("$cell", at?.Cell), ("$x", at?.X), ("$y", at?.Y), ("$z", at?.Z));
    }

    private void UseItem(JsonElement r)
    {
        var t = ReqStr(r, "t");
        var id = ReqLong(r, "id");
        Run("INSERT INTO use_item(file_id, t, obj_id, wcid, name) VALUES($f,$t,$id,$w,$n)",
            ("$t", t), ("$id", id), ("$w", OptLong(r, "wcid")), ("$n", OptStr(r, "name")));
    }

    private void Cast(JsonElement r)
    {
        var t = ReqStr(r, "t");
        var spell = ReqLong(r, "spell");
        Run("INSERT INTO cast_event(file_id, t, spell, spell_name, target) VALUES($f,$t,$sp,$sn,$tg)",
            ("$t", t), ("$sp", spell), ("$sn", OptStr(r, "spellName")), ("$tg", OptLong(r, "target")));
    }
}
