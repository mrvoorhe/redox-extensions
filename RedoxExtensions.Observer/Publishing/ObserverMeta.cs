using Microsoft.Data.Sqlite;

namespace RedoxExtensions.Observer.Publishing;

/// <summary>Small values kept in the <c>meta</c> table.</summary>
public static class ObserverMeta
{
    public const string NeedsAnalysis = "needs_analysis";
    public const string LastWrite = "last_write";
    public const string LastCommit = "last_commit";
    public const string LastCost = "last_cost";
    public const string LastMobPass = "last_mob_pass";

    public static string? Get(SqliteConnection db, string key)
    {
        using var c = db.CreateCommand();
        c.CommandText = "SELECT value FROM meta WHERE key=$k";
        c.Parameters.AddWithValue("$k", key);
        return c.ExecuteScalar() as string;
    }

    public static void Set(SqliteConnection db, string key, string value)
    {
        using var c = db.CreateCommand();
        c.CommandText = "INSERT INTO meta(key, value) VALUES($k, $v) ON CONFLICT(key) DO UPDATE SET value=$v";
        c.Parameters.AddWithValue("$k", key);
        c.Parameters.AddWithValue("$v", value);
        c.ExecuteNonQuery();
    }

    public static bool NeedsAnalysisFlag(SqliteConnection db) => Get(db, NeedsAnalysis) == "1";

    public static void SetNeedsAnalysis(SqliteConnection db, bool value) => Set(db, NeedsAnalysis, value ? "1" : "0");
}
