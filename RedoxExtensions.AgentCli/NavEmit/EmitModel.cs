#nullable enable
using System.Collections.Generic;
using RedoxExtensions.Nav;

namespace RedoxExtensions.AgentCli.NavEmit;

internal sealed class EmitNode
{
    public string T { get; init; } = "point";
    public WorldPoint At { get; set; }
    public uint Cell { get; set; }
    public string Src { get; set; } = "mesh";
    public List<string> Flags { get; } = new();
    public double Clear { get; set; } = double.NaN;
    public int Ms { get; init; }
    public string Text { get; init; } = "";
    public string Name { get; init; } = "";
    public int Class { get; init; }
    public int Spell { get; init; }
    public WorldPoint? Obj { get; init; }
    public string ObjSrc { get; init; } = "";

    public bool Tele { get; init; }
    public double LocalX { get; set; } = double.NaN;
    public double LocalY { get; set; } = double.NaN;

    public bool IsPoint => T == "point";

    public bool IsTeleport =>
        Tele || T is "portal" or "recall" || (T == "chat" && NavValidator.IsTeleportChat(Text));
}

internal sealed record Finding(string Sev, string Code, int Nav, int Node, double Ew, double Ns, string Detail)
{
    public bool Accepted { get; init; }
}

internal sealed class LegInfo
{
    public int I { get; init; }
    public string Kind { get; init; } = "walk";
    public string Status { get; set; } = "ok";
    public string Mode { get; set; } = "";
    public double LenM { get; set; }
    public double StraightM { get; set; }
    public double? PortalRadiusM { get; set; }
    public int PortalsAvoided { get; set; }
    public List<string> Notes { get; } = new();
}

internal sealed class EmitNav
{
    public string Suffix { get; set; } = "";
    public string RouteType { get; set; } = "once";
    public string EndsWith { get; set; } = "none";
    public string Land { get; set; } = "";
    public List<EmitNode> Nodes { get; } = new();
    public List<LegInfo> Legs { get; } = new();
}

internal sealed class EmitResult
{
    public Dictionary<string, object?> Provenance { get; } = new();
    public List<EmitNav> Navs { get; } = new();
    public List<Finding> Findings { get; } = new();

    public string Status
    {
        get
        {
            var live = Findings.FindAll(f => !f.Accepted);
            if (live.Exists(f => f.Sev == "error"))
                return "errors";
            return live.Count > 0 ? "warnings" : "ok";
        }
    }
}
