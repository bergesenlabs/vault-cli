using System.Text.RegularExpressions;

namespace Vault.Cli.Tests;

/// <summary>
/// No production source draws randomness from a non-cryptographic generator.
/// </summary>
/// <remarks>
/// Ported from <c>AsvsReviewTests.NoProductionSourceDrawsRandomnessFromAWeakGenerator</c>
/// in nicholasbergesen/vault (ASVS 11.4.1), which covered the client while it
/// lived there. <c>System.Random</c> is not a CSPRNG, and its output looks
/// exactly like a strong generator's until someone predicts it, so no runtime
/// test can observe the difference; a scan can.
/// </remarks>
public sealed partial class WeakRandomnessTests
{
    [Fact]
    public void NoProductionSourceDrawsRandomnessFromAWeakGenerator()
    {
        string source = Path.Combine(RepositoryFiles.Root, "src");
        var offenders = new List<string>();
        int scanned = 0;

        foreach (string path in Directory.EnumerateFiles(
            source,
            "*.cs",
            SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(source, path)
                .Replace('\\', '/');
            if (relative.Contains("/obj/", StringComparison.Ordinal)
                || relative.Contains("/bin/", StringComparison.Ordinal))
            {
                continue;
            }

            scanned++;
            offenders.AddRange(Offences(relative, File.ReadAllText(path)));
        }

        Assert.True(
            scanned > 0,
            "No production source was scanned, so this control proves nothing.");
        Assert.True(
            offenders.Count == 0,
            "These use a non-cryptographic generator. Randomness must come "
                + "from RandomNumberGenerator:"
                + Environment.NewLine
                + string.Join(Environment.NewLine, offenders));
    }

    /// <summary>
    /// The negative control on the detector: each weak form is reported, and
    /// the cryptographic generator is not.
    /// </summary>
    [Fact]
    public void TheDetectorReportsEachWeakFormAndNotTheStrongOne()
    {
        Assert.Single(Offences("a.cs", "var r = new Random(42);"));
        Assert.Single(Offences("a.cs", "int n = Random.Shared.Next();"));
        Assert.Single(Offences("a.cs", "System.Random r = null!;"));
        Assert.Single(Offences("a.cs", "private readonly Random rng = new();"));
        Assert.Empty(Offences("a.cs", "byte[] b = RandomNumberGenerator.GetBytes(8);"));
        Assert.Empty(Offences("a.cs", "int n = RandomAccess.Read(handle, buffer, 0);"));
    }

    private static IEnumerable<string> Offences(string relative, string text)
    {
        foreach (Match match in WeakRandomPattern().Matches(text))
        {
            int line = text.Take(match.Index).Count(c => c == '\n') + 1;
            yield return $"{relative}:{line}: {match.Value}";
        }
    }

    [GeneratedRegex(
        @"\bnew\s+Random\s*\(|\bRandom\s+@?\w+\s*=\s*new\s*\(|\bSystem\.Random\b|\bRandom\.Shared\b",
        RegexOptions.None,
        matchTimeoutMilliseconds: 5000)]
    private static partial Regex WeakRandomPattern();
}
