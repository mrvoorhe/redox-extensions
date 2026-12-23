#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using RedoxExtensions.Observer;
using RedoxExtensions.Observer.Analysis;
using RedoxExtensions.Observer.Publishing;
using RedoxExtensions.Tests.Observer.Publishing;

namespace RedoxExtensions.Tests.Observer;

/// <summary>
/// The Observer's cost under a synthetic feed (<see cref="SyntheticSpool"/>) through its real loop, spool reader, database
/// and publisher, on a clock the test moves.  Monster recording was turned off in 2026-12 because every pass worked
/// through all history.  These hold the opposite: the cost follows what is new.  They count work and allocations, which
/// are the same on every machine; the time limits are only there to catch a disaster.
/// </summary>
[TestFixture]
public class ObserverPerformanceTests
{
    private PubSandbox _sb = null!;
    private SqliteConnection _db = null!;
    private string _spool = "";
    private int _worldPasses;

    [SetUp]
    public void SetUp()
    {
        _sb = new PubSandbox(git: false) { Now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc) };
        _spool = Path.Combine(_sb.Root, "spool");
        Directory.CreateDirectory(_spool);
        _sb.Options.SpoolDir = _spool;
        _sb.Services.Publisher = _sb.Publisher;
        _sb.Services.Today = () => _sb.Now;
        _worldPasses = 0;
        _sb.Services.BuildPlan = (_, _, _) => { _worldPasses++; return new PublishPlan { Server = "ilt" }; };
        _db = ObserverDb.OpenWrite(_sb.DbPath, out _);
    }

    [TearDown]
    public void TearDown()
    {
        _db.Dispose();
        _sb.Dispose();
    }

    private ObserverLoop Loop(Func<bool>? client = null) => new(_sb.Options, _sb.Services, _db, client ?? (() => true));

    private void Run(SyntheticSpool feed, ObserverLoop loop, TimeSpan time, TimeSpan step, Action? each = null)
    {
        for (var t = TimeSpan.Zero; t < time; t += step)
        {
            feed.Advance(step);
            _sb.Now = feed.Now;
            loop.Step(false);
            each?.Invoke();
        }
    }

    private long Count(string sql) => (long)ObserverDb.Scalar(_db, sql)!;

    private sealed record Cost(MobUpdate Update, int Files, long Kilobytes, double Ms);

    /// <summary>One pass over the same amount of new data (30 minutes of four clients), measured.</summary>
    private Cost Measure(SyntheticSpool feed)
    {
        feed.Advance(TimeSpan.FromMinutes(30));
        _sb.Now = feed.Now;
        var written = 0;
        var ingest = new Ingestor(_db, _spool);
        var alloc = GC.GetTotalAllocatedBytes(true);
        var sw = Stopwatch.StartNew();
        ingest.IngestAll(false);
        written = _sb.Publisher.Apply(_sb.Options, _db, new PublishPlan(), CommitMode.Never, world: false).Written.Count;
        return new Cost(_sb.Publisher.Monsters.LastUpdate, written, (GC.GetTotalAllocatedBytes(true) - alloc) / 1024, sw.Elapsed.TotalMilliseconds);
    }

    /// <summary>History put in through the same path, in big steps.</summary>
    private void Fill(SyntheticSpool feed, long mobs)
    {
        var ingest = new Ingestor(_db, _spool);
        while (feed.Mobs < mobs)
        {
            feed.Advance(TimeSpan.FromHours(6));
            _sb.Now = feed.Now;
            ingest.IngestAll(false);
            _sb.Publisher.Apply(_sb.Options, _db, new PublishPlan(), CommitMode.Never, world: false);
        }
    }

    [TestCase(30_000, 300_000)]
    [TestCase(100_000, 1_000_000, Explicit = true, Reason = "a minute or so")]
    public void APassCostsTheSameWithTenTimesTheHistory(int little, int much)
    {
        // Few enough hunted points that their position samples are full before the first measurement.
        var feed = new SyntheticSpool(_spool, _sb.Now, huntLandblocks: 6);
        Fill(feed, little);
        Measure(feed);
        var before = Measure(feed);
        Fill(feed, much);
        Measure(feed);
        var after = Measure(feed);
        TestContext.Out.WriteLine($"history {little}: {before.Update.Sightings} new, {before.Update.SpotsLoaded} spots loaded, {before.Files} files, {before.Kilobytes} KB, {before.Ms:0} ms");
        TestContext.Out.WriteLine($"history {much}: {after.Update.Sightings} new, {after.Update.SpotsLoaded} spots loaded, {after.Files} files, {after.Kilobytes} KB, {after.Ms:0} ms");

        Assert.That(after.Update.Sightings, Is.EqualTo(before.Update.Sightings).Within(20));
        Assert.That(after.Update.SpotsLoaded, Is.LessThan(before.Update.SpotsLoaded * 1.3));
        Assert.That(after.Update.SpotsSaved, Is.LessThan(before.Update.SpotsSaved * 1.3));
        Assert.That(after.Files, Is.LessThan(before.Files * 1.3 + 2));
        Assert.That(after.Kilobytes, Is.LessThan(before.Kilobytes * 1.5));
        Assert.That(after.Ms, Is.LessThan(10_000));
    }

    [Test]
    public void AMonsterFarmedForWeeksAddsNoSpotsAndWritesOneFile()
    {
        var feed = new SyntheticSpool(_spool, _sb.Now) { HuntPerMinute = 0 };
        Fill(feed, 100_000);
        var cost = Measure(feed);
        Assert.That(Count("SELECT COUNT(*) FROM mob_spot"), Is.EqualTo(24));
        Assert.That(Count("SELECT MAX(length(state)) FROM mob_spot"), Is.LessThan(16_000), "a spot seen thousands of times stays small");
        Assert.That(cost.Update.Landblocks, Is.EqualTo(2));
        Assert.That(cost.Files, Is.EqualTo(2));
        Assert.That(cost.Kilobytes, Is.LessThan(60_000));
    }

    [Test]
    public void ADayOfFourClientsThroughTheLoop()
    {
        var feed = new SyntheticSpool(_spool, _sb.Now);
        var loop = Loop();
        var passes = 0;
        var log = ObserverMeta.LastMobPass;
        string? last = null;
        var alloc = GC.GetTotalAllocatedBytes(true);
        var sw = Stopwatch.StartNew();
        var steps = 0;
        Run(feed, loop, TimeSpan.FromHours(24), TimeSpan.FromSeconds(10), () =>
        {
            steps++;
            var now = ObserverMeta.Get(_db, log);
            if (now != last) passes++;
            last = now;
        });
        var mb = (GC.GetTotalAllocatedBytes(true) - alloc) / 1048576;
        TestContext.Out.WriteLine($"{feed.Mobs} sightings, {feed.Files} files, {steps} reads, {passes} passes, {sw.Elapsed.TotalSeconds:0.0} s, {mb} MB (the feed's own work included)");

        loop.Step(true);
        Assert.That(_worldPasses, Is.InRange(40, 50), "steady data must not hold the passes back");
        Assert.That(passes, Is.InRange(40, 50), "every 30 minutes");
        Assert.That(Count("SELECT COUNT(*) FROM mob_sighting"), Is.EqualTo(feed.Mobs));
        Assert.That(Count("SELECT SUM(sightings) FROM mob_spot"), Is.EqualTo(feed.Mobs), "every sighting is in a spot");
        Assert.That(Count("SELECT COUNT(*) FROM mob_dirty"), Is.Zero);
        Assert.That(MobSpotStore.LoadSpots(_db).Count, Is.InRange(3300, 3900), "24 farm points and 3600 hunted ones, some in reach of each other");
        Assert.That(sw.Elapsed, Is.LessThan(TimeSpan.FromMinutes(3)));
    }

    [Test]
    public void OnlyFilesThatGrewAreOpened()
    {
        for (var i = 0; i < 80; i++) Spool.Write(Path.Combine(_spool, $"2026-12-01.{i}.jsonl"), Spool.Session(i));
        var ingest = new Ingestor(_db, _spool);
        Assert.That(ingest.IngestAll(false).FilesOpened, Is.EqualTo(80));
        Assert.That(ingest.IngestAll(false).FilesOpened, Is.Zero);
        Spool.Append(Path.Combine(_spool, "2026-12-01.7.jsonl"), Spool.Sight(1, "Rexford") + "\n");
        var r = ingest.IngestAll(false);
        Assert.That((r.FilesOpened, r.Records), Is.EqualTo((1, 1L)));

        // A line still being written is looked at again until it is whole.
        Spool.Append(Path.Combine(_spool, "2026-12-01.8.jsonl"), Spool.Sight(2, "Wexley")[..30]);
        Assert.That(ingest.IngestAll(false).FilesOpened, Is.EqualTo(1));
        Assert.That(ingest.IngestAll(false).FilesOpened, Is.EqualTo(1));
        Spool.Append(Path.Combine(_spool, "2026-12-01.8.jsonl"), Spool.Sight(2, "Wexley")[30..] + "\n");
        Assert.That(ingest.IngestAll(false).Records, Is.EqualTo(1));
        Assert.That(ingest.IngestAll(false).FilesOpened, Is.Zero);
    }

    [Test]
    public void ClientsAreLookedForEveryTenSecondsNotEveryRead()
    {
        var asked = 0;
        var loop = Loop(() => { asked++; return true; });
        for (var i = 0; i < 100; i++)
        {
            _sb.Now += TimeSpan.FromSeconds(1);
            loop.Step(false);
        }

        Assert.That(asked, Is.InRange(9, 11));
    }

    [Test]
    public void MonstersAloneDontRerunTheNpcAnalysis()
    {
        var file = Path.Combine(_spool, "2026-12-01.1.jsonl");
        string Mob(int id) => $"{{\"v\":2,\"type\":\"mob\",\"t\":\"2026-12-01T00:00:00.000Z\",\"id\":{id},\"name\":\"Drudge\",\"at\":{{\"cell\":\"A9B40022\",\"x\":100,\"y\":30,\"z\":40}},\"still\":true}}";
        Spool.Write(file, Spool.Session(1), Mob(1));
        var loop = Loop();
        void Later() { _sb.Now += TimeSpan.FromMinutes(31); loop.Step(false); }
        Later(); // read
        Later(); // quiet since: analysed
        Assert.That(_worldPasses, Is.EqualTo(1));
        Spool.Append(file, Mob(2) + "\n");
        Later();
        Later();
        Assert.That(_worldPasses, Is.EqualTo(1));
        Assert.That(Count("SELECT SUM(sightings) FROM mob_spot"), Is.EqualTo(2));
        Spool.Append(file, Spool.Sight(5, "Rexford") + "\n");
        Later();
        Later();
        Assert.That(_worldPasses, Is.EqualTo(2));
    }

    [Test]
    public void ARefreshRunsAPassInsideTheGapAndANewLoopPicksUpWhatWasLeft()
    {
        var feed = new SyntheticSpool(_spool, _sb.Now);
        var loop = Loop();
        Run(feed, loop, TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(10));
        Assert.That(Ingestor.HasPendingMobWork(_db), Is.True, "held back by the gap");
        loop.Step(true);
        Assert.That(Ingestor.HasPendingMobWork(_db), Is.False);

        Run(feed, loop, TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(10));
        var next = Loop(); // as after a crash
        _sb.Now += TimeSpan.FromMinutes(1);
        next.Step(false);
        Assert.That(Count("SELECT SUM(sightings) FROM mob_spot"), Is.EqualTo(feed.Mobs));
    }

    [Test]
    public void TheLoopEndsWhenNoClientRuns()
    {
        var alive = true;
        var loop = Loop(() => alive);
        Assert.That(loop.Step(false).Exit, Is.False);
        alive = false;
        _sb.Now += TimeSpan.FromMinutes(1);
        Assert.That(loop.Step(false).Exit, Is.False);
        _sb.Now += TimeSpan.FromMinutes(15);
        Assert.That(loop.Step(false).Exit, Is.True);
    }
}
