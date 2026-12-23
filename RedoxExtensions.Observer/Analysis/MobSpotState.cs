using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using RedoxExtensions.Nav;

namespace RedoxExtensions.Observer.Analysis;

/// <summary>What a spot knows about one monster name.</summary>
public sealed class MobNameState
{
    public int Count { get; set; }
    public DateTime Last { get; set; }
    public SortedSet<long> Wcids { get; set; } = new();
    public SortedDictionary<string, int> Species { get; set; } = new(StringComparer.Ordinal);
    public int? LevelMin { get; set; }
    public int? LevelMax { get; set; }

    [JsonIgnore]
    public string? TopSpecies => Species.Count == 0 ? null : Species.OrderByDescending(s => s.Value).ThenBy(s => s.Key, StringComparer.Ordinal).First().Key;

    public void Add(MobNameState o)
    {
        Count += o.Count;
        if (o.Last > Last) Last = o.Last;
        Wcids.UnionWith(o.Wcids);
        foreach (var (s, n) in o.Species) Species[s] = Species.GetValueOrDefault(s) + n;
        LevelMin = LevelMin is { } a && o.LevelMin is { } b ? Math.Min(a, b) : LevelMin ?? o.LevelMin;
        LevelMax = LevelMax is { } c && o.LevelMax is { } d ? Math.Max(c, d) : LevelMax ?? o.LevelMax;
    }
}

/// <summary>One position kept for a spot's median, spread and split check.</summary>
/// <param name="H">A hash of the sighting; the spot keeps the lowest ones.</param>
/// <param name="R">Seen by a recorder (not imported).</param>
public readonly record struct MobSample(ulong H, double X, double Y, double Z, double W, bool R);

/// <summary>
/// A spawn spot (MonsterRecorder.md §4.2) as counts plus a capped sample of positions, so that adding a sighting costs the
/// same for a spot seen twice and one seen ten thousand times.  The counts are exact.  The sample keeps the
/// <see cref="SampleSize"/> sightings with the lowest hash: an even pick that doesn't depend on the order they came in.
/// </summary>
public sealed class MobSpotState
{
    public const int SampleSize = 64;
    private const int SampleBytesEach = 41;

    // Columns of mob_spot (0 / "" = not saved yet).
    [JsonIgnore] public long Row { get; set; }
    [JsonIgnore] public string Id { get; set; } = "";
    [JsonIgnore] public ushort Landblock { get; set; }
    [JsonIgnore] public bool Indoor { get; set; }
    [JsonIgnore] public double X { get; set; }
    [JsonIgnore] public double Y { get; set; }
    [JsonIgnore] public double Z { get; set; }
    [JsonIgnore] public int Visits { get; set; }

    // The state column.
    public int Total { get; set; }

    /// <summary>Sightings by a recorder (not imported), and those of them not known to be moving.</summary>
    public int Real { get; set; }
    public int NotMoving { get; set; }
    public DateTime First { get; set; } = DateTime.MaxValue;
    public DateTime Last { get; set; } = DateTime.MinValue;
    public SortedSet<string> Days { get; set; } = new(StringComparer.Ordinal);
    public int[] Hours { get; set; } = new int[ObserverRules.HourBuckets];
    public Dictionary<string, MobNameState> Names { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Indoors: sightings per landcell, and per guessed cell (imported data).</summary>
    public SortedDictionary<uint, int> Cells { get; set; } = new();
    public SortedDictionary<uint, int> GuessedCells { get; set; } = new();
    [JsonIgnore] public List<MobSample> Sample { get; private set; } = new();

    /// <summary>The sample as it is saved: 41 bytes each, base64 (as JSON it was most of a pass's work).</summary>
    [JsonPropertyName("Sample")]
    public byte[] SampleBytes
    {
        get
        {
            var bytes = new byte[Sample.Count * SampleBytesEach];
            for (var i = 0; i < Sample.Count; i++)
            {
                var at = bytes.AsSpan(i * SampleBytesEach);
                var s = Sample[i];
                BinaryPrimitives.WriteUInt64LittleEndian(at, s.H);
                BinaryPrimitives.WriteDoubleLittleEndian(at[8..], s.X);
                BinaryPrimitives.WriteDoubleLittleEndian(at[16..], s.Y);
                BinaryPrimitives.WriteDoubleLittleEndian(at[24..], s.Z);
                BinaryPrimitives.WriteDoubleLittleEndian(at[32..], s.W);
                at[40] = s.R ? (byte)1 : (byte)0;
            }

            return bytes;
        }
        set
        {
            Sample = new List<MobSample>(SampleSize + 1);
            for (var i = 0; i + SampleBytesEach <= value.Length; i += SampleBytesEach)
            {
                var at = value.AsSpan(i);
                Sample.Add(new MobSample(BinaryPrimitives.ReadUInt64LittleEndian(at), BinaryPrimitives.ReadDoubleLittleEndian(at[8..]),
                    BinaryPrimitives.ReadDoubleLittleEndian(at[16..]), BinaryPrimitives.ReadDoubleLittleEndian(at[24..]),
                    BinaryPrimitives.ReadDoubleLittleEndian(at[32..]), at[40] != 0));
            }
        }
    }

    public double Spread { get; set; }
    public uint Cell { get; set; }
    public string Kind { get; set; } = "unknown";
    public string Quality { get; set; } = "ok";

    // Of the pass that is changing it.
    [JsonIgnore] public bool Changed { get; set; }

    /// <summary>Sightings that joined in this pass (their <c>mob_sighting</c> rows).</summary>
    [JsonIgnore] public List<(long Row, MobSighting S)> Joined { get; } = new();

    /// <summary>Saved spots merged into this one: their sightings follow when it is saved.</summary>
    [JsonIgnore] public List<long> MergedRows { get; } = new();

    [JsonIgnore] public CellPos Pos => new(Cell, X, Y, Z);

    public string ToState() => JsonSerializer.Serialize(this);

    public static MobSpotState FromState(string json) => JsonSerializer.Deserialize<MobSpotState>(json)!;

    public IEnumerable<KeyValuePair<string, MobNameState>> NamesByCount() =>
        Names.OrderByDescending(n => n.Value.Count).ThenBy(n => n.Key, StringComparer.Ordinal);

    public void Add(long row, MobSighting s)
    {
        Changed = true;
        if (row != 0) Joined.Add((row, s));
        Total++;
        if (!s.Seed)
        {
            Real++;
            if (s.Still != false) NotMoving++;
        }

        if (s.Time < First) First = s.Time;
        if (s.Time > Last) Last = s.Time;
        Days.Add(s.Date);
        if (s.GameHour is { } h) Hours[MobSpots.HourBucket(h)]++;
        if (!Names.TryGetValue(s.Name, out var n)) Names[s.Name] = n = new MobNameState();
        n.Count++;
        if (s.Time > n.Last) n.Last = s.Time;
        if (s.Wcid is { } w) n.Wcids.Add(w);
        if (s.Species is { } sp) n.Species[sp] = n.Species.GetValueOrDefault(sp) + 1;
        if (s.Level is > 0)
        {
            n.LevelMin = Math.Min(n.LevelMin ?? int.MaxValue, s.Level.Value);
            n.LevelMax = Math.Max(n.LevelMax ?? 0, s.Level.Value);
        }

        if (Indoor)
        {
            var cells = s.CellGuess ? GuessedCells : Cells;
            cells[s.At.Landcell] = cells.GetValueOrDefault(s.At.Landcell) + 1;
        }

        // The median barely moves once there are many; Describe takes it again before the spot is saved.
        if (Keep(new MobSample(Hash(s), s.At.X, s.At.Y, s.At.Z, s.Weight, !s.Seed)) && (Total <= 32 || (Total & (Total - 1)) == 0))
            Locate();
    }

    /// <summary>Takes in everything another spot has.</summary>
    public void Merge(MobSpotState o)
    {
        Changed = true;
        Total += o.Total;
        Real += o.Real;
        NotMoving += o.NotMoving;
        if (o.First < First) First = o.First;
        if (o.Last > Last) Last = o.Last;
        Days.UnionWith(o.Days);
        for (var i = 0; i < Hours.Length; i++) Hours[i] += o.Hours[i];
        foreach (var (name, n) in o.Names)
        {
            if (!Names.TryGetValue(name, out var mine)) Names[name] = mine = new MobNameState();
            mine.Add(n);
        }

        foreach (var (c, n) in o.Cells) Cells[c] = Cells.GetValueOrDefault(c) + n;
        foreach (var (c, n) in o.GuessedCells) GuessedCells[c] = GuessedCells.GetValueOrDefault(c) + n;
        foreach (var s in o.Sample) Keep(s);
        Joined.AddRange(o.Joined);
        MergedRows.AddRange(o.MergedRows);
        if (o.Row != 0) MergedRows.Add(o.Row);
        Locate();
    }

    private bool Keep(MobSample s)
    {
        if (Sample.Count >= SampleSize && s.H >= Sample[^1].H) return false;
        var at = Sample.FindIndex(o => s.H < o.H);
        Sample.Insert(at < 0 ? Sample.Count : at, s);
        if (Sample.Count > SampleSize) Sample.RemoveAt(Sample.Count - 1);
        return true;
    }

    /// <summary>FNV-1a of what identifies the sighting, with a final mix.</summary>
    private static ulong Hash(MobSighting s)
    {
        var h = 14695981039346656037UL;
        void Mix(ulong v)
        {
            for (var i = 0; i < 8; i++)
            {
                h = (h ^ (v & 0xFF)) * 1099511628211UL;
                v >>= 8;
            }
        }

        Mix((ulong)s.Time.Ticks);
        Mix((ulong)s.ObjId);
        Mix(BitConverter.DoubleToUInt64Bits(s.At.X));
        Mix(BitConverter.DoubleToUInt64Bits(s.At.Y));
        h ^= h >> 33;
        h *= 0xff51afd7ed558ccdUL;
        return h ^ (h >> 33);
    }

    /// <summary>The weighted median of x, y and z.</summary>
    private void Locate()
    {
        X = MobSpots.WeightedQuantile(Sample.Select(s => (s.X, s.W)), 0.5);
        Y = MobSpots.WeightedQuantile(Sample.Select(s => (s.Y, s.W)), 0.5);
        Z = MobSpots.WeightedQuantile(Sample.Select(s => (s.Z, s.W)), 0.5);
    }

    /// <summary>Position, spread, cell, quality and kind (MonsterRecorder.md §4.2, §4.3).</summary>
    public void Describe()
    {
        Locate();
        Spread = MobSpots.WeightedQuantile(Sample.Select(s => (MobSpots.Dist(s.X, s.Y, X, Y), s.W)), 0.8);
        Cell = Indoor
            ? (Cells.Count > 0 ? Cells : GuessedCells).OrderByDescending(c => c.Value).ThenBy(c => c.Key).First().Key
            : MobSpots.OutdoorCell(Landblock, X, Y);
        var repeated = Sample.Count(s => s.R && MobSpots.Dist(s.X, s.Y, X, Y) <= ObserverRules.RepeatMeters) >= ObserverRules.FixedMinSightings;
        Quality = Real == 0 ? "seed" : NotMoving == 0 && !repeated ? "moving" : "ok";
        var top = Names.Values.Max(n => n.Count);
        if (Total >= ObserverRules.FixedMinSightings && top >= ObserverRules.FixedShare * Total) Kind = "fixed";
        else if (Names.Values.Count(n => n.Count >= ObserverRules.MixedShare * Total) >= 2) Kind = "mixed";
        else Kind = "unknown";
    }

    /// <summary>The centers of two groups of 2+ sampled positions farther apart than <see cref="ObserverRules.SpotSplit"/>,
    /// or null when the spot holds together.</summary>
    public ((double X, double Y) A, (double X, double Y) B)? SplitCenters()
    {
        if (Sample.Count < 4) return null;
        var far = Sample.MaxBy(s => MobSpots.Dist(s.X, s.Y, X, Y));
        var other = Sample.MaxBy(s => MobSpots.Dist(s.X, s.Y, far.X, far.Y));
        double ax = far.X, ay = far.Y, bx = other.X, by = other.Y;
        if (MobSpots.Dist(ax, ay, bx, by) <= ObserverRules.SpotSplit) return null; // the medians can't be farther apart
        List<MobSample> ga = new(), gb = new();
        for (var round = 0; round < 3; round++)
        {
            ga = Sample.Where(s => NearA(s.X, s.Y)).ToList();
            gb = Sample.Where(s => !NearA(s.X, s.Y)).ToList();
            if (ga.Count == 0 || gb.Count == 0) return null;
            ax = MobSpots.WeightedQuantile(ga.Select(s => (s.X, s.W)), 0.5);
            ay = MobSpots.WeightedQuantile(ga.Select(s => (s.Y, s.W)), 0.5);
            bx = MobSpots.WeightedQuantile(gb.Select(s => (s.X, s.W)), 0.5);
            by = MobSpots.WeightedQuantile(gb.Select(s => (s.Y, s.W)), 0.5);
        }

        if (ga.Count < 2 || gb.Count < 2 || MobSpots.Dist(ax, ay, bx, by) <= ObserverRules.SpotSplit) return null;
        return ((ax, ay), (bx, by));

        bool NearA(double x, double y) => MobSpots.Dist(x, y, ax, ay) <= MobSpots.Dist(x, y, bx, by);
    }
}
