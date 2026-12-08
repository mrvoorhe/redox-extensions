using System;
using System.IO;
using System.Linq;

using NUnit.Framework;

using RedoxExtensions.WorldRecording;

namespace RedoxExtensions.Tests.WorldRecording;

[TestFixture]
public class SpoolWriterTests
{
    private string _dir;
    private DateTime _now;
    private SpoolWriter _writer;

    [SetUp]
    public void SetUp()
    {
        this._dir = Path.Combine(Path.GetTempPath(), "worldrec-" + Guid.NewGuid().ToString("N"), "spool");
        this._now = new DateTime(2026, 12, 1, 18, 0, 0, DateTimeKind.Utc);
        // "Local time" is UTC+2 in the test so that the local date differs from the UTC date late in the day.
        this._writer = new SpoolWriter(this._dir, 4242, () => this._now, t => "START " + t.ToString("HH:mm"), t => t.AddHours(2));
    }

    [TearDown]
    public void TearDown()
    {
        var root = Path.GetDirectoryName(this._dir);
        if (Directory.Exists(root))
            Directory.Delete(root, true);
    }

    [Test]
    public void FileNameIsTheLocalDateAndPid()
    {
        Assert.That(this._writer.FileNameFor(new DateTime(2026, 12, 1, 23, 0, 0, DateTimeKind.Utc)), Is.EqualTo("2026-12-02.4242.jsonl"));
    }

    [Test]
    public void FirstWriteBeginsTheFileWithASessionStart()
    {
        this._writer.Append(new[] { "A", "B" });

        var lines = File.ReadAllLines(this._writer.CurrentFile);
        Assert.That(Path.GetFileName(this._writer.CurrentFile), Is.EqualTo("2026-12-01.4242.jsonl"));
        Assert.That(lines, Is.EqualTo(new[] { "START 18:00", "A", "B" }));
        Assert.That(this._writer.LastWriteUtc, Is.EqualTo(this._now));
    }

    [Test]
    public void ABatchThatBeginsWithAStartGetsNoExtraOne()
    {
        this._writer.Append(new[] { "MY START", "A" }, firstLineIsStart: true);

        Assert.That(File.ReadAllLines(this._writer.CurrentFile), Is.EqualTo(new[] { "MY START", "A" }));
    }

    [Test]
    public void LaterWritesAppendInOrderWithoutAnotherStart()
    {
        this._writer.Append(new[] { "A" });
        this._now = this._now.AddMinutes(5);
        this._writer.Append(new[] { "B" });

        Assert.That(File.ReadAllLines(this._writer.CurrentFile), Is.EqualTo(new[] { "START 18:00", "A", "B" }));
    }

    [Test]
    public void ANewLocalDayStartsANewFileWithAStart()
    {
        this._writer.Append(new[] { "A" });
        this._now = new DateTime(2026, 12, 1, 22, 30, 0, DateTimeKind.Utc); // 00:30 the next local day
        this._writer.Append(new[] { "B" });

        var files = Directory.GetFiles(this._dir).Select(Path.GetFileName).OrderBy(n => n).ToArray();
        Assert.That(files, Is.EqualTo(new[] { "2026-12-01.4242.jsonl", "2026-12-02.4242.jsonl" }));
        Assert.That(File.ReadAllLines(Path.Combine(this._dir, files[1])), Is.EqualTo(new[] { "START 22:30", "B" }));
        Assert.That(File.ReadAllLines(Path.Combine(this._dir, files[0])), Is.EqualTo(new[] { "START 18:00", "A" }));
    }

    [Test]
    public void FileIsReadableWhileTheWriterRuns()
    {
        this._writer.Append(new[] { "A" });
        using (var reader = new FileStream(this._writer.CurrentFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            Assert.That(reader.Length, Is.GreaterThan(0));
    }

    [Test]
    public void WritesNoBomAndUsesLineFeeds()
    {
        this._writer.Append(new[] { "é" });

        var bytes = File.ReadAllBytes(this._writer.CurrentFile);
        Assert.That(bytes[0], Is.EqualTo((byte)'S'));
        Assert.That(bytes, Does.Not.Contain((byte)'\r'));
        Assert.That(bytes.Last(), Is.EqualTo((byte)'\n'));
    }

    [Test]
    public void NoLinesJustBeginsTheFileWithAStart()
    {
        this._writer.Append(new string[0]);

        Assert.That(File.ReadAllLines(this._writer.CurrentFile), Is.EqualTo(new[] { "START 18:00" }));
    }
}
