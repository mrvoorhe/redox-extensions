using System;
using System.Collections.Generic;
using System.Globalization;

using RedoxExtensions.Recording;

namespace RedoxExtensions.WorldRecording;

/// <summary>Builds the spool records of docs/design/Feature-WorldRecorder.md (version 1).</summary>
public static class WorldRecordJson
{
    public const int Version = 1;

    /// <summary>The record version of <c>mob</c> records (an older Observer skips them).</summary>
    public const int MobVersion = 2;

    /// <summary>1.1.0 and later write <c>mob</c> records.</summary>
    public const string RecorderVersion = "1.1.0";

    public static string Iso(DateTime utc) => utc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    public static string Line(Dictionary<string, object> record) => RecorderJson.Serialize(record);

    private static Dictionary<string, object> Base(string type, DateTime utc) => new Dictionary<string, object>
    {
        ["v"] = Version,
        ["type"] = type,
        ["t"] = Iso(utc),
    };

    public static Dictionary<string, object> Session(DateTime utc, string evt, int pid, string server)
    {
        var r = Base("session", utc);
        r["event"] = evt;
        r["recorder"] = RecorderVersion;
        r["pid"] = pid;
        r["server"] = server;
        return r;
    }

    public static Dictionary<string, object> Sight(DateTime utc, int id, int wcid, string name, string objectClass, Pos at, double? heading)
    {
        var r = Base("sight", utc);
        r["id"] = id;
        r["wcid"] = wcid;
        r["name"] = name;
        r["class"] = objectClass;
        r["at"] = at.ToJson();
        if (heading.HasValue)
            r["heading"] = Pos.Round2(heading.Value);
        return r;
    }

    /// <summary>A monster's first sighting (version 2).  <paramref name="still"/> null = the check didn't happen.</summary>
    public static Dictionary<string, object> Mob(DateTime utc, MobInfo m, bool? still)
    {
        var r = Base("mob", utc);
        r["v"] = MobVersion;
        r["id"] = m.Id;
        r["wcid"] = m.Wcid;
        r["name"] = m.Name;
        r["at"] = m.At.ToJson();
        if (m.Heading.HasValue)
            r["heading"] = Pos.Round2(m.Heading.Value);
        if (m.Level.HasValue && m.Level.Value > 0)
            r["level"] = m.Level.Value;
        if (!string.IsNullOrEmpty(m.Species))
            r["species"] = m.Species;
        if (m.GameHour.HasValue)
            r["gameHour"] = Math.Round(m.GameHour.Value, 1);
        if (still.HasValue)
            r["still"] = still.Value;
        return r;
    }

    public static Dictionary<string, object> Use(DateTime utc, int id, int wcid, string name, string objectClass, Pos at)
    {
        var r = Base("use", utc);
        r["id"] = id;
        r["wcid"] = wcid;
        r["name"] = name;
        r["class"] = objectClass;
        if (at != null)
            r["at"] = at.ToJson();
        return r;
    }

    public static Dictionary<string, object> UseItem(DateTime utc, int id, int wcid, string name)
    {
        var r = Base("useItem", utc);
        r["id"] = id;
        r["wcid"] = wcid;
        r["name"] = name;
        return r;
    }

    public static Dictionary<string, object> Cast(DateTime utc, int spell, string spellName, int target)
    {
        var r = Base("cast", utc);
        r["spell"] = spell;
        r["spellName"] = spellName;
        r["target"] = target;
        return r;
    }

    public static Dictionary<string, object> Visit(DateTime utc, string landblock, bool indoor, DateTime enter, DateTime? leave, IEnumerable<string> cells, IEnumerable<int[]> grid)
    {
        var r = Base("visit", utc);
        r["lb"] = landblock;
        r["indoor"] = indoor;
        r["enter"] = Iso(enter);
        r["leave"] = leave.HasValue ? Iso(leave.Value) : null;
        r["cells"] = new List<string>(cells);
        r["grid"] = new List<int[]>(grid);
        return r;
    }

    public static Dictionary<string, object> Portal(DateTime utc, DateTime enter, DateTime exit, bool settled, Pos from, Pos to, Dictionary<string, object> via)
    {
        var r = Base("portal", utc);
        r["enter"] = Iso(enter);
        r["exit"] = Iso(exit);
        r["settled"] = settled;
        r["from"] = from?.ToJson();
        r["to"] = to?.ToJson();
        r["via"] = via;
        return r;
    }

    /// <summary>A copy of a use/useItem/cast record without its <c>v</c>, for a portal's <c>via</c>.</summary>
    public static Dictionary<string, object> AsVia(Dictionary<string, object> record)
    {
        var via = new Dictionary<string, object>();
        foreach (var pair in record)
        {
            if (pair.Key != "v")
                via[pair.Key] = pair.Value;
        }

        return via;
    }
}
