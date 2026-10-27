namespace Vault.Cli.Tests;

/// <summary>
/// No em dash and no en dash in anything this repository writes.
/// </summary>
/// <remarks>
/// Ported from <c>WritingStyleTests</c> in nicholasbergesen/vault, which
/// covered the client's source and <c>docs/cli.md</c> while it lived there.
/// The rule is in <c>README.md</c> under Writing: rewrite the sentence rather
/// than swapping in a hyphen, and write a range as 12 to 128. Both characters
/// are written here as code points, so this file is subject to the rule it
/// enforces.
/// </remarks>
public sealed class WritingStyleTests
{
    private const char EmDash = (char)0x2014;

    private const char EnDash = (char)0x2013;

    /// <summary>
    /// The directories the repository tracks, named rather than discovered,
    /// so another branch's worktree under the root is never read as this one.
    /// </summary>
    private static readonly string[] Roots =
    [
        ".github",
        "docs",
        "src",
        "tests",
    ];

    /// <summary>
    /// Extensions whose bytes are not prose. An exclusion, so a file type
    /// added later is scanned by default rather than exempt by omission.
    /// </summary>
    private static readonly string[] NotProse =
    [
        ".gif",
        ".ico",
        ".jpeg",
        ".jpg",
        ".pdf",
        ".png",
        ".zip",
    ];

    private static readonly string[] NotWrittenHere =
    [
        "/bin/",
        "/obj/",
    ];

    [Fact]
    public void NoFileInTheRepositoryCarriesAnEmDashOrAnEnDash()
    {
        string[] offenders = [.. TextFiles()
            .SelectMany(file => Offences(
                file.RelativePath,
                File.ReadAllText(file.FullPath)))
            .Order(StringComparer.Ordinal)];

        Assert.True(
            offenders.Length == 0,
            "These lines carry an em dash or an en dash. Rewrite the sentence "
                + "rather than swapping in a hyphen."
                + Environment.NewLine
                + string.Join(Environment.NewLine, offenders));
    }

    /// <summary>
    /// The negative control on the file set: a scan over an empty tree would
    /// report a clean bill of health.
    /// </summary>
    [Fact]
    public void TheScanReadsTheRepository()
    {
        string[] scanned = [.. TextFiles().Select(file => file.RelativePath)];

        Assert.True(scanned.Length > 30, $"Only {scanned.Length} files were scanned.");
        foreach (string expected in new[]
        {
            "README.md",
            "CLAUDE.md",
            "docs/cli.md",
            ".github/workflows/ci.yml",
            "src/Vault.Cli/Program.cs",
            "tests/Vault.Cli.Tests/WritingStyleTests.cs",
        })
        {
            Assert.Contains(expected, scanned, StringComparer.Ordinal);
        }
    }

    [Fact]
    public void EveryNamedRootStillExists()
    {
        foreach (string root in Roots)
        {
            Assert.True(
                Directory.Exists(Path.Combine(RepositoryFiles.Root, root)),
                $"The scan names '{root}', which is not a directory here.");
        }
    }

    /// <summary>
    /// The negative control on the detector: either dash is reported by line,
    /// and a hyphen is left alone.
    /// </summary>
    [Fact]
    public void TheReaderNoticesEitherDashAndLeavesAHyphenAlone()
    {
        Assert.Equal(
            "fixture.md:2",
            Assert.Single(Offences("fixture.md", $"a clean line\nan aside {EmDash} set off")));
        Assert.Equal(
            "fixture.md:1",
            Assert.Single(Offences("fixture.md", $"a range of 12{EnDash}128")));
        Assert.Empty(Offences("fixture.md", "a hyphenated-word, 12 to 128, and 3 - 1"));
    }

    private static string[] Offences(string relativePath, string content)
    {
        var offences = new List<string>();
        string[] lines = content.Split('\n');
        for (int index = 0; index < lines.Length; index++)
        {
            if (lines[index].Contains(EmDash) || lines[index].Contains(EnDash))
            {
                offences.Add($"{relativePath}:{index + 1}");
            }
        }

        return [.. offences];
    }

    private static IEnumerable<TextFile> TextFiles()
    {
        string root = RepositoryFiles.Root;
        foreach (string path in Directory.EnumerateFiles(root))
        {
            if (IsProse(path))
            {
                yield return new TextFile(path, Path.GetFileName(path));
            }
        }

        foreach (string name in Roots)
        {
            foreach (string path in Directory.EnumerateFiles(
                Path.Combine(root, name),
                "*",
                SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                if (IsProse(path)
                    && !NotWrittenHere.Any(directory =>
                        relative.Contains(directory, StringComparison.Ordinal)))
                {
                    yield return new TextFile(path, relative);
                }
            }
        }
    }

    private static bool IsProse(string path)
    {
        return !NotProse.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
    }

    private sealed record TextFile(string FullPath, string RelativePath);
}
