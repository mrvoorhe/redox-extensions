#nullable enable
using System;
using System.IO;
using System.Linq;
using NUnit.Framework;
using RedoxExtensions.Observer;
using RedoxExtensions.WorldRecording;

namespace RedoxExtensions.Tests.Observer;

/// <summary>observer.json: written by the Observer, read by the plugin for the lag line of /re worldrec status.</summary>
[TestFixture]
public class ReadStateTests
{
    private ObserverSandbox _sb = null!;

    [SetUp]
    public void SetUp() => _sb = new ObserverSandbox();

    [TearDown]
    public void TearDown() => _sb.Dispose();

    [Test]
    public void ThePluginSeesCaughtUpThenBehindThenCaughtUpAgain()
    {
        var file = _sb.SpoolFile("2026-12-08.4242.jsonl");
        Spool.Write(file, Spool.Session(4242), Spool.Sight(0x70000002, "Rexford"));
        using var db = _sb.OpenDb();
        var now = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);

        new Ingestor(db, _sb.Spool).IngestAll(false);
        ReadState.Write(_sb.Spool, db, now);
        var lag = ObserverLag.Read(_sb.Spool, file);
        Assert.That(lag.State, Is.EqualTo("caught-up"));
        Assert.That(lag.ObserverUpdatedUtc, Is.EqualTo(now));
        Assert.That(lag.Text(now.AddSeconds(7)), Is.EqualTo("caught up, Observer last read 7 s ago"));

        Spool.Append(file, Spool.Sight(0x70000001, "Wexley", 40) + "\n");
        lag = ObserverLag.Read(_sb.Spool, file);
        Assert.That(lag.State, Is.EqualTo("behind"));
        Assert.That(lag.UnreadBytes, Is.GreaterThan(0));

        new Ingestor(db, _sb.Spool).IngestAll(false);
        ReadState.Write(_sb.Spool, db, now.AddSeconds(1));
        Assert.That(ObserverLag.Read(_sb.Spool, file).State, Is.EqualTo("caught-up"));
        Assert.That(File.Exists(ReadState.PathIn(_sb.Spool) + ".tmp"), Is.False);
    }

    [Test]
    public void AFileTheObserverNeverReadIsBehindAndNoObserverJsonIsUnknown()
    {
        var file = _sb.SpoolFile("2026-12-08.77.jsonl");
        Spool.Write(file, Spool.Session(77));

        Assert.That(ObserverLag.Read(_sb.Spool, file).State, Is.EqualTo("unknown"));

        using var db = _sb.OpenDb();
        ReadState.Write(_sb.Spool, db, DateTime.UtcNow);
        var lag = ObserverLag.Read(_sb.Spool, file);
        Assert.That(lag.State, Is.EqualTo("behind"));
        Assert.That(lag.UnreadBytes, Is.EqualTo(new FileInfo(file).Length));
        Assert.That(lag.LastFileWrite, Is.Null);
    }

    [Test]
    public void BrokenJsonOrNoSpoolFileYet()
    {
        Assert.That(ObserverLag.Compute("{not json", "a.jsonl", 10).State, Is.EqualTo("unknown"));
        Assert.That(ObserverLag.Compute("""{"updated":"2026-12-08T12:00:00.000Z","files":{}}""", null, 0).State, Is.EqualTo("caught-up"));
        var lag = ObserverLag.Compute("""{"updated":"2026-12-08T12:00:00.000Z","lastFileWrite":"2026-12-08T11:59:00Z","files":{"a.jsonl":10}}""", "a.jsonl", 10);
        Assert.That(lag.State, Is.EqualTo("caught-up"));
        Assert.That(lag.LastFileWrite, Is.EqualTo("2026-12-08T11:59:00Z"));
    }
}

[TestFixture]
public class CoverageWriterTests
{
    private ObserverSandbox _sb = null!;

    [SetUp]
    public void SetUp() => _sb = new ObserverSandbox();

    [TearDown]
    public void TearDown() => _sb.Dispose();

    [Test]
    public void OneRowPerSquareWithTheLastDayAndNoIndoorCells()
    {
        var file = _sb.SpoolFile("2026-12-08.4242.jsonl");
        Spool.Write(file,
            Spool.Session(4242),
            Spool.Visit("DA55", Spool.Time(1), null, "[[3,4],[3,5]]", 2),
            Spool.Visit("DA55", Spool.Time(1), "2026-12-02T01:00:00.000Z", "[[3,4],[3,5],[4,5]]", 3),
            Spool.Visit("da56", "2026-11-30T01:00:00.000Z", "2026-11-30T02:00:00.000Z", "[[0,0]]", 4),
            """{"v":1,"type":"visit","t":"2026-12-01T18:30:05.000Z","lb":"01A3","indoor":true,"enter":"2026-12-01T18:30:05.000Z","leave":null,"cells":["01A3022B"],"grid":[]}""");
        using var db = _sb.OpenDb();
        new Ingestor(db, _sb.Spool).IngestAll(false);

        var json = System.Text.Json.Nodes.JsonNode.Parse(RedoxExtensions.Observer.Publishing.CoverageWriter.Render(db))!;

        var rows = json["squares"]!.AsArray().Select(r => r!.ToJsonString()).ToList();
        Assert.That(rows, Is.EqualTo(new[]
        {
            """["DA55",3,4,"2026-12-02"]""", """["DA55",3,5,"2026-12-02"]""", """["DA55",4,5,"2026-12-02"]""", """["DA56",0,0,"2026-11-30"]""",
        }));
    }
}
