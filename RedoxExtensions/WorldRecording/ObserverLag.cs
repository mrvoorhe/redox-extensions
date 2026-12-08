using System;
using System.Globalization;
using System.IO;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RedoxExtensions.WorldRecording;

/// <summary>
/// How far behind this client's spool file the Observer is, from the Observer's <c>&lt;spool&gt;/observer.json</c>
/// (see Feature-WorldRecorder.md).  Tells "the Observer hasn't read it yet" from "the NPC isn't there" when a
/// <c>rectl nav find</c> comes up empty.
/// </summary>
public sealed class ObserverLag
{
    public const string FileName = "observer.json";

    /// <summary>caught-up, behind, unknown (no or unreadable observer.json).</summary>
    public string State { get; private set; }

    /// <summary>Bytes of this client's spool file the Observer has not read.</summary>
    public long UnreadBytes { get; private set; }

    /// <summary>When the Observer last wrote observer.json.</summary>
    public DateTime? ObserverUpdatedUtc { get; private set; }

    /// <summary>When the Observer last wrote the observed overlay files (null = never).</summary>
    public string LastFileWrite { get; private set; }

    /// <param name="json">observer.json's text, or null when there is none.</param>
    /// <param name="spoolFileName">This client's spool file name (no folder), or null when it has written nothing.</param>
    /// <param name="spoolSize">That file's length in bytes.</param>
    public static ObserverLag Compute(string json, string spoolFileName, long spoolSize)
    {
        var lag = new ObserverLag { State = "unknown" };
        if (string.IsNullOrEmpty(json))
            return lag;
        JObject root;
        try
        {
            root = JsonConvert.DeserializeObject<JObject>(json, new JsonSerializerSettings { DateParseHandling = DateParseHandling.None });
        }
        catch (JsonException)
        {
            return lag;
        }

        if (root == null)
            return lag;
        DateTime updated;
        if (DateTime.TryParse((string)root["updated"], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out updated))
            lag.ObserverUpdatedUtc = updated;
        lag.LastFileWrite = root["lastFileWrite"] != null && root["lastFileWrite"].Type == JTokenType.String ? (string)root["lastFileWrite"] : null;

        long offset = 0;
        var files = root["files"] as JObject;
        if (spoolFileName != null && files != null && files[spoolFileName] != null && files[spoolFileName].Type == JTokenType.Integer)
            offset = (long)files[spoolFileName];
        lag.UnreadBytes = spoolFileName == null ? 0 : Math.Max(0, spoolSize - offset);
        lag.State = lag.UnreadBytes > 0 ? "behind" : "caught-up";
        return lag;
    }

    /// <summary>Reads observer.json next to <paramref name="spoolFile"/> (any IO error = unknown).</summary>
    public static ObserverLag Read(string spoolDirectory, string spoolFile)
    {
        string json = null;
        long size = 0;
        try
        {
            var path = Path.Combine(spoolDirectory, FileName);
            if (File.Exists(path))
                json = File.ReadAllText(path);
            if (spoolFile != null && File.Exists(spoolFile))
                size = new FileInfo(spoolFile).Length;
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return Compute(json, spoolFile == null ? null : Path.GetFileName(spoolFile), size);
    }

    public string Text(DateTime nowUtc)
    {
        if (this.State == "unknown")
            return "unknown (no observer.json from the Observer yet)";
        var age = this.ObserverUpdatedUtc.HasValue
            ? ", Observer last read " + Math.Max(0, (nowUtc - this.ObserverUpdatedUtc.Value).TotalSeconds).ToString("0", CultureInfo.InvariantCulture) + " s ago"
            : string.Empty;
        return this.State == "behind"
            ? "behind, " + this.UnreadBytes + " bytes of this client's spool unread" + age
            : "caught up" + age;
    }
}
