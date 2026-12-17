using System;
using System.Diagnostics;
using System.Threading;

namespace RedoxExtensions.Nav;

/// <summary>
/// Asks the running World Observer for an analysis pass now, instead of after its minimum gap between passes
/// (<c>--min-analysis-seconds</c>, 30 minutes by default), and waits until the overlay files are rewritten.  For
/// agents scouting who want what the clients just saw (<c>rectl observer refresh</c>, <c>Observer refresh</c>,
/// <c>rectl nav find --wait</c>).
/// <para>Two named events next to the Observer's mutex, both created by <c>run</c>: <c>&lt;mutex&gt;.Refresh</c>
/// (auto-reset, the request) and <c>&lt;mutex&gt;.Refreshed</c> (manual reset, the answer).  A requester resets the
/// answer, sets the request and waits for the answer.  The Observer takes the request, reads the spool, runs a pass
/// if anything is new, and sets the answer only when no newer request is waiting (else it reads and passes again
/// first): every reset is followed by a request, so no requester waits forever, and none wakes on a pass that
/// started before its request.</para>
/// </summary>
public static class ObserverRefresh
{
    public const string DefaultMutexName = @"Global\RedoxWorldObserver";

    public static string RequestEventName(string mutexName) => mutexName + ".Refresh";

    public static string AnswerEventName(string mutexName) => mutexName + ".Refreshed";

    public enum Outcome
    {
        Refreshed,
        NotRunning,
        /// <summary>An Observer runs but has no request event: a build from before refresh requests.</summary>
        Unsupported,
        TimedOut,
        /// <summary>The Observer exited before it answered.</summary>
        Exited,
    }

    public static Outcome Request(TimeSpan timeout, out TimeSpan waited, string mutexName = DefaultMutexName)
    {
        var clock = Stopwatch.StartNew();
        waited = TimeSpan.Zero;
        if (!Running(mutexName))
            return Outcome.NotRunning;
        if (!EventWaitHandle.TryOpenExisting(RequestEventName(mutexName), out var request))
            return Outcome.Unsupported;
        using (request)
        {
            if (!EventWaitHandle.TryOpenExisting(AnswerEventName(mutexName), out var answer))
                return Outcome.Unsupported;
            using (answer)
            {
                answer.Reset();
                request.Set();
                while (true)
                {
                    var left = timeout - clock.Elapsed;
                    if (left <= TimeSpan.Zero)
                    {
                        waited = clock.Elapsed;
                        return Outcome.TimedOut;
                    }

                    if (answer.WaitOne(left < TimeSpan.FromSeconds(1) ? left : TimeSpan.FromSeconds(1)))
                    {
                        waited = clock.Elapsed;
                        return Outcome.Refreshed;
                    }

                    if (!Running(mutexName))
                    {
                        waited = clock.Elapsed;
                        return Outcome.Exited;
                    }
                }
            }
        }
    }

    private static bool Running(string mutexName)
    {
        if (!Mutex.TryOpenExisting(mutexName, out var m)) return false;
        m.Dispose();
        return true;
    }

    public static string Describe(Outcome outcome, TimeSpan waited) => outcome switch
    {
        Outcome.Refreshed => $"refreshed: the Observer analysed and wrote its files ({waited.TotalSeconds:0.0} s)",
        Outcome.NotRunning => "no Observer running (a game client with world recording on starts it)",
        Outcome.Unsupported => "the running Observer is an older build that takes no refresh requests: stop it and let a client start the new one",
        Outcome.TimedOut => $"no answer from the Observer within {waited.TotalSeconds:0} s",
        Outcome.Exited => "the Observer exited before it answered",
        _ => outcome.ToString(),
    };
}
