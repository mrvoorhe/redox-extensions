using System;
using System.Collections.Generic;
using System.Linq;

using NUnit.Framework;

using RedoxExtensions.Nav;
using RedoxExtensions.Nav.Indoor;
using RedoxExtensions.Nav.Trips;

namespace RedoxExtensions.Tests.Nav.RealData;

/// <summary>Plan-TripPlanner §11: trips on the installed NavData (skipped without it).</summary>
[TestFixture]
[Category("NavData")]
public class TripRealDataTests
{
    private NavData _data = null!;
    private TravelLinkSet _set = null!;
    private NavTripWalker _walker = null!;

    [OneTimeSetUp]
    public void Open()
    {
        _data = RealDataLocator.OpenOrSkip();
        IndoorPathfinder.TryRegister(new DatSourceOptions(), Environment.GetEnvironmentVariable);
        _set = TravelLinks.Build(_data.Atlas);
        _walker = new NavTripWalker(_data, _data.CreatePlanner(), IndoorPlanners.Current);
    }

    [OneTimeTearDown]
    public void Close()
    {
        IndoorPlanners.Register(null);
        _data?.Dispose();
    }

    private static TripProfile Level(int level, params string[] gems) => new()
    {
        Known = true, Level = level, PkStatus = 2, Vitae = false,
        Gems = gems.Select(g => new CarriedGem(g, 1, false)).ToList(),
    };

    private TripAnswer Plan(string? from, string to, TripProfile profile, int ways = 1)
    {
        var rules = new TripRules { Profile = profile };
        TripPos? start = from == null ? null : TripPlaces.Resolve(_data.Atlas, from).At;
        var place = TripPlaces.Resolve(_data.Atlas, to);
        TripGoal goal = place.Dungeon is { } lb ? new TripGoal.Dungeon(lb) : new TripGoal.Point(place.At!.Value);
        return new TripPlanner(_walker, _set.Links, l => rules.Refusal(l, _set.TownNetLandblocks),
            l => l.Kind == LinkKind.Gem && profile.Gem(l.Item!)?.UsedUp != false, _set.KnownWalks,
            new TripPlannerOptions { Ways = ways }).Plan(start, goal);
    }

    private static readonly (string? From, string To, int Level, bool Gem, bool Possible)[] Trips =
    {
        ("Holtburg", "Arwic", 275, false, true),
        ("Holtburg", "Arwic", 5, false, true),
        ("Arwic", "Yaraq", 275, false, true),
        (null, "Arwic", 275, true, true),
        (null, "Arwic", 275, false, false),
        ("Holtburg", "Arwic Mines", 275, true, true),
        ("Holtburg", "Roderick", 275, true, true),
        ("Roderick", "Holtburg", 275, false, true),
        ("Roderick", "Arwic Mines", 275, true, true),
        ("Holtburg", "Reijiri", 275, true, false),
        // Across water, and from and to more towns.
        ("Holtburg", "Shoushi", 275, false, true),
        ("Shoushi", "Sanamar", 275, false, true),
        ("Sanamar", "Holtburg", 275, false, true),
        ("Arwic", "Holtburg", 275, false, true),
        ("Holtburg", "Ambrosia Roe", 275, true, true),
        // Dungeon to dungeon, and a low level.
        ("Roderick", "Ambrosia Roe", 275, true, true),
        ("Yaraq", "Nanto", 10, false, true),
        (null, "Roderick", 275, true, true),
        (null, "Holtburg", 10, true, true),
        (null, "Reijiri", 275, true, false),
    };

    [Test]
    public void TripsPlanAndTheirStepsChain()
    {
        Assert.Multiple(() =>
        {
            foreach (var t in Trips)
            {
                var name = $"{t.From ?? "anywhere"} -> {t.To} at {t.Level}{(t.Gem ? " with the gem" : "")}";
                var profile = t.Gem ? Level(t.Level, "Town Network Sending Gem") : Level(t.Level);
                var answer = Plan(t.From, t.To, profile, t.From == "Holtburg" && t.To == "Arwic" ? 3 : 1);
                if (!t.Possible)
                {
                    Assert.That(answer.Best, Is.Null, name);
                    Assert.That(answer.Reason, Is.Not.Empty, name);
                    continue;
                }

                Assert.That(answer.Best, Is.Not.Null, $"{name}: {answer.Reason}");
                if (answer.Best is not { } best)
                    continue;
                Assert.That(best.Estimated, Is.False, name);
                Assert.That(answer.Excluded.Select(e => e.Reason), Has.None.Empty, name);
                TripPos? at = t.From == null ? null : TripPlaces.Resolve(_data.Atlas, t.From).At;
                foreach (var step in best.Steps)
                {
                    var source = step.Link == null ? step.To : step.Link.From;
                    // Each walk starts where the last step landed, and plans (Town Network walks are the file's).
                    if (at != null && source != null && step.WalkMeters > 0 && _walker.Area(at.Value) != 7)
                        Assert.That(_walker.Walk(at.Value, source.Value, step.Link?.Kind == LinkKind.Portal).Meters, Is.Not.Null,
                            $"{name}: walk to {step.Link?.Name ?? "the goal"}");
                    if (step.From != null)
                        Assert.That(step.From, Is.EqualTo(at), name);
                    at = step.To;
                }

                foreach (var other in answer.Options.Where(o => o.Signature.Length == 0))
                    Assert.That(best.Cost, Is.LessThanOrEqualTo(other.Cost), name);
            }
        });
    }
}
