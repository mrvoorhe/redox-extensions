#nullable enable
using System;
using System.Globalization;
using RedoxExtensions.Nav;

namespace RedoxExtensions.AgentCli.NavEmit;

internal sealed class PointSpecException : Exception
{
    public PointSpecException(string message) : base(message) { }
}

internal readonly record struct ResolvedPoint(WorldPoint At, CellPos? Cell);

internal static class PointSpec
{
    public static ResolvedPoint Parse(string text, Func<string, WorldPoint?>? place = null, Func<string, WorldPoint?>? navFile = null)
    {
        text = (text ?? "").Trim();
        var colon = text.IndexOf(':');
        if (colon <= 0)
            throw new PointSpecException($"bad point '{text}': use nav:<ew>,<ns>[,<z>], cell:<landcell>,<x>,<y>,<z>, map:<ns>N,<ew>E, place:<name> or navfile:<path>#<index>");

        var form = text.Substring(0, colon).ToLowerInvariant();
        var body = text.Substring(colon + 1).Trim();
        switch (form)
        {
            case "nav":
            {
                var n = Numbers(body, text);
                if (n.Length is not (2 or 3))
                    throw new PointSpecException($"bad point '{text}': nav: takes <ew>,<ns>[,<z>]");
                return new ResolvedPoint(WorldPoint.FromNav(n[0], n[1], n.Length > 2 ? n[2] : double.NaN), null);
            }
            case "cell":
            {
                var parts = body.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 4 || !uint.TryParse(parts[0].Replace("0x", "", StringComparison.OrdinalIgnoreCase), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var cell))
                    throw new PointSpecException($"bad point '{text}': cell: takes <landcell hex>,<x>,<y>,<z>");
                var n = Numbers(string.Join(',', parts, 1, 3), text);
                var pos = new CellPos(cell, n[0], n[1], n[2]);
                return new ResolvedPoint(pos.ToWorld(), pos);
            }
            case "map":
            {
                if (!NavPoint.TryParse(body, out var nav))
                    throw new PointSpecException($"bad point '{text}': map: takes e.g. 42.1N,33.6E");
                return new ResolvedPoint(nav.ToWorld(), null);
            }
            case "place":
            {
                var p = place?.Invoke(body) ?? throw new PointSpecException($"place '{body}' not found in the Atlas");
                return new ResolvedPoint(p, null);
            }
            case "navfile":
            {
                var p = navFile?.Invoke(body) ?? throw new PointSpecException($"'{text}' can't be resolved here; navgen.py expands navfile: points before calling rectl");
                return new ResolvedPoint(p, null);
            }
            default:
                throw new PointSpecException($"bad point '{text}': unknown form '{form}:'");
        }
    }

    private static double[] Numbers(string body, string whole)
    {
        var parts = body.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var values = new double[parts.Length];
        for (var i = 0; i < parts.Length; i++)
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]))
                throw new PointSpecException($"bad point '{whole}': '{parts[i]}' is not a number");
        return values;
    }
}
