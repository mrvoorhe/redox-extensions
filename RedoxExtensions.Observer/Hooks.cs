using Microsoft.Data.Sqlite;
using RedoxExtensions.Observer.Publishing;

namespace RedoxExtensions.Observer;

/// <summary>What a hook gets: the options, an open (writable) database connection and what changed since the last pass.</summary>
/// <param name="World">Something other than monsters arrived: the NPC/portal/teleport analysis has to run.</param>
/// <param name="Mobs">Monster sightings or visits arrived.</param>
public sealed record ObserverContext(ObserverOptions Options, SqliteConnection Db, bool Final, bool World = true, bool Mobs = true);

/// <summary>Analysis seam (Plan-WorldObserver.md §5): `run` calls it after new lines arrive and the debounce has
/// passed, and once more (Final) before an idle exit.  The default is a no-op: the real analysis is
/// <see cref="ObserverServices.BuildPlan"/>, which the publisher calls.</summary>
public interface IAnalysisPass
{
    void Run(ObserverContext context);
}

/// <summary>Publishing seam (§6): called right after the analysis pass.  The default is
/// <see cref="OverlayPublisher"/>.</summary>
public interface IPublisher
{
    void Publish(ObserverContext context);
}

public sealed class NoopAnalysisPass : IAnalysisPass
{
    public void Run(ObserverContext context) { }
}

public sealed class NoopPublisher : IPublisher
{
    public void Publish(ObserverContext context) { }
}

public sealed class ObserverServices
{
    public ObserverServices() => Publisher = new OverlayPublisher(this);

    public IAnalysisPass Analysis { get; set; } = new NoopAnalysisPass();
    public IPublisher Publisher { get; set; }

    /// <summary>The analysis: builds the plan from the database (<c>Analyzer.BuildPlan</c>); tests replace it.</summary>
    public Func<ObserverOptions, SqliteConnection, DateTime, PublishPlan> BuildPlan { get; set; } =
        (o, db, now) => global::RedoxExtensions.Observer.Analysis.Analyzer.BuildPlan(o, db, now);

    /// <summary>`analyse [--dry-run]` (options, output, dryRun) and `explain` (options, id or name, output); return
    /// the exit code.</summary>
    public Func<ObserverOptions, TextWriter, bool, int> Analyse { get; set; } =
        (o, output, dryRun) => global::RedoxExtensions.Observer.Analysis.AnalysisCommands.Analyse(o, output, dryRun);

    public Func<ObserverOptions, string, TextWriter, int> Explain { get; set; } =
        (o, id, output) => global::RedoxExtensions.Observer.Analysis.AnalysisCommands.Explain(o, id, output);

    /// <summary>Clock for the archive rule; tests replace it.</summary>
    public Func<DateTime> Today { get; set; } = () => DateTime.Now;

    /// <summary>UTC clock for analysis and the 24 h commit timer; tests replace it.</summary>
    public Func<DateTime> NowUtc { get; set; } = () => DateTime.UtcNow;

    /// <summary>Environment lookup (VT_DIR, PUBLIC_EXTRA_NAMES, ...) and the Observer's own folder, for the
    /// character-name sources; tests replace them.</summary>
    public Func<string, string?> GetEnv { get; set; } = Environment.GetEnvironmentVariable;

    public string ExeDir { get; set; } = AppContext.BaseDirectory;
}
