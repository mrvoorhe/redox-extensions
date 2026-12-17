using System;
using System.Collections.Generic;

namespace RedoxExtensions.WorldRecording;

public interface IWorldRecControl
{
    void Status();

    /// <summary>Turns recording on or off on every client on the machine.</summary>
    void SetEnabled(bool enabled);

    /// <summary>What <c>/re worldrec mobs</c> prints.</summary>
    void MobsStatus();

    /// <summary>Turns monster recording on or off on every client on the machine.</summary>
    void SetMobs(bool mobs);
}

public static class WorldRecCommand
{
    public const string Usage = "Usage : /re worldrec [status|on|off] | /re worldrec mobs [status|on|off]";

    /// <summary>Handles the arguments after "/re worldrec".  Bad arguments print usage and do nothing.</summary>
    public static void Handle(IList<string> arguments, IWorldRecControl control, Action<string> chat)
    {
        var first = arguments.Count == 0 ? "status" : arguments[0].Trim().ToLowerInvariant();
        if (first == "mobs")
        {
            HandleMobs(arguments, control, chat);
            return;
        }

        if (arguments.Count > 1)
        {
            chat(Usage);
            return;
        }

        switch (first)
        {
            case "status":
                control.Status();
                return;
            case "on":
                control.SetEnabled(true);
                return;
            case "off":
                control.SetEnabled(false);
                return;
            default:
                chat(Usage);
                return;
        }
    }

    private static void HandleMobs(IList<string> arguments, IWorldRecControl control, Action<string> chat)
    {
        if (arguments.Count > 2)
        {
            chat(Usage);
            return;
        }

        switch (arguments.Count == 1 ? "status" : arguments[1].Trim().ToLowerInvariant())
        {
            case "status":
                control.MobsStatus();
                return;
            case "on":
                control.SetMobs(true);
                return;
            case "off":
                control.SetMobs(false);
                return;
            default:
                chat(Usage);
                return;
        }
    }
}
