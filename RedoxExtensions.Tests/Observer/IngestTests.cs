#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using RedoxExtensions.Observer;

namespace RedoxExtensions.Tests.Observer;

[TestFixture]
public class IngestTests
{
    private ObserverSandbox _sb = null!;

    [SetUp]
    public void SetUp() => _sb = new ObserverSandbox();

    [TearDown]
    public void TearDown() => _sb.Dispose();

    private IngestResult Ingest(SqliteConnection db, bool archive = false) => new Ingestor(db, _sb.Spool).IngestAll(archive);

    [Test]
    public void FixtureIngestCounts()
    {
        File.Copy(Spool.FixturePath, _sb.SpoolFile(Spool.FixtureName));
        using var db = _sb.OpenDb();
        var result = Ingest(db);

        Assert.That(result.SkippedMalformed, Is.EqualTo(0));
        Assert.That(result.SkippedUnknown, Is.EqualTo(0));
        Assert.That(DbDump.Count(db, "session"), Is.EqualTo(3));
        Assert.That(DbDump.Count(db, "sighting"), Is.EqualTo(3));
        Assert.That(DbDump.Count(db, "visit"), Is.EqualTo(3), "the DA55 visit is written twice and kept once");
        Assert.That(DbDump.Count(db, "teleport"), Is.EqualTo(3));
        Assert.That(DbDump.Count(db, "use_event"), Is.EqualTo(1));
        Assert.That(DbDump.Count(db, "use_item"), Is.EqualTo(1));
        Assert.That(DbDump.Count(db, "cast_event"), Is.EqualTo(1));
        Assert.That(DbDump.Count(db, "entity"), Is.EqualTo(0));
        Assert.That(DbDump.Count(db, "verdict"), Is.EqualTo(0));

        var bytes = Spool.FixtureBytes;
        Assert.That(bytes[^1], Is.Not.EqualTo((byte)'\n'), "the fixture ends with a half-written line");
        var offset = (long)ObserverDb.Scalar(db, "SELECT byte_offset FROM spool_progress")!;
        Assert.That(offset, Is.EqualTo(Array.LastIndexOf(bytes, (byte)'\n') + 1));
        Assert.That(ObserverDb.Scalar(db, "SELECT pid FROM session LIMIT 1"), Is.EqualTo(4242));
        Assert.That(ObserverDb.Scalar(db, "SELECT via_kind FROM teleport ORDER BY t LIMIT 1"), Is.EqualTo("useItem"));
        Assert.That(ObserverDb.Scalar(db, "SELECT via_spell_name FROM teleport ORDER BY t DESC LIMIT 1"), Is.EqualTo("Lifestone Recall"));
    }

    [Test]
    public void PartialLastLineIsSkippedThenIngestedOnce()
    {
        var path = _sb.SpoolFile("2026-12-02.100.jsonl");
        var line = Spool.Sight(7, "Cobble the Vendor");
        Spool.Write(path, Spool.Session(100));
        Spool.Append(path, line[..40]);

        using var db = _sb.OpenDb();
        Ingest(db);
        Assert.That(DbDump.Count(db, "session"), Is.EqualTo(1));
        Assert.That(DbDump.Count(db, "sighting"), Is.EqualTo(0));
        var before = (long)ObserverDb.Scalar(db, "SELECT byte_offset FROM spool_progress")!;
        Assert.That(before, Is.EqualTo(new FileInfo(path).Length - 40), "offset stays before the partial line");

        Ingest(db); // nothing new
        Assert.That(DbDump.Count(db, "sighting"), Is.EqualTo(0));

        Spool.Append(path, line[40..] + "\n");
        Ingest(db);
        Ingest(db);
        Assert.That(DbDump.Count(db, "sighting"), Is.EqualTo(1));
        Assert.That(ObserverDb.Scalar(db, "SELECT name FROM sighting"), Is.EqualTo("Cobble the Vendor"));
        Assert.That(DbDump.Count(db, "session"), Is.EqualTo(1));
    }

    private string FullText()
    {
        var raw = Spool.FixtureBytes;
        var text = Encoding.UTF8.GetString(raw, 0, Array.LastIndexOf(raw, (byte)'\n') + 1);
        return text + Spool.Sight(1879048202, "Late Arrival", 5) + "\n" + Spool.Sight(1879048203, "Later Arrival", 6) + "\n";
    }

    [Test]
    public void CrashMidLineRestartAndRebuildGiveTheSameDatabase()
    {
        var full = Encoding.UTF8.GetBytes(FullText());

        // Reference: everything at once.
        string reference;
        using (var sbRef = new ObserverSandbox())
        {
            File.WriteAllBytes(sbRef.SpoolFile(Spool.FixtureName), full);
            using var dbRef = sbRef.OpenDb();
            new Ingestor(dbRef, sbRef.Spool).IngestAll(false);
            reference = DbDump.Dump(dbRef);
        }

        // "Crash": the file grows in chunks that cut lines in half, and the Observer is reopened between chunks.
        var path = _sb.SpoolFile(Spool.FixtureName);
        File.WriteAllBytes(path, Array.Empty<byte>());
        var cuts = new[] { 700, 1800, 2900, full.Length * 9 / 10, full.Length - 30, full.Length };
        var written = 0;
        foreach (var cut in cuts)
        {
            using (var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                fs.Write(full, written, cut - written);
            written = cut;
            using var db = _sb.OpenDb(); // a new process each time
            Ingest(db);
        }

        using var final = _sb.OpenDb();
        Assert.That(DbDump.Dump(final), Is.EqualTo(reference));

        // Rebuild from the spool gives the same again.
        ObserverDb.Reset(final);
        Ingest(final, true);
        Assert.That(DbDump.Dump(final), Is.EqualTo(reference));
    }

    [Test]
    public void FailureBeforeCommitLeavesNothingAndIsRedone()
    {
        File.WriteAllBytes(_sb.SpoolFile(Spool.FixtureName), Encoding.UTF8.GetBytes(FullText()));
        using var db = _sb.OpenDb();
        var ingestor = new Ingestor(db, _sb.Spool) { FaultBeforeCommit = () => throw new IOException("simulated crash") };
        var failed = ingestor.IngestAll(false);
        Assert.That(failed.Failed, Is.EqualTo(1), "the failure is reported and the file retried next pass");
        Assert.That(failed.Errors.Count, Is.EqualTo(1));
        Assert.That(DbDump.Count(db, "sighting"), Is.EqualTo(0));
        Assert.That(DbDump.Count(db, "spool_progress"), Is.EqualTo(0), "progress is in the same transaction as the rows");

        ingestor.FaultBeforeCommit = null;
        Ingest(db);
        Assert.That(DbDump.Count(db, "sighting"), Is.EqualTo(5));
        Ingest(db);
        Assert.That(DbDump.Count(db, "sighting"), Is.EqualTo(5));
    }

    [Test]
    public void ReplacedFileIsReingestedWithoutDuplicates()
    {
        var path = _sb.SpoolFile("2026-12-03.200.jsonl");
        Spool.Write(path, Spool.Session(200), Spool.Sight(1, "Rexford"), Spool.Sight(2, "Wexley"));
        using var db = _sb.OpenDb();
        Ingest(db);
        Assert.That(DbDump.Count(db, "sighting"), Is.EqualTo(2));

        // Replaced by a longer file with a different first line.
        Spool.Write(path, Spool.Session(201, 9), Spool.Sight(3, "Valdor"), Spool.Sight(4, "Cobble"), Spool.Sight(5, "Rexford"));
        Ingest(db);
        Assert.That(DbDump.Count(db, "sighting"), Is.EqualTo(3));
        Assert.That(DbDump.Count(db, "session"), Is.EqualTo(1));
        Assert.That(ObserverDb.Scalar(db, "SELECT group_concat(name) FROM (SELECT name FROM sighting ORDER BY obj_id)"), Is.EqualTo("Valdor,Cobble,Rexford"));
        Assert.That(DbDump.Count(db, "spool_progress"), Is.EqualTo(1));

        // Truncated with the same first line (shrank): restarts too.
        Spool.Write(path, Spool.Session(201, 9), Spool.Sight(3, "Valdor"));
        Ingest(db);
        Assert.That(DbDump.Count(db, "sighting"), Is.EqualTo(1));
    }

    [Test]
    public void VisitKeepsTheLatestRecordPerFileLandblockAndEnter()
    {
        var enter = Spool.Time(1);
        Spool.Write(_sb.SpoolFile("2026-12-04.300.jsonl"),
            Spool.Session(300),
            Spool.Visit("DA55", enter, null, "[[3,4]]", 10),
            Spool.Visit("DA55", enter, Spool.Time(40), "[[3,4],[3,5]]", 40),
            Spool.Visit("DA55", Spool.Time(41), null, "[[1,1]]", 41));
        Spool.Write(_sb.SpoolFile("2026-12-04.301.jsonl"),
            Spool.Session(301),
            Spool.Visit("DA55", enter, null, "[[9,9]]", 12));
        using var db = _sb.OpenDb();
        Ingest(db);

        Assert.That(DbDump.Count(db, "visit"), Is.EqualTo(3));
        Assert.That(ObserverDb.Scalar(db, "SELECT grid FROM visit WHERE pid=300 AND enter='" + enter + "'"), Is.EqualTo("[[3,4],[3,5]]"));
        Assert.That(ObserverDb.Scalar(db, "SELECT leave FROM visit WHERE pid=300 AND enter='" + enter + "'"), Is.EqualTo(Spool.Time(40)));
        Assert.That(ObserverDb.Scalar(db, "SELECT grid FROM visit WHERE pid=301"), Is.EqualTo("[[9,9]]"));

        // A later append of the same visit in a new batch upserts.
        Spool.Append(_sb.SpoolFile("2026-12-04.300.jsonl"), Spool.Visit("DA55", Spool.Time(41), Spool.Time(55), "[[1,1],[2,2]]", 55) + "\n");
        Ingest(db);
        Assert.That(DbDump.Count(db, "visit"), Is.EqualTo(3));
        Assert.That(ObserverDb.Scalar(db, "SELECT grid FROM visit WHERE pid=300 AND enter='" + Spool.Time(41) + "'"), Is.EqualTo("[[1,1],[2,2]]"));
    }

    [Test]
    public void UnknownVersionAndMalformedLinesAreCountedAndSkipped()
    {
        var path = _sb.SpoolFile("2026-12-05.400.jsonl");
        Spool.Write(path,
            Spool.Session(400),
            "{\"v\":2,\"type\":\"sight\",\"t\":\"x\"}",
            "this is not json",
            "{\"v\":1,\"type\":\"sight\",\"t\":\"2026-12-05T00:00:00.000Z\",\"id\":1}",
            "{\"v\":1,\"type\":\"mystery\",\"t\":\"2026-12-05T00:00:00.000Z\"}",
            "[1,2,3]",
            Spool.Sight(9, "Wexley"));
        using var db = _sb.OpenDb();
        var r = Ingest(db);
        Assert.That(r.SkippedUnknown, Is.EqualTo(2), "v:2 and an unknown type");
        Assert.That(r.SkippedMalformed, Is.EqualTo(3), "not json, a sight without a position, a non-object");
        Assert.That(DbDump.Count(db, "sighting"), Is.EqualTo(1));
        Assert.That(DbDump.Count(db, "session"), Is.EqualTo(1));

        Ingest(db); // nothing is counted twice
        Assert.That(ObserverDb.Scalar(db, "SELECT skipped_unknown FROM spool_progress"), Is.EqualTo(2));
        Assert.That(ObserverDb.Scalar(db, "SELECT skipped_malformed FROM spool_progress"), Is.EqualTo(3));
    }

    [Test]
    public void OldFullyReadFilesAreGzippedAndRebuildReadsTheArchive()
    {
        var oldName = "2026-11-01.500.jsonl";
        var partialName = "2026-11-02.501.jsonl";
        var recentName = "2026-12-05.502.jsonl";
        Spool.Write(_sb.SpoolFile(oldName), Spool.Session(500), Spool.Sight(1, "Rexford"), Spool.Sight(2, "Wexley"));
        Spool.Write(_sb.SpoolFile(partialName), Spool.Session(501));
        Spool.Append(_sb.SpoolFile(partialName), "{\"v\":1,\"type\":\"sig");
        Spool.Write(_sb.SpoolFile(recentName), Spool.Session(502), Spool.Sight(3, "Valdor"));

        using var db = _sb.OpenDb();
        Ingest(db);
        var before = DbDump.Dump(db);

        var archived = Archiver.Run(db, _sb.Spool, new DateTime(2026, 12, 7));
        Assert.That(archived, Is.EqualTo(new[] { oldName }));
        Assert.That(File.Exists(_sb.SpoolFile(oldName)), Is.False);
        Assert.That(File.Exists(Path.Combine(_sb.Spool, "archive", "2026-11", oldName + ".gz")), Is.True);
        Assert.That(File.Exists(_sb.SpoolFile(partialName)), Is.True, "a file with a partial last line is not fully read");
        Assert.That(File.Exists(_sb.SpoolFile(recentName)), Is.True);

        Ingest(db); // the archived file is not read again
        Assert.That(DbDump.Dump(db), Is.EqualTo(before));

        ObserverDb.Reset(db);
        var rebuilt = Ingest(db, true);
        Assert.That(rebuilt.Failed, Is.EqualTo(0));
        Assert.That(DbDump.Dump(db), Is.EqualTo(before), "rebuild replays archived files too");
        Assert.That(ObserverDb.Scalar(db, "SELECT archived FROM spool_progress WHERE name='" + oldName + "'"), Is.EqualTo(1));
    }

    [Test]
    public void ChangedSchemaVersionRebuildsTheDatabase()
    {
        Spool.Write(_sb.SpoolFile("2026-12-06.600.jsonl"), Spool.Session(600), Spool.Sight(1, "Cobble"));
        using (var db = _sb.OpenDb())
        {
            Ingest(db);
            Assert.That(DbDump.Count(db, "sighting"), Is.EqualTo(1));
            ObserverDb.Exec(db, "PRAGMA user_version=999");
        }

        using var again = ObserverDb.OpenWrite(_sb.DbPath, out var rebuilt);
        Assert.That(rebuilt, Is.True);
        Assert.That(DbDump.Count(again, "sighting"), Is.EqualTo(0));
        Assert.That(DbDump.Count(again, "spool_progress"), Is.EqualTo(0));
        Ingest(again);
        Assert.That(DbDump.Count(again, "sighting"), Is.EqualTo(1));
    }

    [Test]
    public void UsesWalMode()
    {
        using var db = _sb.OpenDb();
        Assert.That(ObserverDb.Scalar(db, "PRAGMA journal_mode"), Is.EqualTo("wal"));
    }

    [Test]
    public void MobRecordsV2AreIngestedAndOtherV2TypesAreUnknown()
    {
        Spool.Write(_sb.SpoolFile("2026-12-01.4242.jsonl"),
            Spool.Session(4242),
            "{\"v\":2,\"type\":\"mob\",\"t\":\"2026-12-01T18:30:05.000Z\",\"id\":2147483700,\"wcid\":12345,\"name\":\"Grievver\"," +
            "\"at\":{\"cell\":\"A9B40022\",\"x\":101.20,\"y\":33.75,\"z\":42.10},\"heading\":90.00,\"level\":80,\"species\":\"Grievver\"," +
            "\"gameHour\":5.3,\"still\":true}",
            "{\"v\":2,\"type\":\"mob\",\"t\":\"2026-12-01T18:30:06.000Z\",\"id\":7,\"name\":\"Rabbit\"," +
            "\"at\":{\"cell\":\"A9B40022\",\"x\":1,\"y\":2,\"z\":3},\"source\":\"mobsurvey\"}",
            "{\"v\":2,\"type\":\"sight\",\"t\":\"2026-12-01T18:30:07.000Z\"}",
            "{\"v\":3,\"type\":\"mob\",\"t\":\"2026-12-01T18:30:08.000Z\"}");
        using var db = _sb.OpenDb();
        var result = Ingest(db);

        Assert.That(DbDump.Count(db, "mob_sighting"), Is.EqualTo(2));
        Assert.That(result.SkippedUnknown, Is.EqualTo(2));
        Assert.That(ObserverDb.Scalar(db, "SELECT level FROM mob_sighting WHERE name='Grievver'"), Is.EqualTo(80));
        Assert.That(ObserverDb.Scalar(db, "SELECT still FROM mob_sighting WHERE name='Grievver'"), Is.EqualTo(1));
        Assert.That(ObserverDb.Scalar(db, "SELECT source FROM mob_sighting WHERE name='Grievver'"), Is.EqualTo("spool"));
        Assert.That(ObserverDb.Scalar(db, "SELECT source FROM mob_sighting WHERE name='Rabbit'"), Is.EqualTo("mobsurvey"));
        Assert.That(ObserverDb.Scalar(db, "SELECT game_hour FROM mob_sighting WHERE name='Rabbit'"), Is.EqualTo(DBNull.Value).Or.Null);
    }

    [Test]
    public void ObserverMobsQueriesTheDatabase()
    {
        var lines = new System.Collections.Generic.List<string> { Spool.Session(4242) };
        for (var i = 0; i < 3; i++)
            lines.Add($"{{\"v\":2,\"type\":\"mob\",\"t\":\"2026-12-01T18:3{i}:05.000Z\",\"id\":{100 + i},\"name\":\"Grievver\"," +
                      "\"at\":{\"cell\":\"A9B40022\",\"x\":101.2,\"y\":33.75,\"z\":42.1},\"gameHour\":5.3,\"still\":true}");
        Spool.Write(_sb.SpoolFile("2026-12-01.4242.jsonl"), lines.ToArray());
        using (var db = _sb.OpenDb())
            Ingest(db);

        var now = () => new DateTime(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc);
        string Run(params string[] args)
        {
            var output = new StringWriter();
            var error = new StringWriter();
            var all = new System.Collections.Generic.List<string>(args) { "--db", _sb.DbPath, "--spool", _sb.Spool };
            var exit = RedoxExtensions.Observer.Analysis.MobCommands.Run(all.ToArray(), _ => null, _sb.Root, output, error, now);
            Assert.That(exit, Is.EqualTo(0), error.ToString());
            return output.ToString();
        }

        Assert.That(System.Text.Json.Nodes.JsonNode.Parse(Run("stats"))!["sightings"]!.GetValue<int>(), Is.EqualTo(3));
        var explain = System.Text.Json.Nodes.JsonNode.Parse(Run("explain", "obs-mobspot-a9b4-1"))!;
        Assert.That(explain["sightingsList"]!.AsArray(), Has.Count.EqualTo(3));
        var fresh = System.Text.Json.Nodes.JsonNode.Parse(Run("new"))!;
        Assert.That(fresh["names"]![0]!["name"]!.GetValue<string>(), Is.EqualTo("Grievver"));
    }
}
