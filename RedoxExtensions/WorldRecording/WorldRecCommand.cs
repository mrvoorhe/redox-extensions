using System;
using System.Collections.Generic;

namespace RedoxExtensions.WorldRecording;

public interface IWorldRecControl
{
    void Status();

    /// <summary>Turns recording on or off on every client on the machine.</summary>
    void SetEnabled(bool enabled);
}

public static class WorldRecCommand
{
    public const string Usage = "Usage : /re worldrec [status|on|off]";

    /// <summary>Handles the arguments after "/re worldrec".  Bad arguments print usage and do nothing.</summary>
    public static void Handle(IList<string> arguments, IWorldRecControl control, Action<string> chat)
    {
        if (arguments.Count > 1)
        {
            chat(Usage);
            return;
        }

        switch (arguments.Count == 0 ? "status" : arguments[0].Trim().ToLowerInvariant())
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
}
