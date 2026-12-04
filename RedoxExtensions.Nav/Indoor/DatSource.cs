using System.Diagnostics;
using System.Globalization;
using DatDb = RynthCore.Plugin.RynthAi.Raycasting.DatDatabase;

namespace RedoxExtensions.Nav.Indoor;

public sealed class DatSourceOptions
{
    public string? Explicit { get; init; }
    public string? Server { get; init; }

    internal bool? Windows { get; init; }
    internal string? MonoRoot { get; init; }
    internal Func<string, bool>? HoldsDats { get; init; }
    internal Func<IEnumerable<string>>? RunningClients { get; init; }
}

public sealed record DatLocation(string? Dir, string Source, IReadOnlyList<string> Tried, IReadOnlyList<string> Notes)
{
    public bool Found => Dir != null;
}

/// <summary>The AC client dats (client_cell_1.dat + client_portal.dat), found in the order of
/// Plan-NavDataAcquisition §8.2, the same as <c>navdata.py dats</c>: --ac, REDOX_AC_DATS, local.json acDatsDir,
/// a running acclient.exe's folder, &lt;mono-root&gt;/../ACDats/&lt;server&gt;, then well-known Windows folders.</summary>
public sealed class DatSource : IDisposable
{
    public const string CellDatName = "client_cell_1.dat";
    public const string PortalDatName = "client_portal.dat";

    internal static readonly string[] WellKnown =
    {
        "C:\\Turbine\\Asheron's Call", "C:\\Games\\Asheron's Call", "C:\\AC", "C:\\Games\\AC", "C:\\Games\\ACE\\Dats",
    };

    private DatSource(DatLocation location, DatDb cell, DatDb portal, string stamp)
    {
        Location = location;
        Cell = cell;
        Portal = portal;
        Stamp = stamp;
    }

    public DatLocation Location { get; }

    public string Dir => Location.Dir!;

    /// <summary>Sizes and mtimes of the two dats: the key of every dat-derived cache.</summary>
    public string Stamp { get; }

    internal DatDb Cell { get; }

    internal DatDb Portal { get; }

    public static bool HoldsDats(string dir) =>
        File.Exists(Path.Combine(dir, CellDatName)) && File.Exists(Path.Combine(dir, PortalDatName));

    public static DatLocation Resolve(DatSourceOptions options, Func<string, string?> getEnv)
    {
        var windows = options.Windows ?? OperatingSystem.IsWindows();
        var holds = options.HoldsDats ?? HoldsDats;
        var monoRoot = options.MonoRoot ?? NavDataLocator.FindMonoRoot(getEnv);
        var notes = new List<string>();
        var tried = new List<string>();
        var local = NavDataLocator.ReadLocal(monoRoot, File.Exists, notes);

        DatLocation? Hit(string? dir, string source)
        {
            if (string.IsNullOrEmpty(dir))
                return null;
            tried.Add($"{source}: {dir}");
            return holds(dir) ? new DatLocation(dir, source, tried, notes) : null;
        }

        if (!string.IsNullOrEmpty(options.Explicit))
        {
            return Hit(options.Explicit, "cli")
                   ?? throw new NavDataException($"--ac {options.Explicit} does not hold {CellDatName} and {PortalDatName}");
        }

        var env = getEnv("REDOX_AC_DATS");
        if (Hit(env, "env:REDOX_AC_DATS") is { } fromEnv)
            return fromEnv;
        if (!string.IsNullOrEmpty(env))
            notes.Add("REDOX_AC_DATS does not hold the dats: skipped");

        local.TryGetValue("acdatsdir", out var localDir);
        if (Hit(localDir, "local.json") is { } fromLocal)
            return fromLocal;
        if (!string.IsNullOrEmpty(localDir))
            notes.Add("local.json acDatsDir does not hold the dats: skipped");

        if (windows)
        {
            foreach (var exe in (options.RunningClients ?? RunningClientPaths)())
            {
                if (Hit(Path.GetDirectoryName(exe), "running-acclient") is { } running)
                    return running;
            }
        }

        var server = options.Server ?? getEnv("REDOX_NAV_SERVER")
                     ?? (local.TryGetValue("server", out var s) && !string.IsNullOrEmpty(s) ? s : "ilt");
        if (monoRoot != null && Hit(Path.GetFullPath(Path.Combine(monoRoot, "..", "ACDats", server)), "default-sibling") is { } sibling)
            return sibling;

        if (windows)
        {
            foreach (var dir in WellKnown)
            {
                if (Hit(dir, "well-known") is { } known)
                    return known;
            }
        }

        return new DatLocation(null, "none", tried, notes);
    }

    public static DatSource Open(DatLocation location)
    {
        if (location.Dir == null)
            throw new NavDataException($"no dats folder found (tried: {string.Join("; ", location.Tried)}); pass --ac <dir>");
        var cellPath = Path.Combine(location.Dir, CellDatName);
        var portalPath = Path.Combine(location.Dir, PortalDatName);
        var cell = new DatDb();
        var portal = new DatDb();
        if (!cell.Open(cellPath) || !portal.Open(portalPath))
        {
            cell.Dispose();
            portal.Dispose();
            throw new NavDataException($"cannot read the dats in {location.Dir}");
        }

        return new DatSource(location, cell, portal, MakeStamp(cellPath, portalPath));
    }

    public static string MakeStamp(params string[] paths) =>
        string.Join("-", paths.Select(p =>
        {
            var fi = new FileInfo(p);
            return string.Create(CultureInfo.InvariantCulture, $"{fi.Length:x}{fi.LastWriteTimeUtc:yyyyMMddHHmmss}");
        }));

    public byte[]? Read(uint id) => Cell.GetFileData(id);

    /// <summary>numCells of a landblock's LandBlockInfo (0xLLLLFFFE), or null when it has none.</summary>
    public int? LandblockCellCount(ushort landblock)
    {
        var data = Cell.GetFileData(((uint)landblock << 16) | 0xFFFE);
        return data is { Length: >= 8 } ? BitConverter.ToInt32(data, 4) : null;
    }

    public void Dispose()
    {
        Cell.Dispose();
        Portal.Dispose();
    }

    private static IEnumerable<string> RunningClientPaths()
    {
        var paths = new List<string>();
        try
        {
            foreach (var p in Process.GetProcessesByName("acclient"))
            {
                try
                {
                    if (p.MainModule?.FileName is { } file)
                        paths.Add(file);
                }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                }
                finally
                {
                    p.Dispose();
                }
            }
        }
        catch (InvalidOperationException)
        {
        }

        return paths;
    }
}
