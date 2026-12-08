using System;
using System.Collections.Generic;

namespace RedoxExtensions.WorldRecording;

/// <summary>
/// Decides which created objects are written as <c>sight</c>: the watched classes (and Misc objects whose name
/// holds one of the misc names), never a Player or an object named like the current character, once per object id
/// per session and again when the same id is seen more than <see cref="ResightMeters"/> from where it was last
/// recorded.
/// </summary>
public sealed class SightingFilter
{
    public const double ResightMeters = 1.0;

    private readonly Func<WorldRecorderSettings> _settings;
    private readonly Func<string> _characterName;
    private readonly Dictionary<int, Pos> _recorded = new Dictionary<int, Pos>();

    public SightingFilter(Func<WorldRecorderSettings> settings, Func<string> characterName)
    {
        this._settings = settings;
        this._characterName = characterName;
    }

    public int Count => this._recorded.Count;

    /// <summary>True for a class that can ever be a sight, so the caller can skip reading the rest of the object.</summary>
    public bool IsWatchedClass(string objectClass)
    {
        if (string.IsNullOrEmpty(objectClass) || objectClass == "Player")
            return false;

        var settings = this._settings();
        if (objectClass == "Misc")
            return settings.MiscNames.Count > 0;

        return Contains(settings.Classes, objectClass);
    }

    /// <summary>True when this sighting is to be written.  It also remembers it as written.</summary>
    public bool Accept(int id, string name, string objectClass, Pos at)
    {
        if (!this.IsWatchedClass(objectClass) || string.IsNullOrEmpty(name) || at == null)
            return false;

        var character = this._characterName();
        if (character != null && string.Equals(name, character, StringComparison.OrdinalIgnoreCase))
            return false;

        if (objectClass == "Misc" && !this.MatchesMisc(name))
            return false;

        if (this._recorded.TryGetValue(id, out var last) && at.DistanceTo(last) <= ResightMeters)
            return false;

        this._recorded[id] = at;
        return true;
    }

    private bool MatchesMisc(string name)
    {
        foreach (var part in this._settings().MiscNames)
        {
            if (!string.IsNullOrEmpty(part) && name.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        }

        return false;
    }

    private static bool Contains(List<string> list, string value)
    {
        foreach (var item in list)
        {
            if (string.Equals(item, value, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }
}
