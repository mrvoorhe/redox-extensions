using System;
using System.Collections.Generic;
using System.IO;

using Newtonsoft.Json.Linq;

namespace RedoxExtensions.WorldRecording;

/// <summary>
/// The machine-wide <c>WorldRecorder/Global.json</c>.  Every key is optional; a missing or unreadable file means
/// the defaults (recording on).  Loading never throws.
/// </summary>
public sealed class WorldRecorderSettings
{
    public static readonly string[] DefaultClasses = { "Npc", "Vendor", "Portal", "Lifestone", "Door" };
    public static readonly string[] DefaultMiscNames = { "Bindstone", "Buffer" };

    public bool Enabled { get; set; } = true;
    public List<string> Classes { get; set; } = new List<string>(DefaultClasses);
    public List<string> MiscNames { get; set; } = new List<string>(DefaultMiscNames);
    public string MonoRoot { get; set; }

    /// <summary>Monster recording (<c>mob</c> records), on unless <c>"mobs": false</c>.  <see cref="Enabled"/> off stops
    /// it too.  docs: the mono repo's docs/design/MonsterRecorder.md.</summary>
    public bool Mobs { get; set; } = true;

    /// <summary>Monsters first seen farther than this many metres from the player are not recorded; 0 = no limit.</summary>
    public double MobsNear { get; set; }

    /// <summary>Set when the file existed but couldn't be read (the defaults are used).</summary>
    public string Warning { get; set; }

    public static string PathFor(string installDirectory) => Path.Combine(Path.Combine(installDirectory, "WorldRecorder"), "Global.json");

    public static WorldRecorderSettings Load(string path)
    {
        var settings = new WorldRecorderSettings();
        try
        {
            if (!File.Exists(path))
                return settings;

            var root = JObject.Parse(File.ReadAllText(path));
            if (root["enabled"] is JValue enabled && enabled.Type == JTokenType.Boolean)
                settings.Enabled = (bool)enabled;
            if (root["mobs"] is JValue mobs && mobs.Type == JTokenType.Boolean)
                settings.Mobs = (bool)mobs;
            if (root["mobsNear"] is JValue near && (near.Type == JTokenType.Float || near.Type == JTokenType.Integer))
                settings.MobsNear = System.Math.Max(0.0, (double)near);
            if (root["classes"] is JArray classes)
                settings.Classes = Strings(classes);
            if (root["miscNames"] is JArray misc)
                settings.MiscNames = Strings(misc);
            if (root["observer"] is JObject observer && observer["monoRoot"] is JValue mono && mono.Type == JTokenType.String)
            {
                var text = (string)mono;
                settings.MonoRoot = IsBlank(text) ? null : text;
            }
        }
        catch (Exception e)
        {
            // Includes a file caught mid-write.  The caller keeps going on the defaults.
            var defaults = new WorldRecorderSettings { Warning = "Global.json unreadable, using defaults : " + e.Message };
            return defaults;
        }

        return settings;
    }

    /// <summary>
    /// Rewrites only <c>enabled</c>, keeping every other key (also keys this version doesn't know), through a
    /// temporary file that replaces the old one.  A corrupt existing file is replaced by one holding just
    /// <c>enabled</c>.
    /// </summary>
    public static void SetEnabled(string path, bool enabled) => SetKey(path, "enabled", enabled);

    /// <summary>Rewrites only <c>mobs</c>, the same way as <see cref="SetEnabled"/>.</summary>
    public static void SetMobs(string path, bool mobs) => SetKey(path, "mobs", mobs);

    private static void SetKey(string path, string key, bool value)
    {
        JObject root;
        try
        {
            root = File.Exists(path) ? JObject.Parse(File.ReadAllText(path)) : new JObject();
        }
        catch (Exception)
        {
            root = new JObject();
        }

        root[key] = value;

        Directory.CreateDirectory(Path.GetDirectoryName(path));
        var temp = path + ".tmp";
        File.WriteAllText(temp, root.ToString(Newtonsoft.Json.Formatting.Indented), new System.Text.UTF8Encoding(false));
        if (File.Exists(path))
            File.Replace(temp, path, null);
        else
            File.Move(temp, path);
    }

    /// <summary>net35 has no string.IsNullOrWhiteSpace.</summary>
    public static bool IsBlank(string text) => text == null || text.Trim().Length == 0;

    private static List<string> Strings(JArray array)
    {
        var list = new List<string>();
        foreach (var token in array)
        {
            if (token.Type == JTokenType.String)
                list.Add((string)token);
        }

        return list;
    }
}
