using System.Text.RegularExpressions;

namespace RedoxExtensions.Observer.Publishing;

/// <summary>The character names the published files must not contain.  Mirrors <c>verify-no-public-char-names.py</c>
/// <c>character_names()</c> (its NAMES list, <c>public-names.local.txt</c>, <c>PUBLIC_EXTRA_NAMES</c>) plus the names
/// of the VT folder's <c>&lt;Char&gt;_&lt;Server&gt;*.usd</c> profiles, as <c>metadeploy.py</c> finds them.</summary>
public static class NameSource
{
    public sealed record Result(List<string> Names, List<string> Notes);

    public static Result Load(string monoRoot, Func<string, string?> getEnv, string? exeDir)
    {
        var all = new List<string>();
        var notes = new List<string>();
        var sources = 0;

        var verify = Path.Combine(monoRoot, "verify-no-public-char-names.py");
        if (File.Exists(verify))
        {
            sources++;
            var m = Regex.Match(File.ReadAllText(verify), @"^NAMES\s*=\s*\[(.*?)\]", RegexOptions.Singleline | RegexOptions.Multiline);
            if (m.Success)
                foreach (Match s in Regex.Matches(m.Groups[1].Value, @"'([^']*)'|""([^""]*)"""))
                    all.Add(s.Groups[1].Success ? s.Groups[1].Value : s.Groups[2].Value);
        }

        var extras = Path.Combine(monoRoot, "public-names.local.txt");
        if (File.Exists(extras))
        {
            sources++;
            foreach (var line in File.ReadAllLines(extras))
            {
                var hash = line.IndexOf('#');
                all.Add(hash >= 0 ? line.Substring(0, hash) : line);
            }
        }

        var env = getEnv("PUBLIC_EXTRA_NAMES");
        if (!string.IsNullOrEmpty(env))
        {
            sources++;
            all.AddRange(env.Split(';'));
        }

        var vt = VtDir(getEnv, exeDir);
        if (vt != null)
        {
            sources++;
            foreach (var f in Directory.EnumerateFiles(vt, "*.usd"))
            {
                var n = Path.GetFileName(f).TrimStart('-');
                var us = n.IndexOf('_');
                all.Add(us >= 0 ? n.Substring(0, us) : n);
            }
        }
        else
        {
            notes.Add("VT folder not found (set VT_DIR): profile names were not checked");
        }

        if (sources == 0)
            notes.Add("no character-name source found: the character-name check was skipped");

        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in all.Select(x => x.Trim()).Where(x => x.Length > 0))
            seen.TryAdd(n, n);
        return new Result(seen.Values.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(), notes);
    }

    /// <summary>VT_DIR, else &lt;install&gt;\..\VirindiPlugins\VirindiTank (install = REDOX_EXTENSIONS_INSTALL or the
    /// folder above the Observer's own).  Null when there is no such folder.</summary>
    public static string? VtDir(Func<string, string?> getEnv, string? exeDir)
    {
        var candidates = new List<string>();
        var vt = getEnv("VT_DIR");
        if (!string.IsNullOrEmpty(vt)) candidates.Add(vt);
        var install = getEnv("REDOX_EXTENSIONS_INSTALL");
        if (!string.IsNullOrEmpty(install)) candidates.Add(Path.Combine(install, "..", "VirindiPlugins", "VirindiTank"));
        if (!string.IsNullOrEmpty(exeDir)) candidates.Add(Path.Combine(exeDir, "..", "..", "VirindiPlugins", "VirindiTank"));
        foreach (var c in candidates)
        {
            var full = Path.GetFullPath(c);
            if (Directory.Exists(full)) return full;
            if (c == vt) return null; // an explicit VT_DIR that does not exist is not replaced by a guess
        }

        return null;
    }
}
