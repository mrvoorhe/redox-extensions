using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using DotRecast.Core;
using DotRecast.Detour;
using DotRecast.Detour.Io;
using DotRecast.Recast;
using DotRecast.Recast.Geom;
using DotRecast.Recast.Toolset;
using DotRecast.Recast.Toolset.Builder;

using NUnit.Framework;

using RedoxExtensions.Nav;

namespace RedoxExtensions.Tests.Nav;

/// <summary>
/// Bakes small made-up worlds into tile files at test time with the shipped tiles' settings (radius 0.5, height 2,
/// climb 1, cell 0.25, slope 48), the way RynthNav.GraphTests does.
/// </summary>
public sealed class SyntheticWorld : IDisposable
{
    public readonly record struct Quad(float X0, float Z0, float X1, float Z1, float YWest, float YEast);

    public static Quad Floor(float x0, float z0, float x1, float z1, float y = 0) => new(x0, z0, x1, z1, y, y);

    public static Quad Ramp(float x0, float z0, float x1, float z1, float yWest, float yEast) => new(x0, z0, x1, z1, yWest, yEast);

    private readonly string _dir;

    public string Dir => _dir;

    private SyntheticWorld(string dir) => _dir = dir;

    public static SyntheticWorld Bake(params Quad[] quads)
    {
        var verts = new List<float>();
        var faces = new List<int>();
        foreach (var q in quads)
        {
            var b = verts.Count / 3;
            verts.AddRange(new[] { q.X0, q.YWest, q.Z0, q.X1, q.YEast, q.Z0, q.X1, q.YEast, q.Z1, q.X0, q.YWest, q.Z1 });
            faces.AddRange(new[] { b, b + 1, b + 2, b, b + 2, b + 3, b, b + 2, b + 1, b, b + 3, b + 2 });
        }

        var maxX = quads.Max(q => q.X1);
        var maxZ = quads.Max(q => q.Z1);
        verts.AddRange(new[] { 0f, -1f, 0f, (float)Math.Ceiling(maxX / 192) * 192f, 1f, (float)Math.Ceiling(maxZ / 192) * 192f });

        var geom = new RcSampleInputGeomProvider(verts.ToArray(), faces.ToArray());
        geom.CalculateNormals();
        var settings = new RcNavMeshBuildSettings
        {
            cellSize = 0.25f, cellHeight = 0.2f, agentHeight = 2.0f, agentRadius = 0.5f, agentMaxClimb = 1.0f, agentMaxSlope = 48f,
            minRegionSize = 8, mergedRegionSize = 20, partitioning = (int)RcPartition.WATERSHED,
            filterLowHangingObstacles = true, filterLedgeSpans = true, filterWalkableLowHeightSpans = true,
            edgeMaxLen = 12f, edgeMaxError = 1.3f, vertsPerPoly = 6, detailSampleDist = 6f, detailSampleMaxError = 1f,
            tiled = true, tileSize = 768, keepInterResults = false, buildAll = true,
        };
        var res = new TileNavMeshBuilder().Build(geom, settings);
        if (!res.Success || res.NavMesh == null)
            throw new InvalidOperationException("bake failed");

        var dir = Path.Combine(TestContext.CurrentContext.WorkDirectory, "nav-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        for (var i = 0; i < res.NavMesh.GetMaxTiles(); i++)
        {
            var t = res.NavMesh.GetTile(i);
            if (t?.data?.header == null || t.data.header.polyCount == 0)
                continue;
            var lb = (uint)((t.data.header.x << 8) | t.data.header.y);
            using var fs = File.Create(Path.Combine(dir, $"nav_{lb:X4}.tile"));
            using var bw = new BinaryWriter(fs);
            new DtMeshDataWriter().Write(bw, t.data, RcByteOrder.LITTLE_ENDIAN, false);
        }

        return new SyntheticWorld(dir);
    }

    public NavData Open(string mode = "full", IReadOnlyList<OverlayLayer>? layers = null)
    {
        var location = new NavDataLocation(_dir, "test", null, null, NavDataState.Ok, mode, null, "ilt", null,
            layers ?? Array.Empty<OverlayLayer>(), Array.Empty<string>());
        var overlays = layers != null;
        return NavData.Open(location, new NavDataOpenOptions { LoadGraph = false, LoadAtlas = overlays, LoadOverlays = overlays });
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }
}
