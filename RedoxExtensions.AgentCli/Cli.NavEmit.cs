#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using RedoxExtensions.AgentCli.NavEmit;
using RedoxExtensions.Nav;

namespace RedoxExtensions.AgentCli;

public partial class Cli
{
    private static readonly JsonSerializerOptions NavEmitCompact = new() { WriteIndented = false };

    private int NavEmitCommand(Arguments parsed, List<string> rest)
    {
        JsonNode requestNode;
        string requestText;
        try
        {
            if (parsed.Get("request") is { } source)
            {
                requestText = source == "-" ? Console.In.ReadToEnd() : File.ReadAllText(source);
                requestNode = JsonNode.Parse(requestText) ?? throw new RequestException("empty request");
            }
            else
            {
                requestNode = NavEmitRequestFromArguments(parsed, rest);
                requestText = requestNode.ToJsonString(NavEmitCompact);
            }
        }
        catch (Exception e) when (e is RequestException or JsonException or IOException or ArgumentException or FormatException)
        {
            this._err.WriteLine("nav emit: " + e.Message);
            return ExitUsage;
        }

        var accept = (parsed.Get("accept") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        using var data = this.NavOpen(parsed, out var location, noLearned: true);
        var probe = new NavWorldProbe(data, data.CreatePlanner());
        var mesh = data.CreatePlanner();
        var emitter = new TripEmitter(probe, indoor: (from, to, options, indoor) =>
        {
            this.RegisterIndoor(parsed);
            return NavRouter.FindPath(data, mesh, from, to, options, indoor);
        });
        var worst = ExitOk;

        JsonObject One(JsonNode node, string text)
        {
            var request = NavEmitRequest.Parse(node);
            var result = emitter.Emit(request);
            for (var i = 0; i < result.Findings.Count; i++)
                if (result.Findings[i].Sev == "error" && accept.Contains(result.Findings[i].Code))
                    result.Findings[i] = result.Findings[i] with { Accepted = true };
            FillProvenance(result, data, location, request, text);
            if (result.Status == "errors")
                worst = ExitFailed;
            return EmitJson.Write(result);
        }

        try
        {
            if (requestNode is JsonArray batch)
            {
                var results = new JsonArray();
                foreach (var item in batch)
                {
                    try
                    {
                        results.Add(One(item!, item!.ToJsonString(NavEmitCompact)));
                    }
                    catch (RequestException e)
                    {
                        results.Add(new JsonObject { ["navgen"] = 1, ["status"] = "request_error", ["error"] = e.Message });
                    }
                }

                this.WriteJson(results);
            }
            else
            {
                this.WriteJson(One(requestNode, requestText));
            }
        }
        catch (RequestException e)
        {
            this._err.WriteLine("nav emit: " + e.Message);
            return ExitUsage;
        }

        return worst;
    }

    private static JsonNode NavEmitRequestFromArguments(Arguments parsed, List<string> rest)
    {
        if (rest.Count != 2)
            throw new RequestException("usage: rectl nav emit --request <file|-> | <from> <to> [--via <pt>]...");

        var leg = new JsonObject { ["kind"] = "walk", ["to"] = rest[1] };
        var via = Split(parsed.Get("via"));
        if (via.Count > 0)
            leg["via"] = new JsonArray(via.Select(v => (JsonNode)JsonValue.Create(v)!).ToArray());

        var avoid = new JsonArray();
        foreach (var entry in Split(parsed.Get("avoid")))
        {
            var comma = entry.LastIndexOf(',');
            if (comma < 0 || !double.TryParse(entry.AsSpan(comma + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out var r))
                throw new RequestException($"--avoid '{entry}': use <pt>,<radius m>");
            avoid.Add(new JsonObject { ["at"] = entry.Substring(0, comma), ["r_m"] = r });
        }

        var options = new JsonObject();
        void Num(string option, string key)
        {
            if (parsed.Get(option) is { } v)
                options[key] = double.Parse(v, CultureInfo.InvariantCulture);
        }

        Num("clearance", "clearance_m");
        Num("open-spacing", "open_spacing_m");
        Num("near-spacing", "near_spacing_m");
        Num("tight-spacing", "tight_spacing_m");
        Num("arrive", "arrive_m");
        Num("max-detour", "max_detour_ratio");
        if (parsed.Get("portal-radius") is { } radii)
            options["portal_radius_m"] = new JsonArray(radii.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(v => (JsonNode)JsonValue.Create(double.Parse(v, CultureInfo.InvariantCulture))!).ToArray());
        if (parsed.Has("no-avoid-portals"))
            options["avoid_portals"] = false;
        if (parsed.Get("mode") is { } mode)
            options["mode"] = mode;
        if (parsed.Get("portal-at") is { } at)
            options["target_portal_at"] = at;
        else if (parsed.Get("target-portal") != null)
            throw new RequestException("--target-portal needs --portal-at <pt>");

        return new JsonObject
        {
            ["navgen"] = 1,
            ["type"] = parsed.Get("type") ?? "once",
            ["start"] = rest[0],
            ["legs"] = new JsonArray(leg),
            ["avoid"] = avoid,
            ["options"] = options,
            ["builder"] = parsed.Get("builder-prefix") ?? "",
        };
    }

    private static List<string> Split(string? joined) =>
        (joined ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private static void FillProvenance(EmitResult result, NavData data, NavDataLocation location, NavEmitRequest request, string requestText)
    {
        var assembly = typeof(Cli).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? assembly.GetName().Version?.ToString() ?? "";
        var optionsJson = new JsonObject
        {
            ["clearance_m"] = request.Options.ClearanceM, ["open_spacing_m"] = request.Options.OpenSpacingM,
            ["near_spacing_m"] = request.Options.NearSpacingM, ["tight_spacing_m"] = request.Options.TightSpacingM,
            ["arrive_m"] = request.Options.ArriveM, ["max_detour_ratio"] = request.Options.MaxDetourRatio,
            ["snap_radius_m"] = request.Options.SnapRadiusM, ["avoid_portals"] = request.Options.AvoidPortals,
            ["mode"] = request.Options.Mode, ["portal_radius_m"] = new JsonArray(request.Options.PortalRadiiM.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray()),
        };
        if (request.Options.AvoidBuildingFloors)
            optionsJson["avoid_building_floors"] = true;
        var tiles = result.Navs.SelectMany(n => n.Nodes).Where(n => n.IsPoint).Select(n => n.At.Landblock.ToString("X4")).Distinct().OrderBy(t => t, StringComparer.Ordinal).ToList();
        result.Provenance["rectl"] = version;
        result.Provenance["navdata"] = location.NavDataId ?? data.SetId;
        result.Provenance["layers"] = location.Layers.Select(l => l.Name).ToList();
        result.Provenance["overlay_hash"] = OverlayHash(location);
        result.Provenance["options_hash"] = Sha1(optionsJson.ToJsonString(NavEmitCompact));
        result.Provenance["request_hash"] = Sha1(requestText.Replace("\r\n", "\n"));
        result.Provenance["tiles"] = tiles;
    }

    private static string Sha1(string text) => "sha1:" + Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static string? OverlayHash(NavDataLocation location)
    {
        if (location.Layers.Count == 0)
            return null;
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        foreach (var layer in location.Layers)
        {
            if (!Directory.Exists(layer.Dir))
                continue;
            foreach (var file in Directory.EnumerateFiles(layer.Dir, "*.json", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal))
            {
                sha.AppendData(Encoding.UTF8.GetBytes(layer.Name + "/" + Path.GetRelativePath(layer.Dir, file).Replace('\\', '/')));
                // LF only, so a CRLF checkout (git autocrlf on Windows) hashes the same as macOS
                sha.AppendData(Encoding.UTF8.GetBytes(File.ReadAllText(file, Encoding.UTF8).Replace("\r\n", "\n")));
            }
        }

        return "sha1:" + Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    private int NavValidateCommand(Arguments parsed)
    {
        JsonNode input;
        try
        {
            var source = parsed.Get("points") ?? throw new RequestException("usage: rectl nav validate --points <file.json|-> [--type once|circular|linear] [--target-portal <pt>] [--builder-prefix aF]");
            input = JsonNode.Parse(source == "-" ? Console.In.ReadToEnd() : File.ReadAllText(source)) ?? throw new RequestException("empty input");
        }
        catch (Exception e) when (e is RequestException or JsonException or IOException)
        {
            this._err.WriteLine("nav validate: " + e.Message);
            return ExitUsage;
        }

        using var data = this.NavOpen(parsed, out _, noLearned: true);
        var probe = new NavWorldProbe(data, data.CreatePlanner());
        var worst = ExitOk;

        JsonObject One(JsonObject o)
        {
            var nodes = EmitJson.ReadNodes(o["nodes"] as JsonArray ?? throw new RequestException("input has no 'nodes'"));
            var targets = new List<WorldPoint>();
            if (parsed.Get("target-portal") is { } tp)
                targets.Add(PointSpec.Parse(tp).At);
            foreach (var t in o["target_portals"] as JsonArray ?? new JsonArray())
            {
                var a = t!.AsArray();
                targets.Add(WorldPoint.FromNav((double)a[0]!, (double)a[1]!));
            }

            var validator = new NavValidator(probe, new ValidatorOptions
            {
                RouteType = parsed.Get("type") ?? (string?)o["type"] ?? "once",
                Builder = parsed.Get("builder-prefix") ?? (string?)o["builder"] ?? "",
                TargetPortals = targets,
            });
            var findings = validator.Validate(nodes);
            findings.Sort(TripEmitter.CompareFindings);
            var result = new EmitResult();
            result.Findings.AddRange(findings);
            if (result.Status == "errors")
                worst = ExitFailed;
            return new JsonObject
            {
                ["navgen"] = 1,
                ["name"] = (string?)o["name"],
                ["status"] = result.Status,
                ["nodes"] = nodes.Count,
                ["findings"] = new JsonArray(findings.Select(f => (JsonNode)EmitJson.Finding(f)).ToArray()),
            };
        }

        try
        {
            if (input is JsonArray array)
                this.WriteJson(new JsonArray(array.Select(item => (JsonNode)One(item!.AsObject())).ToArray()));
            else
                this.WriteJson(One(input.AsObject()));
        }
        catch (Exception e) when (e is RequestException or PointSpecException or InvalidOperationException or FormatException)
        {
            this._err.WriteLine("nav validate: " + e.Message);
            return ExitUsage;
        }

        return worst;
    }
}
