using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace RedoxExtensions.WorldRecording;

/// <summary>
/// Appends spool lines to <c>&lt;dir&gt;/YYYY-MM-DD.&lt;pid&gt;.jsonl</c> (the local date).  A new day starts a new
/// file whose first line is a session <c>start</c>.  Each batch is appended and flushed; the file is shared for
/// reading while it is open.  Not thread-safe.
/// </summary>
public sealed class SpoolWriter
{
    private readonly string _directory;
    private readonly int _pid;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<DateTime, DateTime> _toLocal;
    private readonly Func<DateTime, string> _startLine;
    private string _currentName;

    /// <param name="startLine">Builds the session start line (given the UTC time) written first in every new file.</param>
    public SpoolWriter(string directory, int pid, Func<DateTime> utcNow, Func<DateTime, string> startLine, Func<DateTime, DateTime> toLocal = null)
    {
        this._directory = directory;
        this._pid = pid;
        this._utcNow = utcNow;
        this._startLine = startLine;
        this._toLocal = toLocal ?? (t => t.ToLocalTime());
    }

    public string Directory => this._directory;

    /// <summary>The file written to last, or null before the first write.</summary>
    public string CurrentFile => this._currentName == null ? null : Path.Combine(this._directory, this._currentName);

    public DateTime? LastWriteUtc { get; private set; }

    public string FileNameFor(DateTime utc) => this._toLocal(utc).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "." + this._pid.ToString(CultureInfo.InvariantCulture) + ".jsonl";

    /// <summary>
    /// Appends the lines.  When this opens a new file (the first write, or a new local day) a session start line goes
    /// first, unless <paramref name="firstLineIsStart"/> says the batch begins with one.  With no lines it only makes
    /// sure the file has begun.
    /// </summary>
    public void Append(IList<string> lines, bool firstLineIsStart = false)
    {
        var now = this._utcNow();
        var name = this.FileNameFor(now);
        var text = new StringBuilder();
        var newFile = name != this._currentName;
        if (newFile && !firstLineIsStart)
            text.Append(this._startLine(now)).Append('\n');
        foreach (var line in lines)
            text.Append(line).Append('\n');
        if (text.Length == 0)
            return;

        System.IO.Directory.CreateDirectory(this._directory);
        var path = Path.Combine(this._directory, name);
        using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read))
        {
            var bytes = new UTF8Encoding(false).GetBytes(text.ToString());
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush();
        }

        this._currentName = name;
        this.LastWriteUtc = now;
    }
}
