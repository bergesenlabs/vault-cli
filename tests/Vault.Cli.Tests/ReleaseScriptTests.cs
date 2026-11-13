using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Vault.Cli.Tests;

/// <summary>
/// The release workflow's guards in <c>.github/scripts/release.py</c>, each
/// run against planted inputs: tags that are and are not release tags, a
/// missing toolchain, a checkout or a tag that moved, a dirty tree, files
/// that must never ship, a token inside a binary, and a release missing an
/// asset. The GitHub API is a <c>file://</c> directory of canned answers.
/// </summary>
public sealed class ReleaseScriptTests
{
    private const string Repository = "bergesenlabs/vault-cli";

    private const string Tag = "v1.2.3";

    [ReleaseScriptFact]
    public void AReleaseTagIsVMajorMinorPatch()
    {
        foreach ((string tag, string version) in new[] { ("v0.1.0", "0.1.0"), ("v10.20.30", "10.20.30"), ("v1.0.0", "1.0.0") })
        {
            ScriptRun run = ReleaseScript.Run(RepositoryFiles.Root, NoApi(), "tag", tag);

            Assert.Equal(0, run.ExitCode);
            Assert.Equal($"name={tag}\nversion={version}\n", run.Stdout.ReplaceLineEndings("\n"));
        }
    }

    [ReleaseScriptFact]
    public void AnythingElseIsNotAReleaseTag()
    {
        foreach (string tag in new[] { "v1.2", "1.2.3", "v01.2.3", "v1.02.3", "v1.2.3-rc.1", "v1.2.3.4", "V1.2.3", "v1.2.3\n", "main", "" })
        {
            ScriptRun run = ReleaseScript.Run(RepositoryFiles.Root, NoApi(), "tag", tag);

            Assert.Equal(1, run.ExitCode);
            Assert.Empty(run.Stdout);
            Assert.Contains("is not a release tag", run.Stderr, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// With no clang on PATH the check fails and names clang, before any
    /// build. There is no fallback to another artifact kind.
    /// </summary>
    [ReleaseScriptFact]
    public void AMissingClangFailsTheToolchainCheckByName()
    {
        using ScratchDirectory bin = new();

        ScriptRun run = ReleaseScript.Run(RepositoryFiles.Root, Toolchain(bin.Path), "toolchain");

        Assert.Equal(1, run.ExitCode);
        Assert.Contains("clang is not on PATH", run.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("zlib", run.Stderr, StringComparison.Ordinal);
    }

    [ReleaseScriptFact]
    public void MissingZlibHeadersFailTheToolchainCheckByName()
    {
        using ScratchDirectory bin = new();
        FakeClang(bin, includeSucceeds: false);

        ScriptRun run = ReleaseScript.Run(RepositoryFiles.Root, Toolchain(bin.Path), "toolchain");

        Assert.Equal(1, run.ExitCode);
        Assert.Contains("zlib development headers", run.Stderr, StringComparison.Ordinal);
        Assert.Contains("zlib1g-dev", run.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("not on PATH", run.Stderr, StringComparison.Ordinal);
    }

    [ReleaseScriptFact]
    public void ClangThatIncludesZlibPassesTheToolchainCheck()
    {
        using ScratchDirectory bin = new();
        FakeClang(bin, includeSucceeds: true);

        ScriptRun run = ReleaseScript.Run(RepositoryFiles.Root, Toolchain(bin.Path), "toolchain");

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("zlib.h: present", run.Stdout, StringComparison.Ordinal);
    }

    [ReleaseScriptFact]
    public void TheCheckedOutTagCommitWithACleanTreePassesTheSourceGuard()
    {
        using GitFixture git = new();

        ScriptRun run = git.Source(git.Tagged, git.Tagged, "--pristine");

        Assert.Equal(0, run.ExitCode);
        Assert.Contains($"{Tag} is {git.Tagged}", run.Stdout, StringComparison.Ordinal);
    }

    /// <summary>
    /// The tag moved between resolution and packaging: the checkout is still
    /// the commit the run resolved, but the tag now names another. The run
    /// fails rather than packaging either.
    /// </summary>
    [ReleaseScriptFact]
    public void ATagMovedSinceTheRunStartedFailsTheSourceGuard()
    {
        using GitFixture git = new();

        ScriptRun run = git.Source(git.Tagged, git.Later);

        Assert.Equal(1, run.ExitCode);
        Assert.Contains($"tag {Tag} has moved: it named {git.Tagged} when the run started and names {git.Later} now", run.Stderr, StringComparison.Ordinal);
    }

    [ReleaseScriptFact]
    public void ACheckoutAtAnotherCommitFailsTheSourceGuard()
    {
        using GitFixture git = new();
        git.Checkout(git.Later);

        ScriptRun run = git.Source(git.Tagged, git.Tagged);

        Assert.Equal(1, run.ExitCode);
        Assert.Contains($"the checkout is at {git.Later}, not at {git.Tagged}", run.Stderr, StringComparison.Ordinal);
    }

    [ReleaseScriptFact]
    public void AChangedOrUntrackedFileFailsTheSourceGuard()
    {
        foreach (string planted in new[] { "README.md", "src/Planted.cs" })
        {
            using GitFixture git = new();
            git.Directory.Write(planted, "changed"u8.ToArray());

            ScriptRun run = git.Source(git.Tagged, git.Tagged);

            Assert.Equal(1, run.ExitCode);
            Assert.Contains($"the working tree does not match {git.Tagged}: {planted}", run.Stderr, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// An ignored file is refused before the build, which starts from a
    /// pristine checkout, and allowed after it, when bin/ and obj/ exist.
    /// </summary>
    [ReleaseScriptFact]
    public void AnIgnoredFileFailsOnlyThePristineSourceGuard()
    {
        using GitFixture git = new();
        git.Directory.Write("obj/stale.cs", "class Stale { }"u8.ToArray());

        ScriptRun pristine = git.Source(git.Tagged, git.Tagged, "--pristine");
        ScriptRun built = git.Source(git.Tagged, git.Tagged);

        Assert.Equal(1, pristine.ExitCode);
        Assert.Contains("does not match", pristine.Stderr, StringComparison.Ordinal);
        Assert.Contains("obj/", pristine.Stderr, StringComparison.Ordinal);
        Assert.Equal(0, built.ExitCode);
    }

    [ReleaseScriptFact]
    public void ATagGitHubDoesNotHaveFailsTheSourceGuard()
    {
        using GitFixture git = new();

        ScriptRun run = git.Source(git.Tagged, tagOnGitHub: null);

        Assert.Equal(1, run.ExitCode);
        Assert.Contains($"tag {Tag} does not exist", run.Stderr, StringComparison.Ordinal);
    }

    [ReleaseScriptFact]
    public void AnAbbreviatedCommitIsRefusedByTheSourceGuard()
    {
        using GitFixture git = new();

        ScriptRun run = git.Source(git.Tagged[..12], git.Tagged);

        Assert.Equal(1, run.ExitCode);
        Assert.Contains("is not a full commit id", run.Stderr, StringComparison.Ordinal);
    }

    [ReleaseScriptFact]
    public void OnlyTheExpectedBinariesPassInspection()
    {
        using ScratchDirectory output = new();
        output.Write("vault", Binary());

        ScriptRun run = Inspect(output, "vault");

        Assert.Equal(0, run.ExitCode);
    }

    /// <summary>
    /// Each kind of file that must never ship fails inspection with its own
    /// reason, beside a binary that would otherwise pass.
    /// </summary>
    [ReleaseScriptFact]
    public void SourceSymbolsAndConfigurationFailInspection()
    {
        (string File, string Reason)[] planted =
        [
            ("vault.pdb", "is a debug symbol file"),
            ("vault.dbg", "is a debug symbol file"),
            ("Program.cs", "is a source file"),
            ("Pages/Index.cshtml", "is a source file"),
            ("appsettings.json", "is a configuration file"),
            ("appsettings.Production.json", "is a configuration file"),
            ("vault.runtimeconfig.json", "is a configuration file"),
            ("vault.dll.config", "is a configuration file"),
            ("notes.txt", "is not an expected artifact"),
        ];

        foreach ((string file, string reason) in planted)
        {
            using ScratchDirectory output = new();
            output.Write("vault", Binary());
            output.Write(file, "{}"u8.ToArray());

            ScriptRun run = Inspect(output, "vault");

            Assert.Equal(1, run.ExitCode);
            Assert.Contains($"{file} {reason}", run.Stderr, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// An issued key inside a binary fails inspection, written either way
    /// .NET could carry it: UTF-8, and the UTF-16LE of a string literal.
    /// </summary>
    [ReleaseScriptFact]
    public void AnAgentTokenInABinaryFailsInspection()
    {
        string token = IssuedTokenReference.Generate();
        foreach (Encoding encoding in new Encoding[] { new UTF8Encoding(false), new UnicodeEncoding(false, false) })
        {
            using ScratchDirectory output = new();
            output.Write("vault", [.. Binary(), .. encoding.GetBytes(token), .. Binary()]);

            ScriptRun run = Inspect(output, "vault");

            Assert.Equal(1, run.ExitCode);
            Assert.Contains("vault contains an agent token", run.Stderr, StringComparison.Ordinal);
            Assert.DoesNotContain(token, run.Stderr, StringComparison.Ordinal);
            Assert.DoesNotContain(token, run.Stdout, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// The marker alone is in every build, because the key-shape check
    /// compares against it, and so is a near miss without a key's separator.
    /// Neither is a token.
    /// </summary>
    [ReleaseScriptFact]
    public void TheMarkerWithoutAKeyPassesInspection()
    {
        foreach (string text in new[] { AgentKeyShape.Marker, $"{AgentKeyShape.Marker}abcdefghijk", $"{AgentKeyShape.Marker}abcdefghij." })
        {
            foreach (Encoding encoding in new Encoding[] { new UTF8Encoding(false), new UnicodeEncoding(false, false) })
            {
                using ScratchDirectory output = new();
                output.Write("vault", [.. Binary(), .. encoding.GetBytes(text), .. Binary()]);

                ScriptRun run = Inspect(output, "vault");

                Assert.Equal(0, run.ExitCode);
            }
        }
    }

    [ReleaseScriptFact]
    public void AMissingOrEmptyBinaryFailsInspection()
    {
        using ScratchDirectory missing = new();
        missing.Write("vault", Binary());
        using ScratchDirectory empty = new();
        empty.Write("vault", []);

        ScriptRun absent = Inspect(missing, "vault", "vault.exe");
        ScriptRun hollow = Inspect(empty, "vault");

        Assert.Equal(1, absent.ExitCode);
        Assert.Contains("vault.exe is missing", absent.Stderr, StringComparison.Ordinal);
        Assert.Equal(1, hollow.ExitCode);
        Assert.Contains("vault is empty", hollow.Stderr, StringComparison.Ordinal);
    }

    [ReleaseScriptFact]
    public void AReleaseCarryingEveryAssetWholePassesTheReadBack()
    {
        using ReleaseFixture release = new();

        ScriptRun run = release.ReadBack();

        Assert.Equal(0, run.ExitCode);
        Assert.Contains($"{Tag} carries", run.Stdout, StringComparison.Ordinal);
    }

    /// <summary>
    /// Reading the release back fails for an asset that never landed, one
    /// that landed empty, one of another size, and one whose digest is not
    /// the one built, each by name.
    /// </summary>
    [ReleaseScriptFact]
    public void AMissingEmptyOrDifferentAssetFailsTheReadBack()
    {
        (Action<ReleaseFixture> Break, string Reason)[] cases =
        [
            (release => release.Assets.RemoveAt(1), "vault-1.2.3-win-x64.exe is missing"),
            (release => release.Assets[0]["size"] = 0, "vault-1.2.3-linux-x64 is empty"),
            (release => release.Assets[2]["size"] = 1, "SHA256SUMS is 1 bytes on the release"),
            (release => release.Assets[0]["digest"] = $"sha256:{new string('0', 64)}", "vault-1.2.3-linux-x64 on the release does not have the SHA-256 built here"),
        ];

        foreach ((Action<ReleaseFixture> breakIt, string reason) in cases)
        {
            using ReleaseFixture release = new();
            breakIt(release);

            ScriptRun run = release.ReadBack();

            Assert.Equal(1, run.ExitCode);
            Assert.Contains(reason, run.Stderr, StringComparison.Ordinal);
        }
    }

    [ReleaseScriptFact]
    public void NoPublishedReleaseFailsTheReadBack()
    {
        using ReleaseFixture release = new() { Published = false };

        ScriptRun run = release.ReadBack();

        Assert.Equal(1, run.ExitCode);
        Assert.Contains($"there is no published release for {Tag}", run.Stderr, StringComparison.Ordinal);
    }

    private static Dictionary<string, string?> NoApi()
    {
        return new Dictionary<string, string?>(StringComparer.Ordinal);
    }

    private static Dictionary<string, string?> Api(string directory)
    {
        return new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["GITHUB_API_URL"] = new Uri(directory).AbsoluteUri,
            ["GITHUB_REPOSITORY"] = Repository,
        };
    }

    private static Dictionary<string, string?> Toolchain(string bin)
    {
        return new Dictionary<string, string?>(StringComparer.Ordinal) { ["PATH"] = bin };
    }

    /// <summary>
    /// A clang that answers <c>--version</c>, reads what it is given using
    /// shell builtins only, since PATH holds nothing else, and succeeds or
    /// fails at the include.
    /// </summary>
    private static void FakeClang(ScratchDirectory bin, bool includeSucceeds)
    {
        if (OperatingSystem.IsWindows())
        {
            bin.Write("clang.cmd", Encoding.ASCII.GetBytes(
                "@echo off\r\nif \"%1\"==\"--version\" (echo fake clang 1.0& exit /b 0)\r\n"
                + "exit /b " + (includeSucceeds ? "0" : "1") + "\r\n"));
            return;
        }

        string path = bin.Write("clang", Encoding.ASCII.GetBytes(
            "#!/bin/sh\nif [ \"$1\" = \"--version\" ]; then echo 'fake clang 1.0'; exit 0; fi\n"
            + "while IFS= read -r line; do :; done\n"
            + "exit " + (includeSucceeds ? "0" : "1") + "\n"));
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static ScriptRun Inspect(ScratchDirectory output, params string[] expected)
    {
        return ReleaseScript.Run(
            RepositoryFiles.Root,
            NoApi(),
            ["inspect", output.Path, .. expected.SelectMany(name => new[] { "--expect", name })]);
    }

    private static byte[] Binary()
    {
        return RandomNumberGenerator.GetBytes(512)
            .Select(value => (byte)(value | 0x80))
            .ToArray();
    }

    /// <summary>
    /// A repository with a commit tagged <see cref="Tag"/> and a later one,
    /// checked out at the tagged commit, and a canned API that answers which
    /// commit the tag names on GitHub.
    /// </summary>
    private sealed class GitFixture : IDisposable
    {
        public GitFixture()
        {
            Git("init", "--quiet", "--initial-branch=main");
            Directory.Write(".gitignore", "obj/\n"u8.ToArray());
            Directory.Write("README.md", "first"u8.ToArray());
            Git("add", ".");
            Git("commit", "--quiet", "--message", "first");
            Git("tag", Tag);
            Tagged = Git("rev-parse", "HEAD").Trim();
            Directory.Write("README.md", "second"u8.ToArray());
            Git("commit", "--quiet", "--all", "--message", "second");
            Later = Git("rev-parse", "HEAD").Trim();
            Checkout(Tagged);
        }

        public ScratchDirectory Directory { get; } = new();

        public ScratchDirectory ApiDirectory { get; } = new();

        public string Tagged { get; }

        public string Later { get; }

        public void Checkout(string commit)
        {
            Git("checkout", "--quiet", "--detach", commit);
        }

        public ScriptRun Source(string expected, string? tagOnGitHub, params string[] options)
        {
            string answer = ApiDirectory.Combine("repos", "bergesenlabs", "vault-cli", "commits", "refs", "tags", Tag);
            if (File.Exists(answer))
            {
                File.Delete(answer);
            }

            if (tagOnGitHub is not null)
            {
                ApiDirectory.Write($"repos/{Repository}/commits/refs/tags/{Tag}", Encoding.ASCII.GetBytes(tagOnGitHub));
            }

            return ReleaseScript.Run(
                Directory.Path,
                Api(ApiDirectory.Path),
                ["source", "--tag", Tag, "--commit", expected, .. options]);
        }

        public void Dispose()
        {
            Directory.Dispose();
            ApiDirectory.Dispose();
        }

        private string Git(params string[] arguments)
        {
            ProcessStartInfo start = new("git")
            {
                WorkingDirectory = Directory.Path,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (string option in new[] { "-c", "user.name=release-test", "-c", "user.email=release-test@example.invalid", "-c", "core.autocrlf=false", "-c", "commit.gpgsign=false", "-c", "tag.gpgsign=false" })
            {
                start.ArgumentList.Add(option);
            }

            foreach (string argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }

            start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            start.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
            using Process process = Process.Start(start)!;
            string output = process.StandardOutput.ReadToEnd();
            string error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode != 0)
            {
                Assert.Fail($"git {string.Join(' ', arguments)} failed: {error}");
            }

            return output;
        }
    }

    /// <summary>
    /// The three assets built for <see cref="Tag"/>, and a canned published
    /// release that carries each of them whole until a test breaks one.
    /// </summary>
    private sealed class ReleaseFixture : IDisposable
    {
        private static readonly string[] Names = ["vault-1.2.3-linux-x64", "vault-1.2.3-win-x64.exe", "SHA256SUMS"];

        public ReleaseFixture()
        {
            foreach (string name in Names)
            {
                byte[] content = Binary();
                Local.Write(name, content);
                Assets.Add(new Dictionary<string, object>
                {
                    ["name"] = name,
                    ["size"] = content.Length,
                    ["digest"] = $"sha256:{Convert.ToHexStringLower(SHA256.HashData(content))}",
                });
            }
        }

        public ScratchDirectory Local { get; } = new();

        public ScratchDirectory ApiDirectory { get; } = new();

        public List<Dictionary<string, object>> Assets { get; } = [];

        public bool Published { get; init; } = true;

        public ScriptRun ReadBack()
        {
            if (Published)
            {
                StringBuilder json = new("{\"tag_name\":\"" + Tag + "\",\"draft\":false,\"assets\":[");
                json.AppendJoin(',', Assets.Select(asset => string.Create(
                    CultureInfo.InvariantCulture,
                    $"{{\"name\":\"{asset["name"]}\",\"size\":{asset["size"]},\"digest\":\"{asset["digest"]}\"}}")));
                json.Append("]}");
                ApiDirectory.Write($"repos/{Repository}/releases/tags/{Tag}", Encoding.UTF8.GetBytes(json.ToString()));
            }

            return ReleaseScript.Run(
                RepositoryFiles.Root,
                Api(ApiDirectory.Path),
                ["readback", "--tag", Tag, "--directory", Local.Path, .. Names.SelectMany(name => new[] { "--asset", name })]);
        }

        public void Dispose()
        {
            Local.Dispose();
            ApiDirectory.Dispose();
        }
    }
}
