using System.Text;

namespace RedoxExtensions.Observer.Publishing;

/// <summary>Console plus an append-only log file (<c>learned/&lt;server&gt;/observer.log</c>), because <c>run</c> has no
/// console when a client launches it.  Rolls to <c>observer.log.1</c> at about 5 MB.  The file is per thread, so
/// in-process tests that run side by side do not write into each other's logs.</summary>
public static class ObserverLog
{
    public const long RollBytes = 5 * 1024 * 1024;

    [ThreadStatic] private static string? _file;

    public static string? File => _file;

    /// <summary>Sets (or with null clears) the log file of the calling thread.  Returns the previous value.</summary>
    public static string? Configure(string? file)
    {
        var old = _file;
        _file = file;
        return old;
    }

    public static void Write(string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}";
        try { Console.Out.WriteLine(line); } catch (IOException) { }
        var path = _file;
        if (path == null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var info = new FileInfo(path);
            if (info.Exists && info.Length >= RollBytes)
                System.IO.File.Move(path, path + ".1", true);
            System.IO.File.AppendAllText(path, line + "\n", new UTF8Encoding(false));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
