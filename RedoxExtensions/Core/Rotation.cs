using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

using RedoxExtensions.Wrapper;

namespace RedoxExtensions.Core;

/// <summary>
/// A rotation: run one command on each character of an account in turn (switching between them with
/// <c>/re switch</c>), then run a final command back on the first character.  The state lives in a file per account,
/// so a client crash anywhere in the rotation loses nothing: whichever character logs in next reads the file and
/// carries on (see docs/design/Feature-Rotation.md).
/// </summary>
public class RotationState
{
    /// <summary>Characters in run order.  The first one is the main: the rotation starts and ends on it.</summary>
    public List<string> Order { get; set; } = new();

    /// <summary>Index into <see cref="Order"/> of the character whose turn it is.  Order.Count = finishing.</summary>
    public int Index { get; set; }

    /// <summary>Tries per character (a switch to it, or a run on it not preceded by that switch).</summary>
    public List<int> Tries { get; set; } = new();

    /// <summary>Characters skipped (too many tries) or timed out.</summary>
    public List<string> Skipped { get; set; } = new();

    /// <summary>Switches back to the main once every character is done.</summary>
    public int FinishTries { get; set; }

    /// <summary>True from a switch to the current character until it logs in.</summary>
    public bool AwaitingLogin { get; set; }

    public string RunCommand { get; set; }

    public string FinalCommand { get; set; }

    /// <summary>Deaths during the current run.</summary>
    public int Deaths { get; set; }

    /// <summary>Counts runs, so a turn's watchdog knows whether its turn is still the current one.</summary>
    public int Turn { get; set; }

    public DateTime StartedUtc { get; set; }

    public DateTime LastActivityUtc { get; set; }

    [JsonIgnore]
    public bool Finishing => this.Index >= this.Order.Count;

    [JsonIgnore]
    public string Main => this.Order.Count > 0 ? this.Order[0] : null;

    [JsonIgnore]
    public string Current => this.Finishing ? null : this.Order[this.Index];
}

public enum RotationStepKind
{
    /// <summary>Nothing to do.</summary>
    None,

    /// <summary>Run <see cref="RotationState.RunCommand"/> on this character.</summary>
    Run,

    /// <summary>Switch to <see cref="RotationStep.Character"/>.</summary>
    SwitchTo,

    /// <summary>Run <see cref="RotationState.FinalCommand"/> on this character; the rotation is over.</summary>
    Final,
}

public class RotationStep
{
    public RotationStepKind Kind { get; set; }

    public string Character { get; set; }

    /// <summary>What happened, for the chat log.  Can hold several lines.</summary>
    public List<string> Messages { get; } = new();

    /// <summary>True when the rotation file must be deleted (over, stale or stopped).</summary>
    public bool Delete { get; set; }

    /// <summary>Stop VT before acting (a run that timed out).</summary>
    public bool StopVT { get; set; }

    /// <summary>Start VT: a run goes on after a death, which can have stopped it.</summary>
    public bool StartVT { get; set; }

    /// <summary>For <see cref="RotationStepKind.SwitchTo"/>: what <see cref="RotationRules.SwitchStuck"/> needs to tell
    /// this switch from a later one.</summary>
    public int SwitchIndex { get; set; }

    public int SwitchAttempt { get; set; }
}

/// <summary>The rotation's rules.  Pure: no files, no game.</summary>
public static class RotationRules
{
    public const int MaxTries = 2;

    /// <summary>Deaths in one run before the character is skipped.  A run command that carries on after a death by itself
    /// gets this many tries.</summary>
    public const int MaxDeaths = 3;

    /// <summary>A rotation with no step for this long is left alone and deleted (a crash nobody recovered).</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(90);

    /// <summary>A run that hasn't said <c>/re rotation done</c> after this long is given up on.</summary>
    public static readonly TimeSpan TurnLimit = TimeSpan.FromMinutes(30);

    /// <summary>A switch normally logs the next character in within ~30 s; past this it didn't happen.</summary>
    public static readonly TimeSpan SwitchLimit = TimeSpan.FromSeconds(120);

    public static RotationState Create(IList<string> order, string runCommand, string finalCommand, DateTime utcNow)
    {
        return new RotationState
        {
            Order = order.ToList(),
            Tries = order.Select(_ => 0).ToList(),
            RunCommand = runCommand,
            FinalCommand = finalCommand,
            StartedUtc = utcNow,
            LastActivityUtc = utcNow,
        };
    }

    public static bool IsStale(RotationState state, DateTime utcNow) => utcNow - state.LastActivityUtc > StaleAfter;

    /// <summary>What <paramref name="me"/> does next: on start, on login and after a turn ends.</summary>
    public static RotationStep Next(RotationState state, string me, DateTime utcNow)
    {
        var step = new RotationStep();
        state.LastActivityUtc = utcNow;

        while (true)
        {
            if (state.Finishing)
            {
                state.AwaitingLogin = false;
                if (Same(me, state.Main))
                {
                    step.Kind = RotationStepKind.Final;
                    step.Delete = true;
                    step.Messages.Add(state.Skipped.Count == 0
                        ? "rotation done"
                        : "rotation done, skipped : " + string.Join(", ", state.Skipped.ToArray()));
                    return step;
                }

                state.FinishTries++;
                if (state.FinishTries > MaxTries)
                {
                    step.Delete = true;
                    step.Messages.Add($"gave up switching back to {state.Main} after {MaxTries} tries; the final command did not run");
                    return step;
                }

                step.Kind = RotationStepKind.SwitchTo;
                step.Character = state.Main;
                step.SwitchIndex = state.Index;
                step.SwitchAttempt = state.FinishTries;
                step.Messages.Add($"all characters done, back to {state.Main} (try {state.FinishTries})");
                return step;
            }

            var current = state.Current;
            if (Same(me, current) && state.AwaitingLogin)
            {
                // The switch to it was its try.
                state.AwaitingLogin = false;
            }
            else
            {
                state.Tries[state.Index]++;
                if (state.Tries[state.Index] > MaxTries)
                {
                    step.Messages.Add($"skipping {current} after {MaxTries} tries");
                    Skip(state);
                    continue;
                }
            }

            if (Same(me, current))
            {
                state.Turn++;
                state.Deaths = 0;
                step.Kind = RotationStepKind.Run;
                step.Character = current;
                step.Messages.Add($"{current}'s turn ({state.Index + 1} of {state.Order.Count}, try {state.Tries[state.Index]})");
                return step;
            }

            state.AwaitingLogin = true;
            step.Kind = RotationStepKind.SwitchTo;
            step.Character = current;
            step.SwitchIndex = state.Index;
            step.SwitchAttempt = state.Tries[state.Index];
            step.Messages.Add($"switching to {current} ({state.Index + 1} of {state.Order.Count}, try {state.Tries[state.Index]})");
            return step;
        }
    }

    /// <summary><paramref name="me"/>'s run is over.  Only the current character can end its turn.</summary>
    public static RotationStep Done(RotationState state, string me, DateTime utcNow)
    {
        if (state.Finishing || !Same(me, state.Current))
        {
            var step = new RotationStep();
            step.Messages.Add(state.Finishing
                ? "done ignored: the rotation is finishing"
                : $"done ignored: it is {state.Current}'s turn, not {me}'s");
            return step;
        }

        state.Index++;
        state.AwaitingLogin = false;
        return Next(state, me, utcNow);
    }

    /// <summary>The watchdog of turn <paramref name="turn"/> went off.  Does nothing if that turn is over.</summary>
    public static RotationStep TimedOut(RotationState state, int turn, string me, DateTime utcNow)
    {
        if (state.Finishing || state.Turn != turn || !Same(me, state.Current))
            return new RotationStep();

        var current = state.Current;
        Skip(state);
        var next = Next(state, me, utcNow);
        next.StopVT = true;
        next.Messages.Insert(0, $"{current} timed out after {TurnLimit.TotalMinutes:0} min");
        return next;
    }

    /// <summary>
    /// <paramref name="me"/> died during its run: the run goes on (VT is started again, as a death can stop it) until the
    /// <see cref="MaxDeaths"/>th death, which skips the character.  Does nothing when it isn't <paramref name="me"/>'s run.
    /// </summary>
    public static RotationStep Died(RotationState state, string me, DateTime utcNow)
    {
        if (state.Finishing || state.AwaitingLogin || !Same(me, state.Current))
            return new RotationStep();

        var current = state.Current;
        state.Deaths++;
        if (state.Deaths < MaxDeaths)
        {
            state.LastActivityUtc = utcNow;
            var goOn = new RotationStep { StartVT = true };
            goOn.Messages.Add($"{current} died ({state.Deaths} of {MaxDeaths}), its run goes on");
            return goOn;
        }

        Skip(state);
        var next = Next(state, me, utcNow);
        next.StopVT = true;
        next.Messages.Insert(0, $"{current} died {MaxDeaths} times, skipping");
        return next;
    }

    /// <summary>
    /// The check after a switch: if <paramref name="me"/> is still logged in and nothing has moved since that switch
    /// (same index, same try), the switch never happened (no crash, no logout): try again, which counts a try.
    /// </summary>
    public static RotationStep SwitchStuck(RotationState state, int index, int attempt, string me, DateTime utcNow)
    {
        var target = state.Finishing ? state.Main : state.Current;
        var sameSwitch = state.Index == index
                         && attempt == (state.Finishing ? state.FinishTries : state.Tries[state.Index])
                         && (state.Finishing || state.AwaitingLogin);
        if (!sameSwitch || Same(me, target))
            return new RotationStep();

        var next = Next(state, me, utcNow);
        next.Messages.Insert(0, $"the switch to {target} did not happen");
        return next;
    }

    private static void Skip(RotationState state)
    {
        state.Skipped.Add(state.Current);
        state.Index++;
        state.AwaitingLogin = false;
    }

    public static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

/// <summary>The rotation file of each account: <c>&lt;install&gt;\Logs\rotation\&lt;server&gt;-&lt;account&gt;.json</c>.</summary>
public class RotationFile
{
    private static readonly JsonSerializerSettings Settings = new()
    {
        ContractResolver = new CamelCasePropertyNamesContractResolver(),
        DateTimeZoneHandling = DateTimeZoneHandling.Utc,
        Formatting = Formatting.Indented,
        NullValueHandling = NullValueHandling.Ignore,
    };

    private readonly string _directory;

    public RotationFile(string directory = null)
    {
        this._directory = directory ?? Path.Combine(WrapperUtilities.LogDirectory, "rotation");
    }

    public string PathFor(string server, string account)
    {
        var name = $"{server}-{account}".ToLowerInvariant();
        var invalid = Path.GetInvalidFileNameChars().Concat("\\/:*?\"<>|").ToArray();
        var safe = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return Path.Combine(this._directory, safe + ".json");
    }

    public RotationState Load(string server, string account)
    {
        var path = this.PathFor(server, account);
        if (!File.Exists(path))
            return null;

        RotationState state;
        try
        {
            state = JsonConvert.DeserializeObject<RotationState>(File.ReadAllText(path), Settings);
        }
        catch (JsonException)
        {
            state = null;
        }

        if (state?.Order == null || state.Order.Count == 0)
        {
            // Unreadable or empty: a file nobody can act on would block every later start and stop.
            File.Delete(path);
            return null;
        }

        state.Tries ??= new();
        while (state.Tries.Count < state.Order.Count)
            state.Tries.Add(0);
        state.Skipped ??= new();
        return state;
    }

    /// <summary>Writes to a temp file and swaps it in, so a crash mid-write leaves the old file whole.</summary>
    public void Save(string server, string account, RotationState state)
    {
        var path = this.PathFor(server, account);
        Directory.CreateDirectory(this._directory);

        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonConvert.SerializeObject(state, Settings));

        if (File.Exists(path))
            File.Replace(temp, path, null);
        else
            File.Move(temp, path);
    }

    public void Delete(string server, string account)
    {
        var path = this.PathFor(server, account);
        if (File.Exists(path))
            File.Delete(path);
    }
}
