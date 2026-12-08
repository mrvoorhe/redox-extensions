using System.Text.RegularExpressions;

namespace RedoxExtensions.Observer.Publishing;

/// <summary>Lets a repeating log line through only when its text changes or an interval has passed since it was last let
/// through.  Digits-and-colon timestamps inside the text are ignored when comparing, so "last commit 03:01:51Z is under
/// 24 h old" counts as one reason.  The clock is injectable for tests.</summary>
public sealed class RepeatFilter
{
    private static readonly Regex Stamp = new(@"\d{4}-\d{2}-\d{2}[ T]\d{2}:\d{2}(:\d{2})?(\.\d+)?Z?", RegexOptions.Compiled);

    private readonly TimeSpan _interval;
    private readonly Func<DateTime> _now;
    private string? _last;
    private DateTime _lastAt;

    public RepeatFilter(TimeSpan interval, Func<DateTime>? now = null)
    {
        _interval = interval;
        _now = now ?? (() => DateTime.UtcNow);
    }

    public bool ShouldLog(string text)
    {
        var key = Stamp.Replace(text, "<time>");
        var now = _now();
        if (key == _last && now - _lastAt < _interval) return false;
        _last = key;
        _lastAt = now;
        return true;
    }
}

/// <summary>Sums up the routine "ingested N records" results of the run loop into one line per interval.  A pass with
/// unknown or malformed lines is reported at once (with whatever was pending); <see cref="Flush"/> reports the rest on exit.</summary>
public sealed class IngestSummary
{
    private readonly TimeSpan _interval;
    private readonly Func<DateTime> _now;
    private long _records, _unknown, _malformed;
    private int _passes;
    private DateTime _since;

    public IngestSummary(TimeSpan interval, Func<DateTime>? now = null)
    {
        _interval = interval;
        _now = now ?? (() => DateTime.UtcNow);
    }

    /// <summary>Adds one pass; returns the line to log, or null while the pass is only being counted.</summary>
    public string? Add(long records, long unknown, long malformed)
    {
        if (records + unknown + malformed == 0) return null;
        var now = _now();
        if (_passes == 0) _since = now;
        _records += records;
        _unknown += unknown;
        _malformed += malformed;
        _passes++;
        return unknown + malformed > 0 || now - _since >= _interval ? Flush() : null;
    }

    public string? Flush()
    {
        if (_passes == 0) return null;
        var line = $"ingested {_records} records in {_passes} {(_passes == 1 ? "pass" : "passes")} ({_unknown} unknown, {_malformed} malformed skipped)";
        _records = _unknown = _malformed = _passes = 0;
        return line;
    }
}
