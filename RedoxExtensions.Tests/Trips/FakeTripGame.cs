#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using RedoxExtensions.AgentCli;
using RedoxExtensions.Nav.Trips;
using RedoxExtensions.Tests.Steering;

namespace RedoxExtensions.Tests.Trips;

/// <summary>
/// <see cref="FakeGame"/> as <see cref="ITripGame"/>: a journal, health, and the answers of UB and VT to the commands a
/// trip sends.  Casts and gems teleport <see cref="Delay"/> ms later, to where <see cref="SpellLands"/> and
/// <see cref="GemLands"/> say.
/// </summary>
internal sealed class FakeTripGame : ITripGame
{
    public const int Delay = 2000;

    private readonly List<string> _journal = new();

    public FakeTripGame(FakeGame game) => this.Game = game;

    public FakeGame Game { get; }

    /// <summary>Every command sent, in order.</summary>
    public List<string> Commands { get; } = new();

    public string BridgeMode { get; set; } = "rw";

    public int? HealthNow { get; set; } = 100;

    public int? Health => this.HealthNow;

    public bool? VitaeNow { get; set; } = false;

    public bool? Vitae() => this.VitaeNow;

    /// <summary>True, false, or null for a journal with no macro line.</summary>
    public bool? Vt { set { if (value is { } on) this.Say($"[VTank] Macro {(on ? "started" : "stopped")}."); } }

    public bool VtAnswersStop { get; set; } = true;

    public bool UbSilent { get; set; }

    public bool Portaling { get; set; }

    /// <summary>How long a gem's teleport takes; the character is in portal space meanwhile.</summary>
    public int GemDelay { get; set; } = Delay;

    private long _portalingUntil;

    public HashSet<int> KnownSpells { get; } = new();

    public Dictionary<int, (double X, double Y)> SpellLands { get; } = new();

    /// <summary>What actiontrycastbyid answers, in turn; 1 once these are used up.</summary>
    public Queue<int> CastAnswers { get; } = new();

    public HashSet<string> Items { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, (double X, double Y)> GemLands { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<CarriedGem> ProfileGems { get; } = new();

    public bool JournalLost { get; set; }

    public void Say(string line) => this._journal.Add(line);

    public string Mode() => this.BridgeMode;

    public long LatestSeq() => this._journal.Count;

    public IReadOnlyList<string> Lines(long since, out long next)
    {
        if (this.JournalLost)
            throw new IOException("Connection closed by the client");
        next = this._journal.Count;
        return this._journal.Skip((int)since).ToList();
    }

    public TripProfile Profile() => new()
    {
        Known = true, Level = 275, Vitae = this.VitaeNow, Spells = this.KnownSpells, Gems = this.ProfileGems,
    };

    public string? CarriedItem(string name) => this.Items.TryGetValue(name, out var item) ? item : null;

    public bool TryRead(out Cli.Pose pose, out int exit) => this.Game.TryRead(out pose, out exit);

    public bool Exec(string text)
    {
        this.Commands.Add(text);
        if (!this.Game.ExecOk)
            return false;
        if (text == "/vt stop")
        {
            if (this.VtAnswersStop)
                this.Say("[VTank] Macro stopped.");
        }
        else if (text.StartsWith("/ub mexec ", StringComparison.Ordinal))
        {
            if (!this.UbSilent)
                this.Say("[UB] Result: [number] " + this.Evaluate(text.Substring("/ub mexec ".Length)));
        }
        else if (text.StartsWith("/ub usei ", StringComparison.Ordinal))
        {
            if (this.GemLands.TryGetValue(text.Substring("/ub usei ".Length), out var to))
            {
                this._portalingUntil = this.Game.Now + this.GemDelay;
                this.Game.TeleportAt(this._portalingUntil, to.X, to.Y);
            }
        }
        else
        {
            this.Game.Exec(text);
        }

        return true;
    }

    private int Evaluate(string expression)
    {
        if (expression == "isportaling[]")
            return this.Portaling || this.Game.Now < this._portalingUntil ? 1 : 0;
        var spell = int.Parse(Regex.Match(expression, @"\d+").Value);
        if (expression.StartsWith("getisspellknown", StringComparison.Ordinal))
            return this.KnownSpells.Contains(spell) ? 1 : 0;
        var answer = this.CastAnswers.Count > 0 ? this.CastAnswers.Dequeue() : 1;
        if (answer == 1 && this.SpellLands.TryGetValue(spell, out var to))
            this.Game.TeleportAt(this.Game.Now + Delay, to.X, to.Y);
        return answer;
    }
}
