using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;

namespace Vault.Cli.Tests;

/// <summary>
/// The CLI held to what it publishes and to how it is built: the exit codes
/// in <c>docs/cli.md</c>, and a project that takes no package and fails its
/// build on anything native AOT could not compile.
/// </summary>
public sealed class ContractTests
{
    private const string DocsPath = "docs/cli.md";

    private const string ProjectPath = "src/Vault.Cli/Vault.Cli.csproj";

    private const string LockPath = "src/Vault.Cli/packages.lock.json";

    private const string AnalyzerPack = "Microsoft.NET.ILLink.Tasks";

    /// <summary>
    /// Every code the CLI can exit with is a row of the published table, and
    /// every row that is not a spare is a code the CLI defines, so neither
    /// can gain or lose a number alone. The ADR's table is held to the same
    /// rows by <c>CommandLineClientDecisionTests</c>.
    /// </summary>
    [Fact]
    public void TheExitCodesAreTheDocumentedTable()
    {
        Dictionary<int, string> documented = [];
        foreach (string[] row in RepositoryFiles.TableRows(DocsPath, "| Code | Meaning | Raised by |"))
        {
            string[] bounds = row[0].Split(" to ");
            int first = int.Parse(bounds[0], CultureInfo.InvariantCulture);
            int last = int.Parse(bounds[^1], CultureInfo.InvariantCulture);
            for (int code = first; code <= last; code++)
            {
                Assert.True(documented.TryAdd(code, row[1]), $"Exit code {code} is documented twice.");
            }
        }

        int[] assigned = [.. documented
            .Where(pair => !pair.Value.StartsWith("Reserved:", StringComparison.Ordinal))
            .Select(pair => pair.Key)
            .Order()];
        int[] defined = [.. Enum.GetValues<CliExitCode>().Select(code => (int)code).Order()];

        Assert.Equal(assigned, defined);
        Assert.Equal([0, .. Enumerable.Range(100, 26)], documented.Keys.Order());
    }

    /// <summary>
    /// <c>vault run</c>'s section states the exposure in the words the story
    /// and ADR 0015 fixed, names what is not mitigated, and keeps the
    /// vivere-cli section's link, composition, and output-tail warning, so
    /// none of them can be dropped by an edit that leaves the code alone.
    /// </summary>
    [Fact]
    public void TheRunSectionStatesTheExposureAndTheVivereComposition()
    {
        string page = System.Text.RegularExpressions.Regex.Replace(RepositoryFiles.ReadAllText(DocsPath), @"\s+", " ");

        foreach (string required in new[]
        {
            "`/proc/<pid>/environ` is readable by the same user and by root;",
            "CI logs print environments on failure and under `set -x`;",
            "container inspection shows an image's environment;",
            "every process the child starts inherits the values.",
            "Not mitigated: `/proc/<pid>/environ`, root, core dumps of the child, and whatever the child does with a value.",
            "[vivere-cli](https://github.com/bergesenlabs/vivere-cli)",
            "`vivere run -- vault run --secret NAME=<reference> -- ./job.sh`",
            "vivere uploads the job's output tail, so a job that prints a secret sends that secret to the monitor.",
            "`vivere run -- timeout --foreground --signal=TERM 30m vault run --secret NAME=<reference> -- ./job.sh`",
            "https://github.com/bergesenlabs/vivere-cli/blob/f3327f5f9a10/cli/run.go",
        })
        {
            Assert.Contains(required, page, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TheProjectDeclaresAotCompatibilityAndSuppressesNoAnalysis()
    {
        XDocument project = XDocument.Parse(RepositoryFiles.ReadAllText(ProjectPath));

        Assert.Equal("true", Assert.Single(project.Descendants("IsAotCompatible")).Value);
        Assert.Empty(project.Descendants("NoWarn"));
        Assert.Empty(project.Descendants("TreatWarningsAsErrors"));
        Assert.Empty(project.Descendants("EnableTrimAnalyzer"));
        Assert.Empty(project.Descendants("EnableAotAnalyzer"));
        Assert.Empty(project.Descendants("SuppressTrimAnalysisWarnings"));
        Assert.Contains(
            "<TreatWarningsAsErrors>true</TreatWarningsAsErrors>",
            RepositoryFiles.ReadAllText("Directory.Build.props"),
            StringComparison.Ordinal);
    }

    /// <summary>
    /// The CLI takes no package and no other project. Its lock file resolves
    /// exactly one entry: the pack the SDK adds for the trim and AOT
    /// analyzers. That entry is also what proves the analyzers run, because
    /// without the pack <c>IsAotCompatible</c> would analyze nothing.
    /// </summary>
    [Fact]
    public void TheProjectTakesNoPackageAndNoOtherProject()
    {
        XDocument project = XDocument.Parse(RepositoryFiles.ReadAllText(ProjectPath));
        Assert.Empty(project.Descendants("PackageReference"));
        Assert.Empty(project.Descendants("ProjectReference"));

        using JsonDocument lockFile = JsonDocument.Parse(RepositoryFiles.ReadAllText(LockPath));
        JsonProperty framework = Assert.Single(lockFile.RootElement.GetProperty("dependencies").EnumerateObject());
        JsonProperty package = Assert.Single(framework.Value.EnumerateObject());
        Assert.Equal(AnalyzerPack, package.Name);
        Assert.Equal("Direct", package.Value.GetProperty("type").GetString());

        Assert.DoesNotContain(
            "Vault.Cli",
            RepositoryFiles.ReadAllText("Directory.Packages.props"),
            StringComparison.Ordinal);
    }
}
