using System.Text.Json;
using Microsoft.Data.Sqlite;
using RedoxExtensions.Observer.Publishing;

namespace RedoxExtensions.Observer;

/// <summary>
/// <c>&lt;spool&gt;/observer.json</c>: how far the Observer has read each live spool file, and when it last wrote the
/// overlay files.  The game clients read it for the lag line of <c>/re worldrec status</c> (they can't open the
/// SQLite database).  Written after a pass that read something and after each publish; never read back here.
/// </summary>
public static class ReadState
{
    public const string FileName = "observer.json";
    public const string Schema = "redox-observer/read/1";

    public static string PathIn(string spoolDir) => System.IO.Path.Combine(spoolDir, FileName);

    public static string Build(SqliteConnection db, DateTime nowUtc)
    {
        var files = new SortedDictionary<string, long>(StringComparer.Ordinal);
        using (var c = db.CreateCommand())
        {
            c.CommandText = "SELECT name, byte_offset FROM spool_progress WHERE archived=0";
            using var r = c.ExecuteReader();
            while (r.Read())
                files[r.GetString(0)] = r.GetInt64(1);
        }

        var doc = new Dictionary<string, object?>
        {
            ["schema"] = Schema,
            ["updated"] = nowUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            ["lastFileWrite"] = ObserverMeta.Get(db, ObserverMeta.LastWrite),
            ["files"] = files,
        };
        return JsonSerializer.Serialize(doc);
    }

    /// <summary>Writes the file (tmp + replace).  Errors are the caller's to log: the file is advisory.</summary>
    public static void Write(string spoolDir, SqliteConnection db, DateTime nowUtc)
    {
        var path = PathIn(spoolDir);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, Build(db, nowUtc));
        File.Move(tmp, path, true);
    }
}
