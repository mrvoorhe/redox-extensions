namespace RedoxExtensions.Observer.Publishing;

/// <summary>Where the Observer's published and learned files live for one server.</summary>
public sealed class OverlayLayout
{
    /// <summary>Monster spawn spots (MonsterRecorder.md §5).  Outside atlas/ and geometry/, so no nav loader reads it.</summary>
    public const string MonsterFile = "monsters/spawns.observed.json";

    public static readonly string[] ObservedFiles =
    {
        "atlas/locations.observed.json", "atlas/portals.observed.json", "atlas/recalls.observed.json",
        "atlas/teleports.observed.json", "geometry/avoid.observed.json", MonsterFile,
    };

    public string MonoRoot { get; }
    public string Server { get; }

    public OverlayLayout(string monoRoot, string server)
    {
        MonoRoot = monoRoot;
        Server = server;
    }

    public string OverlayDir => Path.Combine(MonoRoot, "navdata", "overlay", Server);
    public string CommonDir => Path.Combine(MonoRoot, "navdata", "overlay", "common");
    public string LearnedDir => Path.Combine(MonoRoot, "navdata", "learned", Server);
    public string IgnorePath => Path.Combine(OverlayDir, "observed.ignore.json");
    public string DoorsPath => Path.Combine(LearnedDir, "doors.jsonl");
    public string PendingPath => Path.Combine(LearnedDir, "pending.json");
    public string ReportPath => Path.Combine(LearnedDir, "report.md");
    public string LogPath => Path.Combine(LearnedDir, "observer.log");

    /// <summary>Absolute path of an observed file given relative to the layer.</summary>
    public string FilePath(string rel) => Path.Combine(OverlayDir, rel.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>The same path relative to the mono repo root, with forward slashes (for git).</summary>
    public string RepoRelative(string rel) => $"navdata/overlay/{Server}/{rel}";
}
