using System.Globalization;
using RedoxExtensions.Nav;

namespace RedoxExtensions.Observer;

public sealed class UsageException : Exception
{
    public UsageException(string message) : base(message) { }
}

/// <summary>Command line plus resolved configuration (flags > navdata/local.json > defaults), see
/// docs/design/Feature-WorldRecorder.md.</summary>
public sealed class ObserverOptions
{
    public const string DefaultMutexName = "Global\\RedoxWorldObserver";

    public string Command { get; set; } = "";
    public List<string> Positionals { get; } = new();

    // Flags as given.
    public string? SpoolDir { get; set; }
    public string? MonoRoot { get; set; }

    /// <summary>True when <see cref="MonoRoot"/> came from <c>--mono-root</c> or <c>REDOX_MONO_ROOT</c>.  A root found
    /// by walking up from the exe folder is good enough for reading, but the commands that write (run, publish,
    /// rebuild, analyse) refuse it: a build or test folder inside a repo must never publish into that repo.</summary>
    public bool MonoRootExplicit { get; set; }
    public string? DbPath { get; set; }
    public string? Server { get; set; }
    public string MutexName { get; set; } = DefaultMutexName;
    public double IdleMinutes { get; set; } = 15;
    public string ClientProcess { get; set; } = "acclient";
    public int DebounceMs { get; set; } = 5000;

    /// <summary>`run`: the least time between two reads of the spool.  Clients append about every second while monsters
    /// are recorded; a `refresh` does not wait for it.</summary>
    public int IngestGapMs { get; set; } = 2000;

    /// <summary>`run`: the least time between two analysis passes.  The NPC and portal analysis re-reads its whole
    /// history each time.  The first pass
    /// and the final one at idle exit are not held back, nor is a pass asked for with `refresh`.</summary>
    public double MinAnalysisSeconds { get; set; } = 1800;

    /// <summary>`refresh`: how long to wait for the running Observer's answer.</summary>
    public double TimeoutSeconds { get; set; } = 600;
    public double PollSeconds { get; set; } = 30;
    public bool DryRun { get; set; }
    public bool NoCommit { get; set; }

    // From local.json (observerAutocommit).
    public bool AutoCommit { get; set; } = true;

    public string StopEventName => MutexName + ".Stop";

    public List<string> Warnings { get; } = new();

    private static readonly HashSet<string> ValueOptions = new(StringComparer.Ordinal)
    {
        "--spool", "--mono-root", "--db", "--server", "--mutex-name", "--idle-minutes", "--client-process",
        "--debounce-ms", "--ingest-gap-ms", "--min-analysis-seconds", "--poll-seconds", "--timeout",
    };

    private static readonly HashSet<string> FlagOptions = new(StringComparer.Ordinal) { "--dry-run", "--no-commit" };

    public static ObserverOptions Parse(string[] args)
    {
        var o = new ObserverOptions();
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                if (FlagOptions.Contains(a))
                {
                    if (a == "--dry-run") o.DryRun = true;
                    else o.NoCommit = true;
                    continue;
                }

                if (!ValueOptions.Contains(a))
                    throw new UsageException($"unknown option {a}");
                if (i + 1 >= args.Length)
                    throw new UsageException($"{a} needs a value");
                var v = args[++i];
                switch (a)
                {
                    case "--spool": o.SpoolDir = v; break;
                    case "--mono-root": o.MonoRoot = v; o.MonoRootExplicit = true; break;
                    case "--db": o.DbPath = v; break;
                    case "--server": o.Server = v; break;
                    case "--mutex-name":
                        if (v.Length == 0) throw new UsageException("--mutex-name is empty");
                        o.MutexName = v;
                        break;
                    case "--client-process": o.ClientProcess = v; break;
                    case "--idle-minutes": o.IdleMinutes = ParseNumber(a, v); break;
                    case "--poll-seconds":
                        o.PollSeconds = ParseNumber(a, v);
                        if (o.PollSeconds <= 0) throw new UsageException("--poll-seconds must be positive");
                        break;
                    case "--debounce-ms": o.DebounceMs = (int)ParseNumber(a, v); break;
                    case "--ingest-gap-ms": o.IngestGapMs = (int)ParseNumber(a, v); break;
                    case "--min-analysis-seconds": o.MinAnalysisSeconds = ParseNumber(a, v); break;
                    case "--timeout": o.TimeoutSeconds = ParseNumber(a, v); break;
                }
            }
            else if (o.Command.Length == 0)
            {
                o.Command = a;
            }
            else
            {
                o.Positionals.Add(a);
            }
        }

        if (o.Command.Length == 0)
            throw new UsageException("no command");
        return o;
    }

    private static double ParseNumber(string option, string value)
    {
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) || d < 0 || double.IsInfinity(d))
            throw new UsageException($"{option}: '{value}' is not a non-negative number");
        return d;
    }

    /// <summary>Fills SpoolDir, MonoRoot, DbPath, Server and AutoCommit that the flags left open.</summary>
    public void Resolve(Func<string, string?> getEnv, string exeDir, Func<Func<string, string?>, string?>? findMonoRoot = null)
    {
        findMonoRoot ??= env => NavDataLocator.FindMonoRoot(env);
        if (string.IsNullOrEmpty(MonoRoot))
        {
            var fromEnv = getEnv("REDOX_MONO_ROOT");
            if (!string.IsNullOrEmpty(fromEnv))
            {
                MonoRoot = fromEnv;
                MonoRootExplicit = true;
            }
            else
            {
                MonoRoot = findMonoRoot(getEnv);
            }
        }

        var local = NavDataLocator.ReadLocal(MonoRoot, File.Exists, Warnings);

        if (string.IsNullOrEmpty(Server)) Server = getEnv("REDOX_NAV_SERVER");
        if (string.IsNullOrEmpty(Server)) Server = local.GetValueOrDefault("server");
        if (string.IsNullOrEmpty(Server)) Server = "ilt";

        if (string.IsNullOrEmpty(SpoolDir)) SpoolDir = local.GetValueOrDefault("observerspool");
        if (string.IsNullOrEmpty(SpoolDir))
            SpoolDir = Path.GetFullPath(Path.Combine(exeDir, "..", "WorldRecorder", "spool"));

        if (string.IsNullOrEmpty(DbPath)) DbPath = local.GetValueOrDefault("observerdb");
        if (string.IsNullOrEmpty(DbPath) && !string.IsNullOrEmpty(MonoRoot))
            DbPath = Path.Combine(MonoRoot, "navdata", "learned", Server, "observer.db");

        AutoCommit = local.GetValueOrDefault("observerautocommit") != "false";
    }
}
