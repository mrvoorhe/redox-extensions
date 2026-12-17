using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using NUnit.Framework;

namespace RedoxExtensions.Tests;

/// <summary>
/// Keeps docs/ref/InGameCommands/RedoxExtensions/re-commands.md in step with the command handlers: each table must
/// list exactly the command names (and aliases) its handler switches on.
/// </summary>
[TestFixture]
public class CommandReferenceTests
{
    private const string ReferencePath = "docs/ref/InGameCommands/RedoxExtensions/re-commands.md";

    // The top-level cases of a handler's switch sit at this indent; nested switches (on/off and such) sit deeper.
    private static readonly Regex TopLevelCase = new Regex("^ {12}case \"([^\"]+)\":", RegexOptions.Multiline);
    private static readonly Regex CodeSpan = new Regex("`([^`]+)`");
    private static readonly Regex UnescapedPipe = new Regex(@"(?<!\\)\|");

    [TestCase("RedoxExtensions/Commands.Handlers/RedoxExtensionsHandler.cs", "HandleCommand(", "## `/re` commands")]
    [TestCase("RedoxExtensions/Commands.Handlers/RedoxFellowHandler.cs", "HandleCommand(", "## `/rf` commands")]
    [TestCase("RedoxExtensions/Commands.Handlers/ForeignHandler.cs", "HandleCommand(", "## Foreign commands")]
    [TestCase("RedoxExtensions.Wrapper/WrapperCommandListener.cs", "HandleNormalCommand(", "## `/re` commands handled by the wrapper")]
    public void ReferenceListsExactlyTheHandlersCommands(string handlerPath, string methodSignature, string heading)
    {
        var root = FindRepoRoot();
        var inCode = CommandNamesInHandler(File.ReadAllText(Path.Combine(root, handlerPath)), methodSignature);

        // The wrapper matches "agent" with an if before its switch.
        if (handlerPath.EndsWith("WrapperCommandListener.cs", StringComparison.Ordinal))
            inCode.Add("agent");

        var inDoc = CommandNamesInSection(File.ReadAllText(Path.Combine(root, ReferencePath)), heading);

        Assert.That(inCode, Is.Not.Empty, "no commands found in " + handlerPath);
        Assert.That(inCode.Except(inDoc).OrderBy(n => n), Is.Empty,
            $"commands in {handlerPath} missing from the \"{heading}\" table of {ReferencePath}");
        Assert.That(inDoc.Except(inCode).OrderBy(n => n), Is.Empty,
            $"commands in the \"{heading}\" table of {ReferencePath} that {handlerPath} doesn't handle");
    }

    private static HashSet<string> CommandNamesInHandler(string source, string methodSignature)
    {
        var start = source.IndexOf(methodSignature, StringComparison.Ordinal);
        Assert.That(start, Is.GreaterThanOrEqualTo(0), methodSignature + " not found");

        // The method ends at the first closing brace at method indent.
        var end = source.IndexOf("\n    }", start, StringComparison.Ordinal);
        var body = source.Substring(start, end - start).Replace("\r\n", "\n");

        return new HashSet<string>(TopLevelCase.Matches(body).Cast<Match>().Select(m => m.Groups[1].Value.ToLowerInvariant()));
    }

    private static HashSet<string> CommandNamesInSection(string markdown, string heading)
    {
        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        var start = Array.FindIndex(lines, l => l.TrimEnd() == heading);
        Assert.That(start, Is.GreaterThanOrEqualTo(0), "heading not found: " + heading);

        var names = new HashSet<string>();
        for (var i = start + 1; i < lines.Length && !lines[i].StartsWith("## ", StringComparison.Ordinal); i++)
        {
            if (!lines[i].StartsWith("| `", StringComparison.Ordinal))
                continue;

            var firstCell = UnescapedPipe.Split(lines[i])[1];
            foreach (Match m in CodeSpan.Matches(firstCell))
                names.Add(m.Groups[1].Value.ToLowerInvariant());
        }

        return names;
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory); dir != null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "RedoxExtensions.slnx")))
                return dir.FullName;
        }

        throw new InvalidOperationException("RedoxExtensions.slnx not found above " + TestContext.CurrentContext.TestDirectory);
    }
}
