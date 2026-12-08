using System.Diagnostics;
using System.Globalization;

namespace RedoxExtensions.Observer.Publishing;

/// <summary>The few git calls publishing needs, through the <c>git</c> executable.</summary>
public sealed class GitRepo
{
    public sealed record Result(int Code, string Out, string Err);

    public string Root { get; }

    public GitRepo(string root) => Root = root;

    public Result Run(params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(Root);
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        try
        {
            using var p = Process.Start(psi)!;
            p.StandardInput.Close();
            var err = p.StandardError.ReadToEndAsync();
            var o = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return new Result(p.ExitCode, o, err.Result);
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            return new Result(-1, "", "git not available: " + e.Message);
        }
    }

    public bool IsRepo() => Run("rev-parse", "--git-dir").Code == 0;

    public bool HeadAttached() => Run("symbolic-ref", "-q", "HEAD").Code == 0;

    /// <summary>A rebase, merge, cherry-pick or revert is in progress.</summary>
    public bool OperationInProgress()
    {
        foreach (var name in new[] { "rebase-merge", "rebase-apply", "MERGE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD" })
        {
            var r = Run("rev-parse", "--git-path", name);
            if (r.Code != 0) continue;
            var path = r.Out.Trim();
            if (!Path.IsPathRooted(path)) path = Path.Combine(Root, path);
            if (File.Exists(path) || Directory.Exists(path)) return true;
        }

        return false;
    }

    /// <summary>Committer time of the newest commit whose message has a line starting with <paramref name="prefix"/>.</summary>
    public DateTime? LastCommitWith(string prefix)
    {
        var r = Run("log", "-1", "--format=%ct", "--grep", "^" + prefix, "HEAD");
        if (r.Code != 0 || !long.TryParse(r.Out.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var secs))
            return null;
        return DateTimeOffset.FromUnixTimeSeconds(secs).UtcDateTime;
    }

    public List<string> Tracked(IEnumerable<string> paths)
    {
        var r = Run(new[] { "ls-files", "--" }.Concat(paths).ToArray());
        return r.Code != 0 ? new List<string>() : r.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).ToList();
    }

    /// <summary>True when any of the paths differs from HEAD (modified, deleted or untracked).</summary>
    public bool Differs(IEnumerable<string> paths)
    {
        var r = Run(new[] { "status", "--porcelain", "--untracked-files=all", "--" }.Concat(paths).ToArray());
        return r.Code == 0 && r.Out.Trim().Length > 0;
    }

    /// <summary>Stages and commits just these paths (<c>commit --only</c>), retrying while the index is locked.</summary>
    public Result CommitOnly(IReadOnlyList<string> paths, string message, int tries = 6, int waitMs = 500)
    {
        Result last = new(-1, "", "");
        for (var i = 0; i < tries; i++)
        {
            var add = Run(new[] { "add", "-A", "--" }.Concat(paths).ToArray());
            last = add;
            if (add.Code == 0)
                last = Run(new[] { "commit", "--only", "-m", message, "--" }.Concat(paths).ToArray());
            if (last.Code == 0) return last;
            if (!last.Err.Contains("index.lock", StringComparison.OrdinalIgnoreCase)) return last;
            Thread.Sleep(waitMs);
        }

        return last;
    }
}
