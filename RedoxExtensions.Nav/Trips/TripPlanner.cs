using System.Diagnostics;
using RynthNav.Routing;

namespace RedoxExtensions.Nav.Trips;

/// <summary>One walk's answer.  <paramref name="Meters"/> null = no way, with <paramref name="Why"/>.</summary>
/// <param name="Unknown">The length is a guess (no way to plan it here).</param>
public sealed record TripWalk(double? Meters, bool Unknown = false, string? Note = null, string? Warning = null, string? Why = null);

/// <summary>What the planner knows of the world: which positions can walk to each other, and how far it is.</summary>
public interface ITripWalker
{
    /// <summary>The dungeon landblock the position is in; 0 = on the map (outdoors and buildings).</summary>
    ushort Area(TripPos p);

    /// <summary>A lower bound on the walk between two positions of one area, cheap to work out.  Null = no walk
    /// (another landmass).</summary>
    double? Bound(TripPos from, TripPos to);

    /// <summary>The walk planned for real.</summary>
    TripWalk Walk(TripPos from, TripPos to, bool intoPortal);
}

public abstract record TripGoal
{
    public sealed record Point(TripPos At) : TripGoal;

    /// <summary>Anywhere in a dungeon.</summary>
    public sealed record Dungeon(ushort Landblock) : TripGoal;

    /// <summary>Through one of these links.</summary>
    public sealed record Through(IReadOnlySet<string> LinkIds, string Name) : TripGoal;
}

public sealed class TripPlannerOptions
{
    public const double WalkSpeed = 10.0;
    public const double RetailPenalty = 15.0;
    public const double UsedUpPenalty = 120.0;
    public const double NpcSeconds = 30.0;

    /// <summary>Ways to return, the best one included.</summary>
    public int Ways { get; init; } = 3;

    public int MaxRealWalks { get; init; } = 80;

    public double MaxSeconds { get; init; } = 20;
}

/// <summary>One step: a walk to a link and taking it, or (no <see cref="Link"/>) the final walk.</summary>
public sealed record TripStep(TravelLink? Link, TripPos? From, TripPos To, double WalkMeters, double Seconds, IReadOnlyList<string> Notes);

public sealed record TripRoute(IReadOnlyList<TripStep> Steps, double Seconds, double Cost, double WalkMeters, bool Estimated,
                               IReadOnlyList<string> Warnings)
{
    public string Signature => string.Join("|", Steps.Where(s => s.Link != null).Select(s => s.Link!.Id));
}

/// <summary>A link that would have made a faster trip, and why it was not used.</summary>
public sealed record TripExcluded(TravelLink Link, string Reason);

public sealed class TripAnswer
{
    public TripRoute? Best { get; init; }

    public IReadOnlyList<TripRoute> Options { get; init; } = Array.Empty<TripRoute>();

    public IReadOnlyList<TripExcluded> Excluded { get; init; } = Array.Empty<TripExcluded>();

    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();

    /// <summary>Why there is no way, when <see cref="Best"/> is null.</summary>
    public string? Reason { get; init; }

    public int RealWalks { get; init; }

    /// <summary>The portal the goal point stands in: whoever gets there is taken through it.</summary>
    public TravelLink? GoalPortal { get; init; }
}

/// <summary>
/// Dijkstra over link landings (Plan-TripPlanner §4).  Walks are costed by their lower bound until they are part of a
/// best route, then planned for real and searched again, so only a few of the thousands possible are ever planned.
/// Since a bound is never more than the real length, a best route whose walks are all real is the best one there is.
/// </summary>
public sealed class TripPlanner
{
    private const int ExcludedRounds = 6;

    /// <summary>A landing in a dungeon from which this many walks failed and none worked is taken as a place the
    /// planner can't walk from (Facility Hub's platform): each such failure can cost seconds.</summary>
    private const int DeadLandingWalks = 3;
    private const int Anywhere = -1;

    private readonly ITripWalker _walker;
    private readonly TripPlannerOptions _options;
    private readonly IReadOnlyList<TravelLink> _links;
    private readonly Func<TravelLink, string?> _refusal;
    private readonly Func<TravelLink, bool> _usedUp;

    private readonly List<TripPos> _spots = new();
    private readonly List<ushort> _areas = new();
    private readonly Dictionary<(uint, long, long, long), int> _spotIds = new();
    private readonly int[] _src, _land;
    private readonly string?[] _why;
    private readonly Dictionary<ushort, List<int>> _sources = new();
    private readonly List<int> _anywhere = new();
    private readonly Dictionary<(int, int), double> _known = new();
    private readonly Dictionary<(int, int, bool), TripWalk> _walked = new();
    private readonly Dictionary<int, int> _failedFrom = new();
    private readonly HashSet<int> _workedFrom = new();
    private readonly Dictionary<int, string> _dead = new();

    /// <param name="refusal">Why a link may not be used; null = it may.</param>
    /// <param name="usedUp">A gem that is (or may be) used up by taking it.</param>
    public TripPlanner(ITripWalker walker, IReadOnlyList<TravelLink> links, Func<TravelLink, string?>? refusal = null,
                       Func<TravelLink, bool>? usedUp = null, IReadOnlyList<KnownWalk>? known = null, TripPlannerOptions? options = null)
    {
        _walker = walker;
        _links = links;
        _refusal = refusal ?? (_ => null);
        _usedUp = usedUp ?? (l => l.Kind == LinkKind.Gem);
        _options = options ?? new TripPlannerOptions();
        _src = new int[links.Count];
        _land = new int[links.Count];
        _why = new string?[links.Count];
        for (var i = 0; i < links.Count; i++)
        {
            _why[i] = _refusal(links[i]);
            _src[i] = links[i].From is { } f ? Spot(f) : Anywhere;
            _land[i] = Spot(links[i].Land);
            if (_src[i] == Anywhere)
            {
                _anywhere.Add(i);
                continue;
            }

            if (!_sources.TryGetValue(_areas[_src[i]], out var list))
                _sources[_areas[_src[i]]] = list = new List<int>();
            list.Add(i);
        }

        AddKnown(known ?? Array.Empty<KnownWalk>());
    }

    private int Spot(TripPos p)
    {
        var at = p.At;
        var key = (p.Cell, at is { } a ? (long)Math.Round(a.X * 2) : long.MinValue, at is { } b ? (long)Math.Round(b.Y * 2) : long.MinValue,
            at is { HasZ: true } c ? (long)Math.Round(c.Z * 2) : long.MinValue);
        if (_spotIds.TryGetValue(key, out var id))
            return id;
        id = _spots.Count;
        _spots.Add(p);
        _areas.Add(_walker.Area(p));
        _spotIds[key] = id;
        return id;
    }

    private void AddKnown(IReadOnlyList<KnownWalk> known)
    {
        List<int> Near(TripPos p) => Enumerable.Range(0, _spots.Count)
            .Where(i => _spots[i].Cell == p.Cell && _spots[i].At is { } a && p.At is { } b && a.FlatDistanceTo(b) <= 1.5)
            .ToList();
        foreach (var w in known)
        foreach (var from in Near(w.From))
        foreach (var to in Near(w.To))
            _known[(from, to)] = w.Meters;
    }

    private double Cost(int link)
    {
        var l = _links[link];
        var cost = RealSeconds(l);
        if (l.Kind == LinkKind.Portal && l.Retail)
            cost += TripPlannerOptions.RetailPenalty;
        if (l.Kind == LinkKind.Gem && _usedUp(l))
            cost += TripPlannerOptions.UsedUpPenalty;
        return cost;
    }

    /// <summary>How long taking the link really takes (the planner's preferences not counted).</summary>
    public static double RealSeconds(TravelLink l)
    {
        var t = new TripTimes();
        var seconds = l.Kind == LinkKind.Recall ? t.SpellCastSeconds + t.SpaceSeconds : t.PortalSeconds + t.SpaceSeconds;
        return l.Kind == LinkKind.Npc ? seconds + TripPlannerOptions.NpcSeconds : seconds;
    }

    private sealed class Query
    {
        public required int Start;
        public required TripGoal Goal;
        public int GoalSpot = Anywhere;
    }

    /// <summary>One hop of a path: from a spot (-1 = anywhere) through a link (-1 = the final walk).</summary>
    private readonly record struct Hop(int From, int Link, int To);

    private sealed record Found(List<Hop> Hops, double Cost, bool Priced);

    private sealed class Budget
    {
        public required int Walks;
        public required Stopwatch Clock;
        public required double Seconds;
        public bool Spent => Walks <= 0 || Clock.Elapsed.TotalSeconds >= Seconds;
    }

    private static bool Free(int from, int to) => from == to;

    /// <summary>The walk's meters as known now: real when planned, else its bound.  Null = no way.</summary>
    private double? Meters(int from, int to, bool intoPortal)
    {
        if (Free(from, to))
            return 0;
        if (_known.TryGetValue((from, to), out var k))
            return k;
        if (_dead.ContainsKey(from) && !_walked.ContainsKey((from, to, intoPortal)))
            return null;
        return _walked.TryGetValue((from, to, intoPortal), out var w) ? w.Meters : _walker.Bound(_spots[from], _spots[to]);
    }

    private bool Priced(int from, int to, bool intoPortal) =>
        Free(from, to) || _known.ContainsKey((from, to)) || _walked.ContainsKey((from, to, intoPortal)) || _dead.ContainsKey(from);

    private bool IntoPortal(Hop h) => h.Link >= 0 && _links[h.Link].Kind == LinkKind.Portal;

    private void Price(int from, int to, bool intoPortal, Budget budget)
    {
        budget.Walks--;
        var walk = _walker.Walk(_spots[from], _spots[to], intoPortal);
        // A path's ends are snapped to the mesh, which can make it a little shorter than the bound.
        if (walk.Meters is { } m && _walker.Bound(_spots[from], _spots[to]) is { } bound && m < bound)
            walk = walk with { Meters = bound };
        _walked[(from, to, intoPortal)] = walk;
        if (walk.Meters != null)
        {
            _workedFrom.Add(from);
            return;
        }

        _failedFrom[from] = _failedFrom.GetValueOrDefault(from) + 1;
        if (_areas[from] != 0 && !_workedFrom.Contains(from) && _failedFrom[from] >= DeadLandingWalks)
        {
            _dead[from] = FormattableString.Invariant(
                $"can't walk from {_spots[from].Cell:X8} in dungeon {_areas[from]:X4} ({DeadLandingWalks} walks failed, e.g. {Short(walk.Why)}): other ways on from there weren't tried");
        }
    }

    /// <summary>A walk's failure without the planner's attempt log.</summary>
    private static string Short(string? why) => why == null ? "no way" : why.Split(" [")[0];

    /// <summary>When every walk tried from the start, or to the goal, failed: that, and why.</summary>
    private string? BlockedEnd(Query q)
    {
        string? Blocked(int spot, bool from, string what)
        {
            var tried = _walked.Where(w => (from ? w.Key.Item1 : w.Key.Item2) == spot).Select(w => w.Value).ToList();
            return tried.Count > 0 && tried.All(w => w.Meters == null) ? $"can't walk {what} ({Short(tried[0].Why)})" : null;
        }

        return (q.Start != Anywhere ? Blocked(q.Start, true, "from the start") : null)
               ?? (q.GoalSpot != Anywhere ? Blocked(q.GoalSpot, false, "to the goal") : null);
    }

    private Found? Dijkstra(Query q, Func<int, bool> allowed, bool pricedOnly)
    {
        var goal = _spots.Count;
        var start = q.Start == Anywhere ? goal + 1 : q.Start;
        var dist = new double[goal + 2];
        var prev = new Hop[goal + 2];
        Array.Fill(dist, double.PositiveInfinity);
        dist[start] = 0;
        var queue = new PriorityQueue<int, double>();
        queue.Enqueue(start, 0);

        void Relax(int from, int link, int to, double cost)
        {
            if (cost >= dist[to] || cost >= dist[goal])
                return;
            dist[to] = cost;
            prev[to] = new Hop(from == goal + 1 ? Anywhere : from, link, to);
            queue.Enqueue(to, cost);
        }

        void Take(int u, int link, double walkSeconds)
        {
            var target = q.Goal is TripGoal.Through t && t.LinkIds.Contains(_links[link].Id) ? goal : _land[link];
            Relax(u, link, target, dist[u] + walkSeconds + Cost(link));
        }

        while (queue.TryDequeue(out var u, out var d))
        {
            if (u == goal)
                break;
            if (d > dist[u])
                continue;
            if (u == start)
            {
                foreach (var i in _anywhere)
                    if (allowed(i))
                        Take(u, i, 0);
            }

            if (u == goal + 1)
                continue;

            if (q.Goal is TripGoal.Dungeon dungeon && _areas[u] == dungeon.Landblock)
                Relax(u, -1, goal, dist[u]);
            else if (q.Goal is TripGoal.Point && _areas[u] == _areas[q.GoalSpot]
                     && (!pricedOnly || Priced(u, q.GoalSpot, false)) && Meters(u, q.GoalSpot, false) is { } last)
                Relax(u, -1, goal, dist[u] + last / TripPlannerOptions.WalkSpeed);

            if (!_sources.TryGetValue(_areas[u], out var sources))
                continue;
            foreach (var i in sources)
            {
                if (!allowed(i))
                    continue;
                // Cheap test before the bound: the teleport alone is already too dear.
                var target = q.Goal is TripGoal.Through t && t.LinkIds.Contains(_links[i].Id) ? goal : _land[i];
                if (d + Cost(i) >= Math.Min(dist[target], dist[goal]))
                    continue;
                var intoPortal = _links[i].Kind == LinkKind.Portal;
                if (pricedOnly && !Priced(u, _src[i], intoPortal))
                    continue;
                if (Meters(u, _src[i], intoPortal) is { } m)
                    Take(u, i, m / TripPlannerOptions.WalkSpeed);
            }
        }

        if (double.IsPositiveInfinity(dist[goal]))
            return null;
        var hops = new List<Hop>();
        for (var v = goal; v != start; )
        {
            var h = prev[v];
            hops.Add(h);
            v = h.From == Anywhere ? goal + 1 : h.From;
        }

        hops.Reverse();
        var priced = hops.All(h => h.From == Anywhere || Target(h, q) is var to && (to == Anywhere || Priced(h.From, to, IntoPortal(h))));
        return new Found(hops, dist[goal], priced);
    }

    /// <summary>Where a hop's walk goes: the link's entrance, or the goal; -1 when it has no walk.</summary>
    private int Target(Hop h, Query q) => h.Link >= 0 ? _src[h.Link] : q.Goal is TripGoal.Point ? q.GoalSpot : Anywhere;

    private Found? Search(Query q, Func<int, bool> allowed, Budget budget)
    {
        while (true)
        {
            var found = Dijkstra(q, allowed, false);
            if (found == null || found.Priced)
                return found;
            if (budget.Spent)
            {
                // Walking all the way is always compared, so the answer is never slower than it.
                if (q.Start != Anywhere && q.GoalSpot != Anywhere && !Priced(q.Start, q.GoalSpot, false))
                    Price(q.Start, q.GoalSpot, false, budget);
                return Dijkstra(q, allowed, true) ?? found;
            }
            foreach (var h in found.Hops)
            {
                var to = Target(h, q);
                if (h.From != Anywhere && to != Anywhere && !Priced(h.From, to, IntoPortal(h)) && !budget.Spent)
                    Price(h.From, to, IntoPortal(h), budget);
            }
        }
    }

    private Budget NewBudget(Stopwatch clock) => new() { Walks = _options.MaxRealWalks, Clock = clock, Seconds = _options.MaxSeconds };

    private TripRoute Route(Query q, Found found)
    {
        var steps = new List<TripStep>();
        var warnings = new List<string>();
        var estimated = false;
        double seconds = 0, meters = 0;
        foreach (var h in found.Hops)
        {
            var link = h.Link >= 0 ? _links[h.Link] : null;
            var to = Target(h, q);
            var notes = new List<string>();
            var walk = 0.0;
            if (h.From != Anywhere && to != Anywhere)
            {
                var intoPortal = IntoPortal(h);
                walk = Meters(h.From, to, intoPortal) ?? 0;
                if (!Priced(h.From, to, intoPortal))
                {
                    estimated = true;
                    notes.Add("walk not planned (out of planning budget): straight-line length");
                }
                else if (!Free(h.From, to) && _walked.TryGetValue((h.From, to, intoPortal), out var real))
                {
                    if (real.Unknown)
                        estimated = true;
                    if (real.Note != null)
                        notes.Add(real.Note);
                    if (real.Warning != null)
                        warnings.Add(real.Warning);
                }
            }

            var time = walk / TripPlannerOptions.WalkSpeed;
            meters += walk;
            // The last step's own landing: a spot stands for every position within half a metre of it.
            TripPos? from = steps.Count > 0 ? steps[^1].To : h.From == Anywhere ? null : _spots[h.From];
            if (link == null)
            {
                // Arriving in a dungeon, or a landing already on the spot, needs no walk step.
                if (walk < 0.5)
                    continue;
                steps.Add(new TripStep(null, from, _spots[to], walk, time, notes));
            }
            else
            {
                time += RealSeconds(link);
                notes.AddRange(link.Notes);
                if (link.Kind == LinkKind.Gem && _usedUp(link))
                    notes.Add("may be used up: costed as dearer than it takes");
                steps.Add(new TripStep(link, from, link.Land, walk, time, notes));
            }

            seconds += time;
        }

        return new TripRoute(steps, seconds, found.Cost, meters, estimated, warnings);
    }

    public TripAnswer Plan(TripPos? start, TripGoal goal)
    {
        var q = new Query { Start = start is { } s ? Spot(s) : Anywhere, Goal = goal };
        if (goal is TripGoal.Point p)
            q.GoalSpot = Spot(p.At);
        var clock = Stopwatch.StartNew();
        var budget = NewBudget(clock);
        bool Usable(int i) => _why[i] == null;

        var best = Search(q, Usable, budget);
        var warnings = new List<string>();
        if (budget.Spent)
            warnings.Add($"planning budget ({_options.MaxRealWalks} walks, {_options.MaxSeconds:0} s) spent: there may be a faster way");
        var walksUsed = _options.MaxRealWalks - budget.Walks;

        TripRoute? route = null;
        IReadOnlyList<TripRoute> others = Array.Empty<TripRoute>();
        var otherBudget = NewBudget(clock);
        if (best != null)
        {
            route = Route(q, best);
            warnings.AddRange(route.Warnings);
            others = Alternatives(q, best, otherBudget);
        }

        var excludedBudget = NewBudget(clock);
        var excluded = Excluded(q, best, excludedBudget);
        if (best != null && (excludedBudget.Spent || otherBudget.Spent))
            warnings.Add("planning budget spent: the other ways and the list of links not used may be incomplete");

        var goalPortal = goal is TripGoal.Point { At: var spot } ? PortalAt(spot) : null;
        if (goalPortal != null)
            warnings.Add($"the goal stands in the portal \"{goalPortal.Name}\": getting there means being taken through it (portal:{goalPortal.Name} does that on purpose)");

        warnings.AddRange(_dead.Values);
        var blocked = BlockedEnd(q);
        return new TripAnswer
        {
            Best = route, Options = others, Excluded = excluded, Warnings = warnings.Distinct().ToList(), RealWalks = walksUsed,
            GoalPortal = goalPortal,
            Reason = route != null ? null : NoWay(q, excluded) + (blocked != null ? "; " + blocked : ""),
        };
    }

    private const double InPortalMeters = 1.5;

    private TravelLink? PortalAt(TripPos spot) => spot.At is not { } at ? null : _links.FirstOrDefault(l =>
        l.Kind == LinkKind.Portal && l.From is { At: { } from } source && source.Cell >> 16 == spot.Cell >> 16
        && from.FlatDistanceTo(at) <= InPortalMeters && (!from.HasZ || !at.HasZ || Math.Abs(from.Z - at.Z) <= 3));

    /// <summary>The other ways: the last one found without each of its links in turn, cheapest first (as PortalRoute
    /// does), with walking all the way among them when it can be done.</summary>
    private List<TripRoute> Alternatives(Query q, Found best, Budget budget)
    {
        var result = new List<TripRoute>();
        if (_options.Ways <= 1)
            return result;
        static string Signature(Found f) => string.Join(",", f.Hops.Where(h => h.Link >= 0).Select(h => h.Link));
        var seen = new HashSet<string> { Signature(best) };
        var candidates = new List<(Found Found, HashSet<int> Bans)>();

        TripRoute? walking = null;
        if (q.Goal is TripGoal.Point && q.Start != Anywhere && best.Hops.Any(h => h.Link >= 0)
            && Search(q, _ => false, budget) is { } walk)
        {
            walking = Route(q, walk);
            seen.Add(Signature(walk));
        }

        var last = (Found: best, Bans: new HashSet<int>());
        var wanted = _options.Ways - 1 - (walking == null ? 0 : 1);
        while (result.Count < wanted)
        {
            foreach (var link in last.Found.Hops.Where(h => h.Link >= 0).Select(h => h.Link))
            {
                if (budget.Spent)
                    break;
                var bans = new HashSet<int>(last.Bans) { link };
                if (Search(q, i => _why[i] == null && !bans.Contains(i), budget) is { } f && seen.Add(Signature(f)))
                    candidates.Add((f, bans));
            }

            if (candidates.Count == 0)
                break;
            last = candidates.OrderBy(c => c.Found.Cost).First();
            candidates.Remove(last);
            result.Add(Route(q, last.Found));
        }

        if (walking != null)
            result.Add(walking);
        return result.OrderBy(r => r.Cost).ToList();
    }

    /// <summary>The refused links of the best way that ignores the refusals, while it is faster than ours.</summary>
    private List<TripExcluded> Excluded(Query q, Found? best, Budget budget)
    {
        var result = new List<TripExcluded>();
        var shown = new HashSet<int>();
        for (var round = 0; round < ExcludedRounds && !budget.Spent; round++)
        {
            // A destroyed portal can never be taken, so it makes no route faster.
            var found = Search(q, i => !shown.Contains(i) && !TripRules.IsDestroyed(_links[i]), budget);
            if (found == null || best != null && found.Cost >= best.Cost - 0.5)
                break;
            var refused = found.Hops.Where(h => h.Link >= 0 && _why[h.Link] != null).Select(h => h.Link).ToList();
            if (refused.Count == 0)
                break;
            foreach (var i in refused)
            {
                shown.Add(i);
                result.Add(new TripExcluded(_links[i], _why[i]!));
            }
        }

        return result;
    }

    private string NoWay(Query q, IReadOnlyList<TripExcluded> excluded)
    {
        var needs = string.Join("; ", excluded.Take(4).Select(e => $"\"{e.Link.Name}\" ({e.Reason})"));
        if (q.Start == Anywhere && !_anywhere.Any(i => _why[i] == null))
            return "'anywhere' needs a gem or recall to start with, and you have none that can be used (give a --profile)"
                   + (needs.Length > 0 ? "; a way would need " + needs : "");
        if (needs.Length > 0)
            return "no way with what you have; a way would need " + needs;
        var usable = Enumerable.Range(0, _links.Count).Where(i => _why[i] == null).ToList();
        ushort? goalArea = q.Goal switch
        {
            TripGoal.Dungeon d => d.Landblock,
            TripGoal.Point => _areas[q.GoalSpot],
            _ => null,
        };
        if (q.Goal is TripGoal.Through t)
        {
            var reasons = Enumerable.Range(0, _links.Count).Where(i => t.LinkIds.Contains(_links[i].Id) && _why[i] != null)
                .Select(i => _why[i]!).Distinct().ToList();
            return reasons.Count > 0
                ? $"the portal \"{t.Name}\" can't be used: {string.Join("; ", reasons)}"
                : $"no way to the portal \"{t.Name}\"";
        }

        if (goalArea is > 0 && (q.Start == Anywhere || _areas[q.Start] != goalArea) && !usable.Any(i => _areas[_land[i]] == goalArea))
            return $"no usable portal, recall or gem leads into dungeon {goalArea:X4}";
        if (q.Start != Anywhere && _areas[q.Start] != 0 && _areas[q.Start] != goalArea
            && !(_sources.TryGetValue(_areas[q.Start], out var outs) && outs.Any(i => _why[i] == null)))
            return $"no usable portal leads out of dungeon {_areas[q.Start]:X4}: it takes a recall or gem you have (give a --profile)";
        return "no chain of walks and teleports reaches it";
    }
}
