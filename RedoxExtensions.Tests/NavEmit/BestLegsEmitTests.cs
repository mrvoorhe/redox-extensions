using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

using NUnit.Framework;

using RedoxExtensions.AgentCli.NavEmit;
using RedoxExtensions.Nav;
using RedoxExtensions.Tests.Nav.RealData;

namespace RedoxExtensions.Tests.NavEmit;

[TestFixture]
[Category("NavData")]
public class BestLegsEmitTests
{
    private static readonly string[] KnownMeshProblems = { "[None]@GoTo", "[None]@Book1" };

    [Test]
    public void TheBestLegsEmitWithoutBlockedSegmentsOrPortalErrors()
    {
        using var data = RealDataLocator.OpenOrSkip();
        var probe = new NavWorldProbe(data, data.CreatePlanner());
        var emitter = new TripEmitter(probe);
        var best = JsonNode.Parse(File.ReadAllText(RealDataLocator.LegsOrSkip()))!.AsArray()
            .Where(l => l!["best_test_leg"]?.GetValue<bool>() == true).ToList();
        Assert.That(best.Count, Is.EqualTo(10));

        foreach (var leg in best)
        {
            var points = leg!["points"]!.AsArray().Select(p => (Ns: (double)p![0]!, Ew: (double)p[1]!, Z: (double)p[2]!)).ToList();
            string Nav((double Ns, double Ew, double Z) p) => string.Create(CultureInfo.InvariantCulture, $"nav:{p.Ew},{p.Ns},{p.Z}");
            var request = NavEmitRequest.Parse(JsonNode.Parse(
                $$"""{"start":"{{Nav(points[0])}}","legs":[{"kind":"walk","to":"{{Nav(points[^1])}}"}],"builder":""}""")!);
            var name = (string)leg["nav"]!;

            var result = emitter.Emit(request);

            var errors = result.Findings.Where(f => f.Sev == "error").Select(f => f.Code).ToList();
            Assert.That(errors, Does.Not.Contain("seg_blocked").And.Not.Contain("portal_near"), name);
            if (!KnownMeshProblems.Any(name.Contains))
            {
                Assert.That(result.Navs[0].Legs[0].Status, Is.EqualTo("ok"), name);
                var proven = (double)leg["length_m"]!;
                var generated = Geo.Length(result.Navs[0].Nodes.Where(n => n.IsPoint).Select(n => n.At).ToList());
                Assert.That(generated / proven, Is.LessThanOrEqualTo(1.3), name);
            }
        }
    }
}
