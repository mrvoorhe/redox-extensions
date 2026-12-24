using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using RedoxExtensions.Core;
using RedoxExtensions.Core.Utilities;
using RedoxExtensions.VirindiInterop;

namespace RedoxExtensions.Actions;

/// <summary>
/// <c>/re rotation</c>: runs a command on each character of the account in turn, surviving client crashes.  See
/// <see cref="RotationRules"/> and docs/design/Feature-Rotation.md.
/// </summary>
internal static class RotationActions
{
    public const string Usage = "Usage : /re rotation start <run command> | <final command> | <main> | <character> ... , /re rotation done|status|stop";

    private const string Prefix = "[RE] Rotation : ";

    // Long enough for VT and UB to finish starting after login, and for ThwargLauncher's startup commands.
    private static readonly TimeSpan DelayAfterLogin = TimeSpan.FromSeconds(10);

    // Lets the character finish dying and respawn before VT is started again or the switch logs it out, and a run that
    // ends itself on its last death say done first.
    private static readonly TimeSpan DelayAfterDeath = TimeSpan.FromSeconds(15);

    // The rotation's own timers (not QueueDelayedAction, which sleeps on the plugin's only background thread, and not
    // DelayedContinuation, which outlives the plugin).  Cancelled at logout so none fires into a later session.
    private static readonly List<Timer> Timers = new();
    private static readonly object TimersLock = new();

    internal static void Handle(IList<string> args)
    {
        var sub = args.Count > 0 ? args[0].ToLower().Trim() : "status";
        REPlugin.Instance.Dispatch.LegacyGameThread.QueueAction(() => Safely(() =>
        {
            switch (sub)
            {
                case "start":
                    Start(string.Join(" ", args.Skip(1).ToArray()));
                    return;
                case "done":
                    Update((state, me, now) => RotationRules.Done(state, me, now));
                    return;
                case "status":
                    Status();
                    return;
                case "stop":
                    Stop();
                    return;
                default:
                    Write(Usage);
                    return;
            }
        }));
    }

    /// <summary>Called once the plugin is up after a login: carry on with a rotation the account is in.</summary>
    internal static void ResumeAfterLogin()
    {
        After(DelayAfterLogin, () => Update((state, me, now) => RotationRules.Next(state, me, now), onLogin: true));
    }

    /// <summary>Called on every login and plugin reload: watch for deaths.</summary>
    internal static void Attach()
    {
        REPlugin.Instance.Events.Decal.Death -= OnDeath;
        REPlugin.Instance.Events.Decal.Death += OnDeath;
    }

    /// <summary>Called at logout (and plugin unload): stop watching, drop every pending timer.</summary>
    internal static void Detach()
    {
        try
        {
            var decal = REPlugin.Instance?.Events?.Decal;
            if (decal != null)
                decal.Death -= OnDeath;
        }
        catch (Exception)
        {
            // Going away anyway.
        }

        CancelTimers();
    }

    private static void OnDeath(object sender, EventArgs e)
    {
        After(DelayAfterDeath, () => Update((state, me, now) => RotationRules.Died(state, me, now), quiet: true));
    }

    private static void CancelTimers()
    {
        lock (TimersLock)
        {
            foreach (var timer in Timers)
                timer.Dispose();
            Timers.Clear();
        }
    }

    private static void Start(string text)
    {
        var parts = text.Split('|').Select(p => p.Trim()).ToList();
        if (parts.Count < 3 || parts[0].Length == 0 || parts[1].Length == 0 || parts.Skip(2).Any(p => p.Length == 0))
        {
            Write(Usage);
            return;
        }

        var known = CharacterActions.GetAccountCharacters().ConvertAll(c => c.Name);
        var order = new List<string>();
        foreach (var name in parts.Skip(2))
        {
            var match = known.FirstOrDefault(k => RotationRules.Same(k, name));
            if (match == null)
            {
                Write($"{name} is not a character on this account");
                return;
            }

            if (order.Any(o => RotationRules.Same(o, match)))
            {
                Write($"{match} is listed twice");
                return;
            }

            order.Add(match);
        }

        var me = REPlugin.Instance.CharacterFilter.Name;
        if (!RotationRules.Same(me, order[0]))
        {
            Write($"start it on {order[0]}, the first character");
            return;
        }

        var file = new RotationFile();
        string server = Server(), account = AccountName();
        if (file.Load(server, account) is { } old && !RotationRules.IsStale(old, DateTime.UtcNow))
            Write("replacing the rotation in progress");

        var state = RotationRules.Create(order, parts[0], parts[1], DateTime.UtcNow);
        Write($"started : {string.Join(", ", order.ToArray())}");
        Carry(file, server, account, state, RotationRules.Next(state, me, DateTime.UtcNow));
    }

    private static void Update(Func<RotationState, string, DateTime, RotationStep> rule, bool onLogin = false, bool quiet = false)
    {
        var file = new RotationFile();
        string server = Server(), account = AccountName();
        var state = file.Load(server, account);
        if (state == null)
        {
            if (!onLogin && !quiet)
                Write("no rotation in progress");
            return;
        }

        if (RotationRules.IsStale(state, DateTime.UtcNow))
        {
            Write($"dropping a stale rotation (last step {state.LastActivityUtc.ToLocalTime():yyyy-MM-dd HH:mm})");
            file.Delete(server, account);
            return;
        }

        if (onLogin)
            Write("resuming after login");

        Carry(file, server, account, state, rule(state, REPlugin.Instance.CharacterFilter.Name, DateTime.UtcNow));
    }

    /// <summary>
    /// Saves the state first, then acts: a crash during the act finds the file already updated.  The final command is
    /// the exception: the file is deleted only once it has been sent, so a crash before that sends it on the next login.
    /// </summary>
    private static void Carry(RotationFile file, string server, string account, RotationState state, RotationStep step)
    {
        foreach (var message in step.Messages)
            Write(message);

        if (step.Kind == RotationStepKind.None && !step.Delete && step.Messages.Count == 0)
            return;

        if (step.Kind == RotationStepKind.Final)
        {
            RunCommand(state.FinalCommand);
            file.Delete(server, account);
            return;
        }

        if (step.Delete)
            file.Delete(server, account);
        else
            file.Save(server, account, state);

        if (step.StopVT)
            VTActions.StopVT();
        if (step.StartVT)
            VTActions.StartVT();

        switch (step.Kind)
        {
            case RotationStepKind.Run:
                RunCommand(state.RunCommand);
                WatchTurn(state.Turn);
                return;
            case RotationStepKind.SwitchTo:
                CharacterActions.SwitchCharacter(step.Character.Split(' '));
                WatchSwitch(step.SwitchIndex, step.SwitchAttempt);
                return;
        }
    }

    private static void RunCommand(string command)
    {
        // A character whose meta is off never runs the meta it loads (2026-12-11), so turn it on first.
        VTActions.EnableMeta();
        ACUtilities.ProcessArbitraryCommand(command);
        VTActions.StartVT();
    }

    private static void WatchTurn(int turn)
    {
        After(RotationRules.TurnLimit, () => Update((state, me, now) => RotationRules.TimedOut(state, turn, me, now)));
    }

    private static void WatchSwitch(int index, int attempt)
    {
        After(RotationRules.SwitchLimit, () => Update((state, me, now) => RotationRules.SwitchStuck(state, index, attempt, me, now)));
    }

    /// <summary>Runs <paramref name="action"/> on the game thread after <paramref name="delay"/>, unless the timers
    /// are cancelled first (logout).</summary>
    private static void After(TimeSpan delay, Action action)
    {
        Timer timer = null;
        timer = new Timer(_ =>
        {
            lock (TimersLock)
            {
                if (!Timers.Remove(timer))
                    return;   // cancelled
                timer.Dispose();
            }

            try
            {
                REPlugin.Instance?.Dispatch.LegacyGameThread.QueueAction(() => Safely(action));
            }
            catch (Exception)
            {
                // The plugin is going away: nothing to do, and a timer thread must never throw.
            }
        }, null, Timeout.Infinite, Timeout.Infinite);

        lock (TimersLock)
            Timers.Add(timer);
        timer.Change((long)delay.TotalMilliseconds, Timeout.Infinite);
    }

    private static void Safely(Action action)
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            ExceptionUtilities.HandleUnexpectedException(e);
        }
    }

    private static void Status()
    {
        string server = Server(), account = AccountName();
        var state = new RotationFile().Load(server, account);
        if (state == null)
        {
            Write("no rotation in progress");
            return;
        }

        Write(state.Finishing ? "finishing, back to " + state.Main : $"{state.Current}'s turn ({state.Index + 1} of {state.Order.Count})");
        for (var i = 0; i < state.Order.Count; i++)
        {
            var mark = i < state.Index ? (state.Skipped.Contains(state.Order[i]) ? "skipped" : "done") : i == state.Index ? "now" : "-";
            Write($"  {state.Order[i]} : {mark}, tries {state.Tries[i]}");
        }

        Write($"run : {state.RunCommand} ; final : {state.FinalCommand} ; last step {state.LastActivityUtc.ToLocalTime():HH:mm:ss}");
    }

    private static void Stop()
    {
        CancelTimers();
        var file = new RotationFile();
        string server = Server(), account = AccountName();
        var had = file.Load(server, account) != null;
        file.Delete(server, account);
        Write(had ? "stopped" : "no rotation in progress");
    }

    private static string Server() => REPlugin.Instance.CharacterFilter.Server;

    private static string AccountName() => REPlugin.Instance.CharacterFilter.AccountName;

    private static void Write(string message) => REPlugin.Instance.Chat.WriteLine("{0}", Prefix + message);
}
