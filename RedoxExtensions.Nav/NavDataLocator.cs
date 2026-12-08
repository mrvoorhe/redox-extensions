using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RedoxExtensions.Nav;

public sealed class NavDataOptions
{
    public string? NavDataDir { get; init; }
    public string? OverlayDir { get; init; }
    public string? Server { get; init; }
    public bool UseLearned { get; init; } = true;
    public bool StrictLock { get; init; }

    internal bool? Windows { get; init; }
    internal string? MonoRoot { get; init; }
    internal Func<string, bool>? DirExists { get; init; }
    internal Func<string, bool>? FileExists { get; init; }
}

public enum NavDataState { Ok, IdMismatch, NotInstalled, Subset }

public sealed record OverlayLayer(string Name, string Dir);

public sealed record NavDataLocation(
    string? Dir, string Source, string? NavDataId, string? LockId, NavDataState State,
    string Mode,
    IReadOnlyList<string>? Landblocks,
    string Server, string? OverlayDir,
    IReadOnlyList<OverlayLayer> Layers,
    IReadOnlyList<string> Warnings)
{
    public string StateName => State switch
    {
        NavDataState.Ok => "ok",
        NavDataState.IdMismatch => "id-mismatch",
        NavDataState.NotInstalled => "not-installed",
        _ => "subset",
    };

    public JsonObject ToJson()
    {
        var layers = new JsonArray { "base" };
        foreach (var layer in Layers)
            layers.Add(layer.Name);

        var counts = new JsonObject();
        foreach (var (key, value) in NavDataLocator.OverlayCounts(OverlayDir, Server))
            counts[key] = value;

        // Only present when the World Observer has written something, so the shape is unchanged without it.
        var observed = new JsonObject();
        foreach (var (key, value) in NavDataLocator.OverlayObservedCounts(OverlayDir, Server))
            if (value > 0)
                observed[key] = value;

        var json = new JsonObject
        {
            ["navDataDir"] = Dir,
            ["source"] = Source,
            ["navDataId"] = NavDataId,
            ["lockId"] = LockId,
            ["state"] = StateName,
            ["mode"] = State == NavDataState.NotInstalled ? null : Mode,
            ["server"] = Server,
            ["overlayDir"] = OverlayDir,
            ["layers"] = layers,
            ["overlayCounts"] = counts,
            ["warnings"] = new JsonArray(Warnings.Select(w => (JsonNode)w).ToArray()),
        };
        if (observed.Count > 0)
            json["overlayObserved"] = observed;
        return json;
    }
}

public sealed class NavDataException : Exception
{
    public NavDataException(string message) : base(message) { }
}

public static class NavDataLocator
{
    public const string LockFile = "navdata/navdata.lock.json";
    private const string WindowsDefaultDir = "C:\\Games\\RynthCore\\NavData";

    private static readonly string[] OverlayKinds =
        { "avoid", "links", "locations", "portals", "recalls", "townnet", "teleports" };

    public static NavDataLocation Resolve(NavDataOptions options, Func<string, string?> getEnv, out string why)
    {
        var windows = options.Windows ?? OperatingSystem.IsWindows();
        var dirExists = options.DirExists ?? Directory.Exists;
        var fileExists = options.FileExists ?? File.Exists;
        var monoRoot = options.MonoRoot ?? FindMonoRoot(getEnv, dirExists);
        var trail = new List<string>();
        var warnings = new List<string>();
        var local = ReadLocal(monoRoot, fileExists, warnings);

        bool Probe(string dir) =>
            fileExists(Path.Combine(dir, "navdata.id")) || fileExists(Path.Combine(dir, "navgraph.bin"));

        string? Explicit(string path, string source, bool strict)
        {
            if (!strict && !IsFullyQualified(path, windows))
            {
                warnings.Add($"{source} is not fully qualified: ignored");
                trail.Add($"{source} = {path}: not fully qualified, ignored");
                return null;
            }

            if (!dirExists(path))
                throw new NavDataException($"{source}: {path} does not exist");
            return path;
        }

        string? dir = null;
        string source = "";
        var installed = false;

        if (!string.IsNullOrEmpty(options.NavDataDir))
        {
            dir = Explicit(options.NavDataDir, "cli", true);
            source = "cli";
            installed = Probe(dir!);
        }
        else
        {
            trail.Add("--navdata not given");
        }

        if (dir == null)
        {
            foreach (var (variable, name) in new[] { ("REDOX_NAVDATA", "env:REDOX_NAVDATA"), ("RYNTHNAV_NAVDATA", "env:RYNTHNAV_NAVDATA") })
            {
                var value = getEnv(variable);
                if (string.IsNullOrEmpty(value))
                {
                    trail.Add($"{variable} not set");
                    continue;
                }

                dir = Explicit(value, name, false);
                if (dir != null)
                {
                    source = name;
                    installed = Probe(dir);
                    break;
                }
            }
        }

        if (dir == null)
        {
            if (monoRoot == null)
            {
                trail.Add("mono root not found: local.json skipped");
            }
            else if (local.TryGetValue("navdatadir", out var localDir) && !string.IsNullOrEmpty(localDir))
            {
                dir = Explicit(localDir, "local.json", false);
                if (dir != null)
                {
                    source = "local.json";
                    installed = Probe(dir);
                }
            }
            else
            {
                trail.Add("navdata/local.json has no navDataDir");
            }
        }

        if (dir == null && windows)
        {
            var appData = getEnv("APPDATA");
            string? configured = null;
            if (!string.IsNullOrEmpty(appData))
            {
                var cfg = Path.Combine(appData, "RynthCore", "rynthnav.json");
                if (fileExists(cfg))
                {
                    try
                    {
                        configured = ReadJsonObject(cfg).GetValueOrDefault("navdatadir");
                    }
                    catch (Exception e) when (e is JsonException or IOException)
                    {
                        warnings.Add("rynthnav.json unreadable: ignored");
                    }
                }
                else
                {
                    trail.Add($"{cfg} missing");
                }
            }
            else
            {
                trail.Add("APPDATA not set");
            }

            if (!string.IsNullOrEmpty(configured) && IsFullyQualified(configured, true) && dirExists(configured) && Probe(configured))
            {
                dir = configured;
                source = "rynthnav.json";
                installed = true;
            }
            else if (dirExists(WindowsDefaultDir) && Probe(WindowsDefaultDir))
            {
                dir = WindowsDefaultDir;
                source = "default-rynthcore";
                installed = true;
            }
            else
            {
                trail.Add($"{WindowsDefaultDir} missing");
            }
        }

        if (dir == null)
        {
            if (monoRoot != null)
            {
                dir = Path.GetFullPath(Path.Combine(monoRoot, "..", "RynthNavData", "NavData"));
                source = "default-sibling";
                installed = dirExists(dir) && Probe(dir);
                trail.Add(installed ? $"{dir} found" : $"{dir} missing");
            }
            else
            {
                source = "default-sibling";
                trail.Add("mono root not found: sibling NavData skipped");
            }
        }

        var server = options.Server;
        if (string.IsNullOrEmpty(server)) server = getEnv("REDOX_NAV_SERVER");
        if (string.IsNullOrEmpty(server)) server = local.GetValueOrDefault("server");
        if (string.IsNullOrEmpty(server)) server = "ilt";

        var useLearned = options.UseLearned && !(local.GetValueOrDefault("uselearned") is "false");

        string? overlayDir = options.OverlayDir;
        if (string.IsNullOrEmpty(overlayDir)) overlayDir = getEnv("REDOX_NAVOVERLAY");
        if (string.IsNullOrEmpty(overlayDir)) overlayDir = local.GetValueOrDefault("overlaydir");
        if (string.IsNullOrEmpty(overlayDir) && monoRoot != null)
        {
            var candidate = Path.Combine(monoRoot, "navdata", "overlay");
            overlayDir = dirExists(candidate) ? candidate : null;
        }

        if (string.IsNullOrEmpty(overlayDir))
        {
            overlayDir = null;
            warnings.Add("no overlay dir: base data only");
        }

        string? lockId = null;
        if (monoRoot != null)
        {
            try
            {
                lockId = (string?)JsonNode.Parse(File.ReadAllText(Path.Combine(monoRoot, LockFile)))?["navdata"]?["id"];
            }
            catch (Exception e) when (e is IOException or JsonException or InvalidOperationException)
            {
            }
        }

        if (lockId == null)
            warnings.Add("no usable lock");

        string? navDataId = null;
        string mode = "full";
        List<string>? landblocks = null;
        if (installed && dir != null)
        {
            var idPath = Path.Combine(dir, "navdata.id");
            try
            {
                navDataId = File.ReadAllText(idPath).Trim();
            }
            catch (IOException)
            {
            }

            var infoPath = Path.Combine(dir, "redox-navdata.json");
            {
                try
                {
                    var info = JsonNode.Parse(File.ReadAllText(infoPath));
                    mode = (string?)info?["mode"] ?? "full";
                    if (info?["landblocks"] is JsonArray blocks)
                        landblocks = blocks.Select(b => (string)b!).ToList();
                }
                catch (Exception e) when (e is IOException or JsonException)
                {
                }
            }
        }

        NavDataState state;
        if (!installed)
        {
            state = NavDataState.NotInstalled;
            warnings.Add("not installed: py meta-tools/navdata.py install");
        }
        else if (navDataId != null && lockId != null && navDataId != lockId)
        {
            state = NavDataState.IdMismatch;
            warnings.Add($"navdata.id {navDataId} differs from the lock {lockId}");
            if (options.StrictLock || getEnv("REDOX_NAVDATA_STRICT") == "1")
                throw new NavDataException($"navdata.id {navDataId} differs from the lock {lockId}");
        }
        else if (mode == "subset")
        {
            state = NavDataState.Subset;
        }
        else
        {
            state = NavDataState.Ok;
        }

        if (installed && navDataId == null)
            warnings.Add("no navdata.id: py meta-tools/navdata.py verify --adopt");

        var layers = new List<OverlayLayer>();
        var overlayBase = overlayDir ?? "";
        layers.Add(new OverlayLayer("common", Path.Combine(overlayBase, "common")));
        layers.Add(new OverlayLayer(server, Path.Combine(overlayBase, server)));
        if (useLearned)
            layers.Add(new OverlayLayer("learned", monoRoot == null ? "" : Path.Combine(monoRoot, "navdata", "learned", server)));

        why = string.Join("; ", trail);
        return new NavDataLocation(dir, source, navDataId, lockId, state, installed ? mode : "full", landblocks, server,
            overlayDir, layers, warnings);
    }

    public static string? FindMonoRoot(Func<string, string?> getEnv, Func<string, bool>? dirExists = null)
    {
        dirExists ??= Directory.Exists;
        var fromEnv = getEnv("REDOX_MONO_ROOT");
        if (!string.IsNullOrEmpty(fromEnv))
            return fromEnv;

        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var current = new DirectoryInfo(start);
            while (current != null)
            {
                if (dirExists(Path.Combine(current.FullName, "navdata")) && dirExists(Path.Combine(current.FullName, "meta-tools")))
                    return current.FullName;
                current = current.Parent;
            }
        }

        return null;
    }

    /// <summary>Entries per kind over the common and server layers, hand-written and World Observer files together.</summary>
    internal static IEnumerable<KeyValuePair<string, int>> OverlayCounts(string? overlayDir, string server) =>
        CountOverlay(overlayDir, server, observedOnly: false);

    /// <summary>The part of <see cref="OverlayCounts"/> that comes from the World Observer's <c>*.observed.json</c> files.</summary>
    internal static IEnumerable<KeyValuePair<string, int>> OverlayObservedCounts(string? overlayDir, string server) =>
        CountOverlay(overlayDir, server, observedOnly: true);

    private static IEnumerable<KeyValuePair<string, int>> CountOverlay(string? overlayDir, string server, bool observedOnly)
    {
        var counts = OverlayKinds.ToDictionary(k => k, _ => 0);
        if (overlayDir != null)
        {
            foreach (var layer in new[] { "common", server })
            {
                foreach (var (sub, key) in new[]
                         {
                             ("geometry", "avoid"), ("geometry", "links"), ("atlas", "locations"), ("atlas", "portals"),
                             ("atlas", "recalls"), ("atlas", "townnet"), ("atlas", "teleports"),
                         })
                {
                    foreach (var file in observedOnly ? new[] { key + ".observed" } : new[] { key, key + ".observed" })
                    {
                        var path = Path.Combine(overlayDir, layer, sub, file + ".json");
                        if (!File.Exists(path))
                            continue;
                        try
                        {
                            var node = JsonNode.Parse(File.ReadAllText(path));
                            var items = node?["entries"] as JsonArray ?? node?["ops"] as JsonArray;
                            counts[key] += items?.Count ?? 0;
                        }
                        catch (Exception e) when (e is IOException or JsonException)
                        {
                        }
                    }
                }
            }
        }

        return OverlayKinds.Select(k => new KeyValuePair<string, int>(k, counts[k]));
    }

    internal static bool IsFullyQualified(string path, bool windows) =>
        windows
            ? path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && (path[2] == '\\' || path[2] == '/')
            : path.StartsWith('/');

    /// <summary>navdata/local.json; empty when missing, and with a warning when it isn't valid JSON (a hand-written
    /// Windows path with single backslashes).</summary>
    internal static Dictionary<string, string> ReadLocal(string? monoRoot, Func<string, bool> fileExists, List<string> warnings)
    {
        if (monoRoot == null)
            return new Dictionary<string, string>();
        var path = Path.Combine(monoRoot, "navdata", "local.json");
        if (!fileExists(path))
            return new Dictionary<string, string>();
        try
        {
            return ReadJsonObject(path);
        }
        catch (Exception e) when (e is JsonException or IOException)
        {
            warnings.Add($"navdata/local.json is not valid JSON, ignored ({e.Message}; in a Windows path write \\\\ or / for each \\)");
            return new Dictionary<string, string>();
        }
    }

    private static Dictionary<string, string> ReadJsonObject(string path)
    {
        var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8), options);
        var result = new Dictionary<string, string>();
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return result;
        foreach (var property in doc.RootElement.EnumerateObject())
        {
            var value = property.Value.ValueKind switch
            {
                JsonValueKind.String => property.Value.GetString(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => null,
            };
            if (value != null)
                result[property.Name.ToLowerInvariant()] = value;
        }

        return result;
    }
}
