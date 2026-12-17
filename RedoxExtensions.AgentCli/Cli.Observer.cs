using System;
using System.Text.Json.Nodes;

using RedoxExtensions.Nav;

namespace RedoxExtensions.AgentCli;

/// <summary>
/// rectl observer refresh: asks the running World Observer for an analysis pass now (it otherwise waits up to 30
/// minutes between passes) and waits until the overlay files are rewritten.  No game needed.
/// </summary>
public partial class Cli
{
    private const int DefaultRefreshTimeoutMs = 600000;

    private int Observer(Arguments parsed)
    {
        if (parsed.Positionals.Count != 1 || !parsed.Positionals[0].Equals("refresh", StringComparison.OrdinalIgnoreCase))
        {
            this._err.WriteLine("Usage: rectl observer refresh [--timeout <ms>]");
            return ExitUsage;
        }

        var timeoutMs = parsed.GetInt("timeout") ?? DefaultRefreshTimeoutMs;
        if (timeoutMs <= 0)
            throw new ArgumentException("--timeout must be positive");
        var outcome = ObserverRefresh.Request(TimeSpan.FromMilliseconds(timeoutMs), out var waited);
        this.WriteJson(new JsonObject
        {
            ["outcome"] = outcome.ToString(),
            ["waitedMs"] = (long)waited.TotalMilliseconds,
            ["message"] = ObserverRefresh.Describe(outcome, waited),
        });
        return outcome == ObserverRefresh.Outcome.Refreshed ? ExitOk : ExitFailed;
    }

    /// <summary>For <c>nav find --wait</c>: one refresh request, bounded by what is left of the wait; failures (no
    /// Observer, an old one) only mean the files stay as they are.</summary>
    private static void TryRefreshObserver(TimeSpan budget)
    {
        if (budget <= TimeSpan.Zero)
            return;
        try { ObserverRefresh.Request(budget, out _); }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException or System.Threading.WaitHandleCannotBeOpenedException) { }
    }
}
