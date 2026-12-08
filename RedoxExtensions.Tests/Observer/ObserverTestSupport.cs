#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using Microsoft.Data.Sqlite;
using RedoxExtensions.Observer;

namespace RedoxExtensions.Tests.Observer;

/// <summary>A temp folder with a spool/ and an observer.db path; deleted on dispose.</summary>
internal sealed class ObserverSandbox : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "obs-test-" + Guid.NewGuid().ToString("N"));
    public string Spool => Path.Combine(Root, "spool");
    public string DbPath => Path.Combine(Root, "observer.db");

    public ObserverSandbox()
    {
        Directory.CreateDirectory(Spool);
    }

    public string SpoolFile(string name) => Path.Combine(Spool, name);

    public SqliteConnection OpenDb() => ObserverDb.OpenWrite(DbPath, out _);

    public void Dispose()
    {
        try { Directory.Delete(Root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

internal static class Spool
{
    public const string FixtureName = "2026-12-01.4242.jsonl";

    public static string FixturePath => Path.Combine(AppContext.BaseDirectory, "Fixtures", "WorldRecorder", FixtureName);

    public static byte[] FixtureBytes => File.ReadAllBytes(FixturePath);

    public static string Time(int second) => $"2026-12-01T18:30:{second:00}.000Z";

    public static string Session(int pid, int second = 0) =>
        $"{{\"v\":1,\"type\":\"session\",\"t\":\"{Time(second)}\",\"event\":\"start\",\"recorder\":\"1.0.0\",\"pid\":{pid},\"server\":\"Test\"}}";

    public static string Sight(long id, string name, int second = 1, double x = 10) =>
        $"{{\"v\":1,\"type\":\"sight\",\"t\":\"{Time(second)}\",\"id\":{id},\"wcid\":500,\"name\":\"{name}\",\"class\":\"Npc\"," +
        $"\"at\":{{\"cell\":\"01A3027D\",\"x\":{x.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"y\":2.00,\"z\":0.00}},\"heading\":10.00}}";

    public static string Visit(string lb, string enter, string? leave, string grid, int second) =>
        $"{{\"v\":1,\"type\":\"visit\",\"t\":\"{Time(second)}\",\"lb\":\"{lb}\",\"indoor\":false,\"enter\":\"{enter}\"," +
        $"\"leave\":{(leave == null ? "null" : "\"" + leave + "\"")},\"cells\":[],\"grid\":{grid}}}";

    public static void Write(string path, params string[] lines) =>
        File.WriteAllText(path, string.Concat(Array.ConvertAll(lines, l => l + "\n")), new UTF8Encoding(false));

    public static void Append(string path, string text)
    {
        using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        var bytes = new UTF8Encoding(false).GetBytes(text);
        fs.Write(bytes, 0, bytes.Length);
    }
}

internal static class DbDump
{
    private static readonly string[] Tables =
        { "session", "sighting", "visit", "teleport", "use_event", "use_item", "cast_event", "entity", "verdict" };

    /// <summary>All data tables as text: rows keyed by spool file name instead of ids, so two databases built in a
    /// different order compare equal.  spool_progress contributes name, hash, offset and counters.</summary>
    public static string Dump(SqliteConnection db)
    {
        var sb = new StringBuilder();
        foreach (var t in Tables)
        {
            sb.AppendLine("== " + t);
            using var c = db.CreateCommand();
            var hasFile = t != "entity" && t != "verdict";
            c.CommandText = hasFile
                ? $"SELECT p.name AS file, x.* FROM \"{t}\" x JOIN spool_progress p ON p.id = x.file_id ORDER BY p.name, x.id"
                : $"SELECT * FROM \"{t}\" ORDER BY id";
            using var r = c.ExecuteReader();
            while (r.Read())
            {
                for (var i = 0; i < r.FieldCount; i++)
                {
                    var n = r.GetName(i);
                    if (n == "id" || n == "file_id") continue;
                    sb.Append(n).Append('=').Append(r.IsDBNull(i) ? "null" : Convert.ToString(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)).Append(';');
                }

                sb.AppendLine();
            }
        }

        sb.AppendLine("== spool_progress");
        using (var c = db.CreateCommand())
        {
            c.CommandText = "SELECT name, first_line_hash, byte_offset, lines, skipped_unknown, skipped_malformed FROM spool_progress ORDER BY name";
            using var r = c.ExecuteReader();
            while (r.Read())
                sb.AppendLine($"{r.GetString(0)} {r.GetString(1)} {r.GetInt64(2)} {r.GetInt64(3)} {r.GetInt64(4)} {r.GetInt64(5)}");
        }

        return sb.ToString();
    }

    public static long Count(SqliteConnection db, string table) => ObserverDb.Count(db, table);
}

/// <summary>A real `dotnet RedoxExtensions.Observer.dll ...` process.  Killed on dispose.</summary>
internal sealed class ObserverProcess : IDisposable
{
    private readonly Process _process;
    private readonly StringBuilder _output = new();

    public static string DllPath => Path.Combine(AppContext.BaseDirectory, "RedoxExtensions.Observer.dll");

    /// <summary>Every test Observer gets a throw-away mono root (flag and environment), so none can resolve, publish
    /// to or commit in the real repo.</summary>
    public static string FakeMonoRoot { get; } = Path.Combine(Path.GetTempPath(), "obs-test-mono-" + Guid.NewGuid().ToString("N"));

    public ObserverProcess(params string[] args)
    {
        Directory.CreateDirectory(Path.Combine(FakeMonoRoot, "navdata"));
        Directory.CreateDirectory(Path.Combine(FakeMonoRoot, "meta-tools"));
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add(DllPath);
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (Array.IndexOf(args, "--mono-root") < 0)
        {
            psi.ArgumentList.Add("--mono-root");
            psi.ArgumentList.Add(FakeMonoRoot);
        }

        psi.Environment["REDOX_MONO_ROOT"] = FakeMonoRoot;
        _process = new Process { StartInfo = psi };
        _process.OutputDataReceived += (_, e) => { if (e.Data != null) lock (_output) _output.AppendLine(e.Data); };
        _process.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (_output) _output.AppendLine(e.Data); };
        _process.Start();
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
    }

    public bool HasExited => _process.HasExited;

    public string Output
    {
        get { lock (_output) return _output.ToString(); }
    }

    /// <summary>Exit code, or null when it did not exit in time.</summary>
    public int? WaitForExit(TimeSpan timeout)
    {
        if (!_process.WaitForExit((int)timeout.TotalMilliseconds)) return null;
        _process.WaitForExit(); // flush the output handlers
        return _process.ExitCode;
    }

    public static (int? Code, string Output) Run(TimeSpan timeout, params string[] args)
    {
        using var p = new ObserverProcess(args);
        var code = p.WaitForExit(timeout);
        return (code, p.Output);
    }

    public void Dispose()
    {
        try { if (!_process.HasExited) _process.Kill(true); } catch (InvalidOperationException) { }
        _process.Dispose();
    }
}
