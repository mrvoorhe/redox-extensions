using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

using NUnit.Framework;

namespace RedoxExtensions.Tests.Nav;

[TestFixture]
[Category("Nav")]
public class VendoredRynthNavTests
{
    private static readonly Regex Row = new(@"^\|\s*`([^`]+)`\s*\|\s*`([^`]+)`\s*\|\s*`([0-9a-f]{64})`\s*\|\s*(.*?)\s*\|\s*$");

    private static string VendorDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "RedoxExtensions.Nav", "ThirdParty", "RynthNav");
            if (File.Exists(Path.Combine(candidate, "PROVENANCE.md")))
                return candidate;
            dir = dir.Parent;
        }

        throw new InvalidOperationException("ThirdParty/RynthNav/PROVENANCE.md not found above " + AppContext.BaseDirectory);
    }

    private static string Sha256(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    [Test]
    public void MatchesProvenance()
    {
        var vendor = VendorDir();
        var rows = File.ReadAllLines(Path.Combine(vendor, "PROVENANCE.md")).Select(l => Row.Match(l)).Where(m => m.Success).ToList();
        Assert.That(rows, Is.Not.Empty);

        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            var relative = row.Groups[2].Value;
            Assert.That(relative, Does.StartWith("ThirdParty/RynthNav/"));
            var path = Path.Combine(vendor, relative.Substring("ThirdParty/RynthNav/".Length));
            listed.Add(Path.GetFullPath(path));
            Assert.That(File.Exists(path), Is.True, relative + " is listed but missing");
            Assert.That(Sha256(path), Is.EqualTo(row.Groups[3].Value), relative + " differs from PROVENANCE.md; vendored files are never edited in place");
        }

        var onDisk = Directory.EnumerateFiles(vendor, "*.cs", SearchOption.AllDirectories).Select(Path.GetFullPath);
        Assert.That(onDisk.Where(f => !listed.Contains(f)), Is.Empty, "a .cs file under ThirdParty/RynthNav is not in PROVENANCE.md");
        Assert.That(File.Exists(Path.Combine(vendor, "LICENSE-RynthSuite.txt")), Is.True);
    }
}
