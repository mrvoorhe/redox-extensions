using System.Text;

namespace RedoxExtensions.Observer.Analysis;

/// <summary>Every number of Plan-WorldObserver.md §5 in one place.  Change one here and <c>rebuild</c> applies it to all
/// history.</summary>
public static class ObserverRules
{
    // §5.1 grouping
    /// <summary>Sightings of an object that has no fixed id (generator spawns) within this distance are one entity.</summary>
    public const double GroupingMeters = 1.0;

    /// <summary>An entity is roaming when a sighting lies farther than this from the median.</summary>
    public const double RoamingMeters = 2.0;

    // §5.2 comparing with the atlas
    /// <summary>An NPC/vendor/lifestone matches an atlas record of the same type (and name) within this distance.</summary>
    public const double NpcMatchMeters = 3.0;

    /// <summary>The farthest an NPC may be from the atlas record of the same name and still count as moved.</summary>
    public const double NpcMovedMaxMeters = 50.0;

    /// <summary>A portal matches an atlas portal (or a Town Network entry/exit) within this distance.</summary>
    public const double PortalMatchMeters = 5.0;

    /// <summary>Landings farther than this from the atlas destination (or recall) are a mismatch.</summary>
    public const double DestMismatchMeters = 20.0;

    /// <summary>Moves of an NPC over this distance are listed in the exceptions report.</summary>
    public const double MovedReportMeters = 20.0;

    // §5.3 evidence thresholds
    /// <summary>Landings agree when they lie within this distance of each other.</summary>
    public const double LandingAgreementMeters = 10.0;

    /// <summary>Teleports with agreeing landings needed for a portal destination, a mismatch or a new teleport.</summary>
    public const int MinTeleports = 2;

    /// <summary>Visits that covered a record's spot before it counts as absent.</summary>
    public const int AbsentMinVisits = 3;

    /// <summary>Distinct days those visits must span.</summary>
    public const int AbsentMinDays = 2;

    /// <summary>Outdoors a visit covers a spot when the player came within this distance (measured to the centre of the
    /// visited 24 m grid square).</summary>
    public const double AbsentOutdoorMeters = 30.0;

    /// <summary>Indoors a visit covers a spot when the player was in its cell or one this many cell numbers away.</summary>
    public const int AbsentIndoorCellDistance = 1;

    /// <summary>The recorder's outdoor grid square size.</summary>
    public const double GridSquareMeters = 24.0;

    /// <summary>An entity that stays below its threshold this many days is listed in the report.</summary>
    public const int StuckBelowThresholdDays = 14;

    // §5.4 spawn groups
    /// <summary>Portal entities of one name within this distance can form a spawn group.</summary>
    public const double SpawnGroupMeters = 500.0;

    /// <summary>Two portal sightings this close in time mean both were up at once, so they are separate portals.</summary>
    public const double CoPresenceMinutes = 10.0;

    public const string SpawnGroupTag = "spawn-spot";

    // §6 avoid circles (as §9.5 of Plan-NavDataAcquisition.md)
    public const double AvoidRadius = 1.7;
    public const string AvoidUse = "steer";
    public const double AvoidZLow = -2.0;
    public const double AvoidZHigh = 3.0;

    // MonsterRecorder.md §4.2 monster spawn spots
    /// <summary>A sighting joins the nearest spot whose median is within this distance (x/y).</summary>
    public const double SpotRadius = 4.0;

    /// <summary>Spots whose medians end up closer than this merge (the older id stays).</summary>
    public const double SpotMerge = 2.5;

    /// <summary>A spot whose sightings form two groups (2+ each) farther apart than this splits.</summary>
    public const double SpotSplit = 8.0;

    /// <summary>Outdoors, sightings this far apart in height are different spots (a cliff top and the ground below).</summary>
    public const double SpotOutdoorZ = 10.0;

    /// <summary>Indoors, sightings this far apart in height are on different floors.</summary>
    public const double SpotIndoorZ = 3.0;

    /// <summary>A spot seen only moving is still a spawn point (quality <c>ok</c>, not <c>moving</c>) when at least
    /// <see cref="FixedMinSightings"/> sightings were within this of it: monsters on a busy farm spot are chasing
    /// someone 2 s after they appear, but they appear at the same place each time; ones first seen mid-chase scatter.</summary>
    public const double RepeatMeters = 1.0;

    public const double WeightStill = 1.0;
    public const double WeightUnknown = 0.5;
    public const double WeightMoving = 0.2;
    public const double WeightSeed = 0.5;

    /// <summary>A spot is <c>fixed</c> when one name has this share of 3+ sightings.</summary>
    public const double FixedShare = 0.95;
    public const int FixedMinSightings = 3;

    /// <summary>A spot is <c>mixed</c> when two or more names each have this share.</summary>
    public const double MixedShare = 0.05;

    /// <summary>A session visited an outdoor spot when the player stood in a 24 m square whose centre is this close.</summary>
    public const double SpotVisitMeters = 60.0;

    /// <summary>Game-hour buckets per day: 8 of 2 AC hours each (an AC day has 16 hours).</summary>
    public const int HourBuckets = 8;

    /// <summary>The first recorder version that writes <c>mob</c> records; only its sessions count as visits.</summary>
    public const string MobRecorderVersion = "1.1.0";

    /// <summary>Parts of a gem's name that say it is tied to one character (never published).</summary>
    public static readonly string[] TiedGemHints =
    {
        "tied", "portal recall", "recall gem", "primary", "secondary", "lifestone recall",
    };

    public static bool IsTiedGem(string name)
    {
        foreach (var hint in TiedGemHints)
            if (name.Contains(hint, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    /// <summary>Object ids with a high nibble of 7 are ACE <c>landblock_instance</c> spawns: they keep their id between
    /// restarts.</summary>
    public static bool IsFixedObjectId(long id) => (((uint)(int)id) >> 28) == 7;

    /// <summary>Lower-case kebab slug of a name: letters and digits, everything else becomes one dash.</summary>
    public static string Slug(string name)
    {
        var sb = new StringBuilder();
        var dash = false;
        foreach (var c in name)
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                if (dash && sb.Length > 0) sb.Append('-');
                dash = false;
                sb.Append(c);
            }
            else if (c is >= 'A' and <= 'Z')
            {
                if (dash && sb.Length > 0) sb.Append('-');
                dash = false;
                sb.Append((char)(c + 32));
            }
            else
            {
                dash = true;
            }
        }

        return sb.Length == 0 ? "x" : sb.ToString();
    }

    /// <summary>The landblock of a landcell as 4 lower-case hex digits.</summary>
    public static string LandblockHex(uint landcell) => (landcell >> 16).ToString("x4");
}
