using System.Globalization;
using System.IO.Compression;
using Microsoft.Data.Sqlite;

namespace RedoxExtensions.Observer;

/// <summary>Moves fully read spool files older than a week into spool/archive/YYYY-MM/*.jsonl.gz.  The progress row
/// keeps its name, so the file is not read again; rebuild reads the archives.</summary>
public static class Archiver
{
    public const int MaxAgeDays = 7;

    /// <summary>The local date in a name like 2026-12-01.4242.jsonl, or null.</summary>
    public static DateTime? DateFromName(string name)
    {
        if (name.Length < 10) return null;
        return DateTime.TryParseExact(name[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d
            : null;
    }

    /// <returns>The names archived this pass.</returns>
    public static List<string> Run(SqliteConnection db, string spoolDir, DateTime today)
    {
        var archived = new List<string>();
        foreach (var file in Ingestor.Enumerate(spoolDir, false))
        {
            var date = DateFromName(file.Key);
            if (date == null || (today.Date - date.Value.Date).TotalDays <= MaxAgeDays)
                continue;

            long? offset = null;
            using (var c = db.CreateCommand())
            {
                c.CommandText = "SELECT byte_offset FROM spool_progress WHERE name=$n";
                c.Parameters.AddWithValue("$n", file.Key);
                var v = c.ExecuteScalar();
                if (v is long l) offset = l;
            }

            try
            {
                var length = new FileInfo(file.Path).Length;
                if (offset == null || offset != length) continue; // not fully read (or a partial last line)

                var dir = Path.Combine(Ingestor.ArchiveDir(spoolDir), date.Value.ToString("yyyy-MM", CultureInfo.InvariantCulture));
                Directory.CreateDirectory(dir);
                var target = Path.Combine(dir, file.Key + ".gz");
                var tmp = target + ".tmp";
                using (var src = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var gz = new GZipStream(dst, CompressionLevel.Optimal))
                {
                    if (src.Length != length) throw new IOException("file changed while archiving");
                    src.CopyTo(gz);
                }

                File.Move(tmp, target, true);
                using (var u = db.CreateCommand())
                {
                    u.CommandText = "UPDATE spool_progress SET archived=1 WHERE name=$n";
                    u.Parameters.AddWithValue("$n", file.Key);
                    u.ExecuteNonQuery();
                }

                File.Delete(file.Path);
                archived.Add(file.Key);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // still in use or changing: try again next pass
            }
        }

        return archived;
    }
}
