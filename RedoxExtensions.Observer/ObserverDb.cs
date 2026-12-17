using Microsoft.Data.Sqlite;

namespace RedoxExtensions.Observer;

/// <summary>The SQLite cache (Plan-WorldObserver.md §4.3).  Spool files are the record; this is rebuilt whenever the
/// schema version changes.</summary>
public static class ObserverDb
{
    /// <summary>2: monster tables (MonsterRecorder.md §4.1).</summary>
    public const int SchemaVersion = 2;

    /// <summary>Tables whose rows belong to one spool file (deleted when that file is restarted).</summary>
    public static readonly string[] FileTables =
        { "session", "sighting", "visit", "teleport", "use_event", "use_item", "cast_event", "mob_sighting" };

    private const string Ddl = """
        CREATE TABLE spool_progress(
          id INTEGER PRIMARY KEY AUTOINCREMENT,
          name TEXT NOT NULL UNIQUE,
          first_line_hash TEXT NOT NULL,
          byte_offset INTEGER NOT NULL,
          archived INTEGER NOT NULL DEFAULT 0,
          lines INTEGER NOT NULL DEFAULT 0,
          skipped_unknown INTEGER NOT NULL DEFAULT 0,
          skipped_malformed INTEGER NOT NULL DEFAULT 0,
          updated TEXT);
        CREATE TABLE session(
          id INTEGER PRIMARY KEY, file_id INTEGER NOT NULL, pid INTEGER, t TEXT NOT NULL, event TEXT,
          recorder TEXT, server TEXT);
        CREATE TABLE sighting(
          id INTEGER PRIMARY KEY, file_id INTEGER NOT NULL, t TEXT NOT NULL, obj_id INTEGER NOT NULL, wcid INTEGER,
          name TEXT, class TEXT, cell TEXT, x REAL, y REAL, z REAL, heading REAL);
        CREATE TABLE visit(
          id INTEGER PRIMARY KEY, file_id INTEGER NOT NULL, pid INTEGER, lb TEXT NOT NULL, indoor INTEGER NOT NULL,
          enter TEXT NOT NULL, leave TEXT, t TEXT NOT NULL, cells TEXT, grid TEXT,
          UNIQUE(file_id, lb, enter));
        CREATE TABLE teleport(
          id INTEGER PRIMARY KEY, file_id INTEGER NOT NULL, t TEXT NOT NULL, enter TEXT, exit TEXT, settled INTEGER,
          from_cell TEXT, from_x REAL, from_y REAL, from_z REAL,
          to_cell TEXT, to_x REAL, to_y REAL, to_z REAL,
          via_kind TEXT, via_t TEXT, via_id INTEGER, via_wcid INTEGER, via_name TEXT, via_class TEXT,
          via_cell TEXT, via_x REAL, via_y REAL, via_z REAL,
          via_spell INTEGER, via_spell_name TEXT, via_target INTEGER);
        CREATE TABLE use_event(
          id INTEGER PRIMARY KEY, file_id INTEGER NOT NULL, t TEXT NOT NULL, obj_id INTEGER, wcid INTEGER, name TEXT,
          class TEXT, cell TEXT, x REAL, y REAL, z REAL);
        CREATE TABLE use_item(
          id INTEGER PRIMARY KEY, file_id INTEGER NOT NULL, t TEXT NOT NULL, obj_id INTEGER, wcid INTEGER, name TEXT);
        CREATE TABLE cast_event(
          id INTEGER PRIMARY KEY, file_id INTEGER NOT NULL, t TEXT NOT NULL, spell INTEGER, spell_name TEXT,
          target INTEGER);
        CREATE TABLE entity(
          id INTEGER PRIMARY KEY, stable_id TEXT, kind TEXT NOT NULL, name TEXT, wcid INTEGER, landblock TEXT,
          cell TEXT, x REAL, y REAL, z REAL, spread REAL, sightings INTEGER NOT NULL DEFAULT 0,
          days INTEGER NOT NULL DEFAULT 0, first_seen TEXT, last_seen TEXT, roaming INTEGER NOT NULL DEFAULT 0);
        CREATE TABLE verdict(
          id INTEGER PRIMARY KEY, entity_id INTEGER, atlas_id TEXT, code TEXT NOT NULL, evidence TEXT,
          first_decided TEXT, last_decided TEXT, published_id TEXT);
        CREATE TABLE mob_sighting(
          id INTEGER PRIMARY KEY, file_id INTEGER NOT NULL, t TEXT NOT NULL, obj_id INTEGER NOT NULL, wcid INTEGER,
          name TEXT NOT NULL, species TEXT, level INTEGER, cell TEXT NOT NULL, x REAL NOT NULL, y REAL NOT NULL,
          z REAL NOT NULL, heading REAL, game_hour REAL, still INTEGER, source TEXT NOT NULL);
        CREATE TABLE mob_spot(
          id INTEGER PRIMARY KEY, stable_id TEXT NOT NULL, landblock TEXT NOT NULL, cell TEXT, x REAL, y REAL, z REAL,
          spread REAL, sightings INTEGER NOT NULL, days INTEGER NOT NULL, first_seen TEXT, last_seen TEXT,
          weight REAL, kind TEXT, quality TEXT, visits INTEGER);
        CREATE TABLE mob_spot_name(
          spot_id INTEGER NOT NULL, name TEXT NOT NULL, wcids TEXT, sightings INTEGER NOT NULL, first_seen TEXT,
          last_seen TEXT, level_min INTEGER, level_max INTEGER, species TEXT);
        CREATE TABLE mob_spot_hours(spot_id INTEGER NOT NULL, bucket INTEGER NOT NULL, sightings INTEGER NOT NULL);
        CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT);
        CREATE INDEX ix_mob_sighting_file ON mob_sighting(file_id);
        CREATE INDEX ix_session_file ON session(file_id);
        CREATE INDEX ix_sighting_file ON sighting(file_id);
        CREATE INDEX ix_visit_file ON visit(file_id);
        CREATE INDEX ix_teleport_file ON teleport(file_id);
        CREATE INDEX ix_use_event_file ON use_event(file_id);
        CREATE INDEX ix_use_item_file ON use_item(file_id);
        CREATE INDEX ix_cast_event_file ON cast_event(file_id);
        """;

    public static string ConnectionString(string path, bool readOnly) =>
        new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString();

    /// <summary>Opens for writing, creating the folder and file, switching to WAL and (re)creating the schema when
    /// the stored version differs.  <paramref name="rebuilt"/> is true when an old schema was thrown away.</summary>
    public static SqliteConnection OpenWrite(string path, out bool rebuilt)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var conn = new SqliteConnection(ConnectionString(path, false));
        conn.Open();
        Exec(conn, "PRAGMA journal_mode=WAL");
        Exec(conn, "PRAGMA synchronous=NORMAL");
        Exec(conn, "PRAGMA busy_timeout=5000");
        rebuilt = false;
        var version = UserVersion(conn);
        if (version != SchemaVersion)
        {
            rebuilt = version != 0;
            Reset(conn);
        }

        return conn;
    }

    public static SqliteConnection OpenRead(string path)
    {
        var conn = new SqliteConnection(ConnectionString(path, true));
        conn.Open();
        Exec(conn, "PRAGMA busy_timeout=5000");
        return conn;
    }

    public static int UserVersion(SqliteConnection conn) => (int)(long)Scalar(conn, "PRAGMA user_version")!;

    /// <summary>Drops every table and creates the current schema.</summary>
    public static void Reset(SqliteConnection conn)
    {
        using var tx = conn.BeginTransaction();
        var tables = new List<string>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'";
            using var r = cmd.ExecuteReader();
            while (r.Read()) tables.Add(r.GetString(0));
        }

        foreach (var t in tables)
            Exec(conn, $"DROP TABLE \"{t}\"", tx);
        Exec(conn, Ddl, tx);
        Exec(conn, $"PRAGMA user_version={SchemaVersion}", tx);
        tx.Commit();
    }

    public static void Exec(SqliteConnection conn, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public static object? Scalar(SqliteConnection conn, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        var v = cmd.ExecuteScalar();
        return v is DBNull ? null : v;
    }

    public static long Count(SqliteConnection conn, string table) =>
        (long)Scalar(conn, $"SELECT COUNT(*) FROM \"{table}\"")!;
}
