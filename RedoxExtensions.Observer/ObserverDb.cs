using Microsoft.Data.Sqlite;

namespace RedoxExtensions.Observer;

/// <summary>The SQLite cache (Plan-WorldObserver.md §4.3).  Spool files are the record; this is rebuilt whenever the
/// schema version changes.</summary>
public static class ObserverDb
{
    /// <summary>2: monster tables (MonsterRecorder.md §4.1).  3: spots kept up to date instead of regrouped each pass
    /// (§12); a version 2 database is changed in place.</summary>
    public const int SchemaVersion = 3;

    /// <summary>Tables whose rows belong to one spool file (deleted when that file is restarted).</summary>
    public static readonly string[] FileTables =
        { "session", "sighting", "visit", "teleport", "use_event", "use_item", "cast_event", "mob_sighting", "mob_visited" };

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
          counted INTEGER NOT NULL DEFAULT 0,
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
          z REAL NOT NULL, heading REAL, game_hour REAL, still INTEGER, source TEXT NOT NULL,
          spot_id INTEGER);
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

    /// <summary>
    /// The monster spots.  <c>mob_sighting.spot_id</c> is null until a sighting is worked into a spot (0 = left out), and
    /// <c>visit.counted</c> is 0 until a visit is, so a pass finds what is new without looking at the rest.
    /// <c>mob_spot.state</c> is the spot's counts and position sample (JSON).  <c>mob_visited</c> is which file's player
    /// was in which outdoor 24 m square (a, b) or indoor cell (landblock, cell).  <c>mob_dirty</c> lists the landblocks
    /// whose file is behind, <c>mob_regroup</c> those to group again from their sightings.
    /// </summary>
    private const string MobSpotDdl = """
        CREATE TABLE mob_spot(
          id INTEGER PRIMARY KEY, stable_id TEXT NOT NULL UNIQUE, landblock TEXT NOT NULL, indoor INTEGER NOT NULL,
          x REAL NOT NULL, y REAL NOT NULL, z REAL NOT NULL, sightings INTEGER NOT NULL, visits INTEGER NOT NULL,
          state TEXT NOT NULL);
        CREATE TABLE mob_anchor(
          stable_id TEXT PRIMARY KEY, landblock TEXT NOT NULL, n INTEGER NOT NULL, indoor INTEGER NOT NULL,
          x REAL NOT NULL, y REAL NOT NULL, z REAL NOT NULL);
        CREATE TABLE mob_name(name TEXT PRIMARY KEY, dropped INTEGER NOT NULL);
        CREATE TABLE mob_visited(
          indoor INTEGER NOT NULL, a INTEGER NOT NULL, b INTEGER NOT NULL, file_id INTEGER NOT NULL,
          PRIMARY KEY(indoor, a, b, file_id)) WITHOUT ROWID;
        CREATE TABLE mob_dirty(landblock TEXT PRIMARY KEY);
        CREATE TABLE mob_regroup(landblock TEXT PRIMARY KEY);
        CREATE INDEX ix_mob_spot_lb ON mob_spot(landblock);
        CREATE INDEX ix_mob_anchor_lb ON mob_anchor(landblock);
        CREATE INDEX ix_mob_sighting_spot ON mob_sighting(spot_id);
        CREATE INDEX ix_visit_new ON visit(id) WHERE counted=0;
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
        if (version == 2)
        {
            Upgrade2To3(conn);
        }
        else if (version != SchemaVersion)
        {
            rebuilt = version != 0;
            Reset(conn);
        }

        return conn;
    }

    /// <summary>Keeps every row read so far (the spool's older files may be archived, or gone).  The spots are grouped again
    /// from the sightings in the next pass; their ids come back from the anchors.</summary>
    private static void Upgrade2To3(SqliteConnection conn)
    {
        using var tx = conn.BeginTransaction();
        foreach (var t in new[] { "mob_spot", "mob_spot_name", "mob_spot_hours" })
            Exec(conn, $"DROP TABLE IF EXISTS {t}", tx);
        Exec(conn, "ALTER TABLE mob_sighting ADD COLUMN spot_id INTEGER", tx);
        Exec(conn, "ALTER TABLE visit ADD COLUMN counted INTEGER NOT NULL DEFAULT 0", tx);
        Exec(conn, MobSpotDdl, tx);
        Exec(conn, $"PRAGMA user_version={SchemaVersion}", tx);
        tx.Commit();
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
        Exec(conn, MobSpotDdl, tx);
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
