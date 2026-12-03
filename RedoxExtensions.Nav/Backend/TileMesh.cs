using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Detour.Io;

namespace RedoxExtensions.Nav.Backend;

// Adapted from the research harness (RynthNavData/harness/TileMesh.cs).
internal sealed class TileMesh
{
    public const int Capacity = 256;
    private readonly string _dir;
    private readonly DtNavMesh _nav = new();
    private readonly HashSet<uint> _loaded = new(), _missing = new();

    public DtNavMeshQuery Query { get; private set; }

    public int TilesRead { get; private set; }

    public TileMesh(string dir)
    {
        _dir = dir;
        var p = new DtNavMeshParams { orig = new RcVec3f(0, 0, 0), tileWidth = 192f, tileHeight = 192f, maxTiles = Capacity, maxPolys = 1 << 16 };
        _nav.Init(p, 6);
        Query = new DtNavMeshQuery(_nav);
    }

    public static DtMeshData ReadTile(string path)
    {
        using var fr = File.OpenRead(path);
        using var br = new BinaryReader(fr);
        return new DtMeshDataReader().Read(br, 6);
    }

    public static string TilePath(string dir, uint landblock) => Path.Combine(dir, $"nav_{landblock:X4}.tile");

    public bool LoadBox(int minX, int minY, int maxX, int maxY)
    {
        var need = new HashSet<uint>();
        for (var x = Math.Max(0, minX); x <= Math.Min(255, maxX); x++)
            for (var y = Math.Max(0, minY); y <= Math.Min(255, maxY); y++)
                need.Add((uint)((x << 8) | y));
        if (need.Count > Capacity - 1)
            return false;

        var changed = false;
        var toAdd = 0;
        foreach (var lb in need)
            if (!_loaded.Contains(lb) && !_missing.Contains(lb))
                toAdd++;
        if (_loaded.Count + toAdd > Capacity - 1)
        {
            foreach (var lb in _loaded.ToList())
            {
                if (need.Contains(lb))
                    continue;
                var r = _nav.GetTileRefAt((int)(lb >> 8), (int)(lb & 0xFF), 0);
                if (r != 0)
                    _nav.RemoveTile(r);
                _loaded.Remove(lb);
                changed = true;
            }
        }

        foreach (var lb in need)
        {
            if (_loaded.Contains(lb) || _missing.Contains(lb))
                continue;
            var path = TilePath(_dir, lb);
            if (!File.Exists(path))
            {
                _missing.Add(lb);
                continue;
            }

            try
            {
                var md = ReadTile(path);
                TilesRead++;
                if (_nav.AddTile(md, 0, 0, out _).Failed())
                {
                    _missing.Add(lb);
                    continue;
                }

                _loaded.Add(lb);
                changed = true;
            }
            catch (Exception e) when (e is IOException or EndOfStreamException or InvalidDataException)
            {
                _missing.Add(lb);
            }
        }

        if (changed)
            Query = new DtNavMeshQuery(_nav);
        return true;
    }

    public void LoadAround(double x, double y, int margin = 1)
    {
        var lx = (int)Math.Floor(x / 192.0);
        var ly = (int)Math.Floor(y / 192.0);
        LoadBox(lx - margin, ly - margin, lx + margin, ly + margin);
    }
}
