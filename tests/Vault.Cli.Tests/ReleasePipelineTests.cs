using System.Text.RegularExpressions;

namespace Vault.Cli.Tests;

/// <summary>
/// The release workflow's shape, read from <c>.github/workflows</c>: the two
/// triggers it takes and no others, the permissions each job holds, the one
/// runner every job uses, and the one code path that creates a release. ADR
/// 0015, "Packaging and distribution", and story bergesenlabs/vault-cli#4
/// are what these hold.
/// </summary>
/// <remarks>
/// The workflows are read as indented text rather than parsed as YAML, which
/// would need a package. That is enough for the subset these files use, and
/// each reader asserts the structure it expects, so a rewrite that moved a
/// key out of its reach fails here instead of passing unread.
/// </remarks>
public sealed partial class ReleasePipelineTests
{
    private const string Release = ".github/workflows/release.yml";

    private const string Runner = "[self-hosted, bergesen-big, Linux]";

    /// <summary>
    /// A tag push matching <c>v*</c>, and a dispatch naming a tag, and nothing
    /// else: no pull request, fork, schedule, or chained trigger can start a
    /// release.
    /// </summary>
    [Fact]
    public void TheReleaseTriggersAreATagPushAndADispatchNamingATag()
    {
        Assert.Equal(
            [
                "push:",
                "tags:",
                "- \"v*\"",
                "workflow_dispatch:",
                "inputs:",
                "tag:",
                "description: The existing vMAJOR.MINOR.PATCH tag to build and release.",
                "required: true",
                "type: string",
            ],
            Block(Lines(Release), "on").Select(line => line.Trim()));
    }

    /// <summary>
    /// A dispatch runs main's copy of the workflow only, so a branch cannot
    /// carry a changed release into a run.
    /// </summary>
    [Fact]
    public void ADispatchBuildsOnlyFromMain()
    {
        Assert.Equal(
            "github.event_name == 'push' || github.ref == 'refs/heads/main'",
            Value(Jobs(Release)["build"], "if"));
    }

    [Fact]
    public void EveryReleaseJobRunsOnTheOrganizationsLinuxRunner()
    {
        Dictionary<string, string[]> jobs = Jobs(Release);

        Assert.Equal(["build", "attest", "release"], jobs.Keys);
        Assert.All(jobs.Values, job => Assert.Equal(Runner, Value(job, "runs-on")));
    }

    /// <summary>
    /// The workflow holds <c>contents: read</c> and nothing more, and each
    /// job holds only what it uses: the build reads, the attestation gets the
    /// OIDC token and the attestation grant, and only the job that attaches
    /// assets can write contents.
    /// </summary>
    [Fact]
    public void ElevatedPermissionsAreConfinedToTheJobsThatNeedThem()
    {
        Assert.Equal(["contents: read"], Block(Lines(Release), "permissions").Select(line => line.Trim()));
        Dictionary<string, string[]> jobs = Jobs(Release);
        Assert.Equal(["contents: read"], Permissions(jobs["build"]));
        Assert.Equal(["contents: read", "id-token: write", "attestations: write"], Permissions(jobs["attest"]));
        Assert.Equal(["contents: write"], Permissions(jobs["release"]));
    }

    /// <summary>
    /// No workflow but the release can write anything: each other workflow,
    /// a pull request's included, declares its permissions at the top, so
    /// none falls back to the repository default, and every permission it or
    /// any of its jobs declares is <c>read</c> or <c>none</c>. None of them
    /// reaches the release script or the attestation action.
    /// </summary>
    [Fact]
    public void NoPublishingJobIsReachableFromAPullRequest()
    {
        foreach (string workflow in Workflows())
        {
            string[] lines = Lines(workflow);
            string triggers = string.Join('\n', Block(lines, "on"));
            if (workflow == Release)
            {
                Assert.False(PullRequestTrigger().IsMatch(triggers), $"{workflow} has a pull request trigger.");
                continue;
            }

            string[] declared =
            [
                .. Block(lines, "permissions"),
                .. Jobs(workflow).Values.Where(job => job.Any(line => line.StartsWith("    permissions:", StringComparison.Ordinal)))
                    .SelectMany(job => Block(job, "permissions", indent: 4)),
            ];
            Assert.NotEmpty(declared);
            Assert.All(declared, line => Assert.Matches(@"^[a-z-]+: (read|none)$", line.Trim()));
            Assert.DoesNotContain(lines, line => line.Contains("write-all", StringComparison.Ordinal));

            string text = string.Join('\n', lines);
            Assert.DoesNotContain("release.py", text, StringComparison.Ordinal);
            Assert.DoesNotContain("actions/attest", text, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// The build reads nothing another job on the shared runner could have
    /// planted: its own package cache, nuget.org as the only source, no
    /// <c>Directory.Build.targets</c> from above the checkout, and the release
    /// script run in Python's isolated mode, so no user site-packages load
    /// into a job that can write the release.
    /// </summary>
    [Fact]
    public void TheBuildReadsNoInputFromOutsideTheCheckout()
    {
        string[] build = Jobs(Release)["build"];
        int step = Array.FindIndex(build, line => line.Contains("build-binaries.sh", StringComparison.Ordinal));
        int name = Array.FindLastIndex(build, step, line => line.TrimStart().StartsWith("- name:", StringComparison.Ordinal));
        Assert.Contains(build[name..step], line => line.Trim() == "NUGET_PACKAGES: ${{ runner.temp }}/nuget-packages");

        string[] calls = [.. Lines(Release).Where(line => line.Contains("release.py", StringComparison.Ordinal) && !line.TrimStart().StartsWith("--", StringComparison.Ordinal))];
        Assert.NotEmpty(calls);
        Assert.All(calls, line => Assert.Contains("python3 -I .github/scripts/release.py", line, StringComparison.Ordinal));

        string config = RepositoryFiles.ReadAllText("nuget.config");
        Assert.Contains("<clear />", config, StringComparison.Ordinal);
        Assert.Single(SourceEntry().Matches(config));
        Assert.Contains("<add key=\"nuget.org\" value=\"https://api.nuget.org/v3/index.json\" />", config, StringComparison.Ordinal);
        Assert.Contains("<package pattern=\"*\" />", config, StringComparison.Ordinal);

        string targets = RepositoryFiles.ReadAllText("Directory.Build.targets");
        Assert.Equal("<Project></Project>", CommentOrSpace().Replace(targets, string.Empty));
    }

    /// <summary>
    /// A pull request restores both release targets' lock files, locked and
    /// audited, so a stale lock file or a vulnerable pack fails the pull
    /// request rather than the next tag.
    /// </summary>
    [Fact]
    public void PullRequestsRestoreTheReleaseTargetsLocked()
    {
        string[] quality = Jobs(".github/workflows/ci.yml")["quality"];
        foreach (string runtime in new[] { "linux-x64", "win-x64" })
        {
            Assert.Contains(
                quality,
                line => line.Trim() == $"dotnet restore src/Vault.Cli/Vault.Cli.csproj -p:RuntimeIdentifier={runtime} --locked-mode");
        }

        int targets = Array.FindIndex(quality, line => line.Contains("-p:RuntimeIdentifier=linux-x64 --locked-mode", StringComparison.Ordinal));
        int restore = Array.FindIndex(quality, line => line.Trim() == "run: dotnet restore --locked-mode");
        Assert.InRange(targets, 0, restore - 1);
    }

    /// <summary>
    /// <c>GITHUB_TOKEN</c> is the release's only credential: no repository or
    /// environment secret, and no environment that could hold one.
    /// </summary>
    [Fact]
    public void TheReleaseUsesNoSecretButTheJobToken()
    {
        string text = string.Join('\n', Lines(Release));

        Assert.DoesNotContain("secrets.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("environment:", text, StringComparison.Ordinal);
        Assert.Contains("GITHUB_TOKEN: ${{ github.token }}", text, StringComparison.Ordinal);
    }

    /// <summary>
    /// One code path creates a release: <c>create_release</c> in the release
    /// script, called from the release job's one publish step. No workflow
    /// or script uses another creator.
    /// </summary>
    [Fact]
    public void OnlyOneCodePathCreatesARelease()
    {
        string root = Path.Combine(RepositoryFiles.Root, ".github");
        foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                     .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}skills{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
        {
            string text = File.ReadAllText(file);
            foreach (string creator in new[] { "gh release", "action-gh-release", "release-action", "actions/create-release", "create-release@" })
            {
                Assert.DoesNotContain(creator, text, StringComparison.Ordinal);
            }
        }

        string script = RepositoryFiles.ReadAllText(".github/scripts/release.py");
        Match post = Assert.Single(ReleaseCreation().Matches(script));
        int definition = script.LastIndexOf("\ndef ", post.Index, StringComparison.Ordinal);
        Assert.StartsWith("\ndef create_release(", script[definition..], StringComparison.Ordinal);
        Assert.Single(CreateReleaseCall().Matches(script));

        Dictionary<string, string[]> jobs = Jobs(Release);
        Assert.Single(jobs["release"], line => line.Contains("release.py publish", StringComparison.Ordinal));
        Assert.DoesNotContain(jobs["build"], line => line.Contains("release.py publish", StringComparison.Ordinal));
        Assert.DoesNotContain(jobs["attest"], line => line.Contains("release.py", StringComparison.Ordinal));
    }

    /// <summary>
    /// The attestation runs only where GitHub stores one, a public
    /// repository, and the release waits for it there rather than racing it.
    /// </summary>
    [Fact]
    public void TheAttestationIsGatedOnVisibilityAndPrecedesTheRelease()
    {
        Dictionary<string, string[]> jobs = Jobs(Release);

        Assert.Equal("github.event.repository.visibility == 'public'", Value(jobs["attest"], "if"));
        Assert.Equal("[build, attest]", Value(jobs["release"], "needs"));
        string condition = string.Join(' ', Block(jobs["release"], "if", indent: 4).Select(line => line.Trim()));
        Assert.Contains("needs.build.result == 'success'", condition, StringComparison.Ordinal);
        Assert.Contains("needs.attest.result == 'success' || needs.attest.result == 'skipped'", condition, StringComparison.Ordinal);
    }

    /// <summary>
    /// The source guard runs before the build, before packaging, and again in
    /// the release job's own checkout; the toolchain check runs before the
    /// build; the build is the build-twice script; and the output is inspected.
    /// </summary>
    [Fact]
    public void TheGuardsRunInOrderAroundTheBuild()
    {
        string[] build = Jobs(Release)["build"];
        int Step(string text) => Array.FindIndex(build, line => line.Contains(text, StringComparison.Ordinal));

        int pristine = Step("release.py source --tag \"$RELEASE_TAG\" --commit \"$commit\" --pristine");
        int toolchain = Step("release.py toolchain");
        int twice = Step("build-binaries.sh");
        int again = Step("release.py source --tag \"$RELEASE_TAG\" --commit \"$COMMIT\"");
        int inspect = Step("release.py inspect");
        int upload = Step("actions/upload-artifact@");
        Assert.All(new[] { pristine, toolchain, twice, again, inspect, upload }, index => Assert.True(index >= 0));
        Assert.True(pristine < twice && toolchain < twice && twice < again && again < inspect && inspect < upload);

        // The release job's own guard runs before it attaches anything, and
        // the publish names the built commit.
        string[] release = Jobs(Release)["release"];
        int guard = Array.FindIndex(release, line => line.Contains("release.py source", StringComparison.Ordinal));
        int publish = Array.FindIndex(release, line => line.Contains("release.py publish", StringComparison.Ordinal));
        Assert.InRange(guard, 0, publish - 1);
        Assert.Contains(release[publish..], line => line.Trim() == "--commit \"$COMMIT\" \\");
        Assert.Contains(release, line => line.Trim() == "COMMIT: ${{ needs.build.outputs.commit }}");
    }

    /// <summary>
    /// Every action is pinned to a commit, every checkout drops its
    /// credentials, and no expression is expanded inside a shell script, where
    /// a tag name would be code.
    /// </summary>
    [Fact]
    public void ActionsArePinnedAndNoExpressionReachesAShell()
    {
        string[] lines = Lines(Release);
        foreach (string line in lines.Where(line => line.TrimStart().StartsWith("uses:", StringComparison.Ordinal)
                     || line.TrimStart().StartsWith("- uses:", StringComparison.Ordinal)))
        {
            Assert.Matches(@"uses: [\w./-]+@[0-9a-f]{40}$", line.TrimEnd());
        }

        Assert.Equal(
            lines.Count(line => line.Contains("actions/checkout@", StringComparison.Ordinal)),
            lines.Count(line => line.Trim() == "persist-credentials: false"));

        for (int index = 0; index < lines.Length; index++)
        {
            string trimmed = lines[index].TrimStart();
            if (!trimmed.StartsWith("run:", StringComparison.Ordinal))
            {
                continue;
            }

            Assert.DoesNotContain("${{", trimmed, StringComparison.Ordinal);
            int indent = lines[index].Length - trimmed.Length;
            for (int next = index + 1; next < lines.Length && (lines[next].Trim().Length == 0 || Indent(lines[next]) > indent); next++)
            {
                Assert.DoesNotContain("${{", lines[next], StringComparison.Ordinal);
            }
        }
    }

    [GeneratedRegex(@"^\s*(pull_request|pull_request_target|workflow_run)\b", RegexOptions.Multiline)]
    private static partial Regex PullRequestTrigger();

    [GeneratedRegex(@"f""\{api_base\(\)\}/releases"",\s*method=""POST""")]
    private static partial Regex ReleaseCreation();

    [GeneratedRegex(@"<add key=")]
    private static partial Regex SourceEntry();

    [GeneratedRegex(@"<!--.*?-->|\s", RegexOptions.Singleline)]
    private static partial Regex CommentOrSpace();

    [GeneratedRegex(@"\bcreate_release\(args\.tag")]
    private static partial Regex CreateReleaseCall();

    private static IEnumerable<string> Workflows()
    {
        string directory = Path.Combine(RepositoryFiles.Root, ".github", "workflows");
        string[] files = [.. Directory.EnumerateFiles(directory, "*.yml").Order(StringComparer.Ordinal)];
        Assert.Contains(files, file => file.EndsWith("release.yml", StringComparison.Ordinal));
        return files.Select(file => ".github/workflows/" + Path.GetFileName(file));
    }

    /// <summary>The file's lines with comment lines and trailing comments removed.</summary>
    private static string[] Lines(string relativePath)
    {
        return
        [
            .. RepositoryFiles.ReadAllText(relativePath)
                .ReplaceLineEndings("\n")
                .Split('\n')
                .Where(line => !line.TrimStart().StartsWith('#'))
                .Select(line => TrailingComment().Replace(line, string.Empty).TrimEnd()),
        ];
    }

    [GeneratedRegex(@"\s+# .*$")]
    private static partial Regex TrailingComment();

    private static int Indent(string line)
    {
        return line.Length - line.TrimStart().Length;
    }

    /// <summary>
    /// The non-blank lines under <c><paramref name="key"/>:</c> at
    /// <paramref name="indent"/>, up to the next line at that indent or less.
    /// The key must appear exactly once at that indent.
    /// </summary>
    private static string[] Block(string[] lines, string key, int indent = 0)
    {
        string header = new string(' ', indent) + key + ":";
        int start = Assert.Single(
            Enumerable.Range(0, lines.Length),
            index => lines[index] == header || lines[index].StartsWith(header + " ", StringComparison.Ordinal));
        List<string> block = [];
        string inline = lines[start][header.Length..].Trim();
        if (inline.Length > 0 && inline != ">-" && inline != "|")
        {
            block.Add(new string(' ', indent + 2) + inline);
        }

        for (int index = start + 1; index < lines.Length; index++)
        {
            if (lines[index].Trim().Length == 0)
            {
                continue;
            }

            if (Indent(lines[index]) <= indent)
            {
                break;
            }

            block.Add(lines[index]);
        }

        Assert.NotEmpty(block);
        return [.. block];
    }

    /// <summary>Each job under <c>jobs:</c>, by id, as its lines.</summary>
    private static Dictionary<string, string[]> Jobs(string relativePath)
    {
        string[] jobs = Block(Lines(relativePath), "jobs");
        Dictionary<string, string[]> found = [];
        string? current = null;
        List<string> body = [];
        foreach (string line in jobs)
        {
            if (Indent(line) == 2)
            {
                if (current is not null)
                {
                    found.Add(current, [.. body]);
                }

                Assert.Matches(@"^  [A-Za-z0-9_-]+:$", line);
                current = line.Trim().TrimEnd(':');
                body = [];
            }
            else
            {
                body.Add(line);
            }
        }

        if (current is not null)
        {
            found.Add(current, [.. body]);
        }

        return found;
    }

    /// <summary>The single-line value of a job's own <paramref name="key"/>.</summary>
    private static string Value(string[] job, string key)
    {
        string line = Assert.Single(job, line => line.StartsWith($"    {key}: ", StringComparison.Ordinal));
        return line[$"    {key}: ".Length..].Trim();
    }

    private static string[] Permissions(string[] job)
    {
        return [.. Block(job, "permissions", indent: 4).Select(line => line.Trim())];
    }
}
