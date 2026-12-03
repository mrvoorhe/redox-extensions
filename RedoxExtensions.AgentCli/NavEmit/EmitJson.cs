#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using RedoxExtensions.Nav;

namespace RedoxExtensions.AgentCli.NavEmit;

internal static class EmitJson
{
    public static JsonObject Write(EmitResult result)
    {
        var provenance = new JsonObject();
        foreach (var kv in result.Provenance)
            provenance[kv.Key] = kv.Value switch
            {
                null => null,
                IEnumerable<string> list => new JsonArray(list.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray()),
                _ => JsonValue.Create(kv.Value.ToString()),
            };

        return new JsonObject
        {
            ["navgen"] = 1,
            ["provenance"] = provenance,
            ["status"] = result.Status,
            ["navs"] = new JsonArray(result.Navs.Select(n => (JsonNode)Nav(n)).ToArray()),
            ["findings"] = new JsonArray(result.Findings.Select(f => (JsonNode)Finding(f)).ToArray()),
            ["plan_expansion"] = null,
        };
    }

    public static JsonObject Finding(Finding f)
    {
        var o = new JsonObject
        {
            ["sev"] = f.Sev, ["code"] = f.Code, ["nav"] = f.Nav, ["node"] = f.Node,
            ["ew"] = R(f.Ew, 6), ["ns"] = R(f.Ns, 6), ["detail"] = f.Detail,
        };
        if (f.Accepted)
            o["accepted"] = true;
        return o;
    }

    private static JsonObject Nav(EmitNav n) => new()
    {
        ["suffix"] = n.Suffix,
        ["route_type"] = n.RouteType,
        ["ends_with"] = n.EndsWith,
        ["land"] = n.Land,
        ["nodes"] = new JsonArray(n.Nodes.Select(x => (JsonNode)Node(x)).ToArray()),
        ["legs"] = new JsonArray(n.Legs.Select(l => (JsonNode)new JsonObject
        {
            ["i"] = l.I, ["kind"] = l.Kind, ["status"] = l.Status, ["mode"] = l.Mode,
            ["len_m"] = R(l.LenM, 1), ["straight_m"] = R(l.StraightM, 1),
            ["portal_radius_m"] = l.PortalRadiusM, ["portals_avoided"] = l.PortalsAvoided,
            ["notes"] = new JsonArray(l.Notes.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray()),
        }).ToArray()),
    };

    private static JsonObject Node(EmitNode n)
    {
        switch (n.T)
        {
            case "point":
            {
                var nav = n.At.ToNav();
                var cell = n.Cell != 0 && Cells.IsIndoor(n.Cell) && !double.IsNaN(n.LocalX)
                    ? new CellPos(n.Cell, n.LocalX, n.LocalY, n.At.Z)
                    : n.At.ToOutdoorCell();
                var o = new JsonObject
                {
                    ["t"] = "point", ["ew"] = R(nav.Ew, 6), ["ns"] = R(nav.Ns, 6), ["z"] = R(nav.ZNav, 6),
                    ["cell"] = cell.Landcell.ToString("X8"), ["x"] = R(cell.X, 2), ["y"] = R(cell.Y, 2), ["zm"] = R(n.At.Z, 2),
                    ["src"] = n.Src,
                    ["flags"] = new JsonArray(n.Flags.Distinct().OrderBy(f => f, StringComparer.Ordinal).Select(f => (JsonNode)JsonValue.Create(f)!).ToArray()),
                };
                if (!double.IsNaN(n.Clear))
                    o["clear_m"] = R(n.Clear, 2);
                return o;
            }
            case "pause":
                return new JsonObject { ["t"] = "pause", ["ms"] = n.Ms };
            case "chat":
                return new JsonObject { ["t"] = "chat", ["text"] = n.Text };
            case "recall":
                return new JsonObject { ["t"] = "recall", ["spell"] = n.Spell };
            default:
            {
                var o = new JsonObject { ["t"] = n.T, ["name"] = n.Name, ["class"] = n.Class };
                if (n.Obj is { } obj)
                {
                    var nav = obj.ToNav();
                    o["obj"] = new JsonArray(R(nav.Ew, 6), R(nav.Ns, 6), R(nav.ZNav, 6));
                    o["obj_src"] = n.ObjSrc;
                }

                return o;
            }
        }
    }

    public static double? R(double v, int digits) => double.IsNaN(v) || double.IsInfinity(v) ? null : Math.Round(v, digits);

    public static List<EmitNode> ReadNodes(JsonArray array)
    {
        var nodes = new List<EmitNode>();
        foreach (var item in array)
        {
            var o = item as JsonObject ?? throw new RequestException("node is not an object");
            var t = (string?)o["t"] ?? throw new RequestException("node has no 't'");
            switch (t)
            {
                case "point":
                case "checkpoint":
                {
                    var cell = o["cell"] is { } c ? Convert.ToUInt32((string)c!, 16) : 0u;
                    var at = WorldPoint.FromNav((double)o["ew"]!, (double)o["ns"]!, (double?)o["z"] ?? double.NaN);
                    if (cell != 0 && Cells.IsIndoor(cell) && o["x"] is { } x && o["y"] is { } y)
                        at = WorldPoint.FromCell(cell, (double)x!, (double)y!, at.Z);
                    var node = new EmitNode { T = "point", At = at, Cell = cell, Src = (string?)o["src"] ?? "existing" };
                    nodes.Add(node);
                    break;
                }
                case "pause":
                    nodes.Add(new EmitNode { T = "pause", Ms = (int)o["ms"]! });
                    break;
                case "chat":
                    nodes.Add(new EmitNode { T = "chat", Text = (string?)o["text"] ?? "" });
                    break;
                case "recall":
                    nodes.Add(new EmitNode { T = "recall", Spell = (int?)o["spell"] ?? 0 });
                    break;
                default:
                {
                    WorldPoint? obj = o["obj"] is JsonArray a && a.Count >= 2
                        ? WorldPoint.FromNav((double)a[0]!, (double)a[1]!, a.Count > 2 ? (double)a[2]! : double.NaN)
                        : null;
                    nodes.Add(new EmitNode { T = t, Name = (string?)o["name"] ?? "", Class = (int?)o["class"] ?? 0, Obj = obj, ObjSrc = (string?)o["obj_src"] ?? "" });
                    break;
                }
            }
        }

        return nodes;
    }
}
