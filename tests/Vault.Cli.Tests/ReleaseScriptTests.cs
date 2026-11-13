using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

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

    private const string BuiltCommit = "0123456789abcdef0123456789abcdef01234567";

    private const string OtherCommit = "fedcba9876543210fedcba9876543210fedcba98";

    private static readonly string[] AssetNames = ["vault-1.2.3-linux-x64", "vault-1.2.3-win-x64.exe", "SHA256SUMS"];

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

    /// <summary>
    /// A tag push names the commit it pushed, and a checkout of the tag at
    /// any other commit fails before anything else is checked.
    /// </summary>
    [ReleaseScriptFact]
    public void APushedCommitThatIsNotTheCheckoutFailsTheSourceGuard()
    {
        using GitFixture git = new();

        ScriptRun matching = git.Source(git.Tagged, git.Tagged, "--pushed", git.Tagged);
        ScriptRun other = git.Source(git.Tagged, git.Tagged, "--pushed", git.Later);

        Assert.Equal(0, matching.ExitCode);
        Assert.Equal(1, other.ExitCode);
        Assert.Contains($"the tag push named {git.Later} but the checkout of {Tag} is at {git.Tagged}", other.Stderr, StringComparison.Ordinal);
    }

    /// <summary>
    /// A global git configuration another job on the runner could write, here
    /// one whose excludes file hides every planted file, does not reach the
    /// guard: the planted file still fails it.
    /// </summary>
    [ReleaseScriptFact]
    public void AGlobalGitConfigurationCannotHideAPlantedFile()
    {
        using GitFixture git = new();
        using ScratchDirectory home = new();
        string excludes = home.Write("excludes", "*.cs\n"u8.ToArray());
        home.Write(".gitconfig", Encoding.UTF8.GetBytes($"[core]\n\texcludesFile = {excludes.Replace('\\', '/')}\n"));
        git.Environment["HOME"] = home.Path;
        git.Environment["USERPROFILE"] = home.Path;
        git.Environment["XDG_CONFIG_HOME"] = home.Path;
        git.Directory.Write("src/Planted.cs", "class Planted { }"u8.ToArray());

        ScriptRun run = git.Source(git.Tagged, git.Tagged);

        Assert.Equal(1, run.ExitCode);
        Assert.Contains("src/Planted.cs", run.Stderr, StringComparison.Ordinal);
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

    /// <summary>
    /// Every asset landed, but the tag no longer names the commit they were
    /// built from, so the release is not what it claims to be.
    /// </summary>
    [ReleaseScriptFact]
    public void ATagMovedByReadBackFailsIt()
    {
        using ReleaseFixture release = new() { TagOnGitHub = OtherCommit };

        ScriptRun run = release.ReadBack();

        Assert.Equal(1, run.ExitCode);
        Assert.Contains($"tag {Tag} has moved: the assets were built from {BuiltCommit} and it names {OtherCommit} now", run.Stderr, StringComparison.Ordinal);
    }

    /// <summary>
    /// No release yet: one is created as a draft naming the built commit,
    /// filled, published naming it again, and read back.
    /// </summary>
    [ReleaseScriptFact]
    public void ANewReleaseIsCreatedAsADraftFilledAndThenPublished()
    {
        using PublishFixture publish = new();

        ScriptRun run = publish.Run();

        Assert.Equal(0, run.ExitCode);
        JsonObject release = Assert.Single(publish.Api.Releases);
        Assert.False(release["draft"]!.GetValue<bool>());
        Assert.Equal(AssetNames, FakeReleasesApi.AssetNames(release));
        Assert.Collection(
            publish.Api.Writes,
            create =>
            {
                Assert.True(create["draft"]!.GetValue<bool>());
                Assert.Equal(Tag, create["tag_name"]!.GetValue<string>());
                Assert.Equal(BuiltCommit, create["target_commitish"]!.GetValue<string>());
            },
            update =>
            {
                Assert.False(update["draft"]!.GetValue<bool>());
                Assert.Equal(BuiltCommit, update["target_commitish"]!.GetValue<string>());
                Assert.Equal("true", update["make_latest"]!.GetValue<string>());
            });
        string[] requests = [.. publish.Api.Requests];
        int created = Array.IndexOf(requests, $"POST /repos/{FakeReleasesApi.Repository}/releases");
        int[] uploads = [.. Enumerable.Range(0, requests.Length).Where(index => requests[index].StartsWith("POST /uploads/", StringComparison.Ordinal))];
        int published = Array.FindIndex(requests, request => request.StartsWith("PATCH ", StringComparison.Ordinal));
        Assert.Equal(3, uploads.Length);
        Assert.InRange(created, 0, uploads[0] - 1);
        Assert.InRange(published, uploads[^1] + 1, requests.Length - 1);
        Assert.Contains($"{Tag} carries", run.Stdout, StringComparison.Ordinal);
    }

    /// <summary>
    /// A release published after a higher version, a patch to an older line or
    /// a late re-dispatch, does not become Latest, which is what a download
    /// without a tag takes; one above every published version does, and a
    /// draft or another kind of tag is not a version it is compared with.
    /// </summary>
    [ReleaseScriptFact]
    public void OnlyTheHighestPublishedVersionBecomesLatest()
    {
        (string[] Published, string Expected)[] cases =
        [
            (["v1.10.0"], "false"),
            (["v2.0.0", "v1.2.4"], "false"),
            (["v1.2.2", "v0.9.9"], "true"),
            (["v1.2.10-rc.1", "edge-v9.0.0"], "true"),
        ];

        foreach ((string[] published, string expected) in cases)
        {
            using PublishFixture publish = new();
            foreach (string tag in published)
            {
                publish.Api.AddRelease(tag, draft: false);
            }

            publish.Api.AddRelease("v9.9.9", draft: true);

            ScriptRun run = publish.Run();

            Assert.Equal(0, run.ExitCode);
            JsonObject update = publish.Api.Writes.Single(write => write.ContainsKey("make_latest"));
            Assert.Equal(expected, update["make_latest"]!.GetValue<string>());
        }
    }

    /// <summary>
    /// A draft an interrupted run left is found in the release list, which
    /// the by-tag endpoint does not show, and finished rather than
    /// duplicated; its stale asset is replaced.
    /// </summary>
    [ReleaseScriptFact]
    public void ADraftLeftByAnInterruptedRunIsFinishedNotDuplicated()
    {
        using PublishFixture publish = new();
        publish.Api.AddRelease(Tag, draft: true, (AssetNames[0], Binary(), true));

        ScriptRun run = publish.Run();

        Assert.Equal(0, run.ExitCode);
        JsonObject release = Assert.Single(publish.Api.Releases);
        Assert.False(release["draft"]!.GetValue<bool>());
        Assert.Equal(AssetNames.Order(StringComparer.Ordinal), FakeReleasesApi.AssetNames(release).Order(StringComparer.Ordinal));
        Assert.DoesNotContain($"POST /repos/{FakeReleasesApi.Repository}/releases", publish.Api.Requests);
        Assert.Single(publish.Api.Requests, request => request.StartsWith("DELETE ", StringComparison.Ordinal));
        Assert.Equal(3, publish.Api.Requests.Count(request => request.StartsWith("POST /uploads/", StringComparison.Ordinal)));
    }

    /// <summary>
    /// A draft's asset whose digest GitHub does not report cannot be
    /// compared, and a draft has no downloaders yet, so it is replaced.
    /// </summary>
    [ReleaseScriptFact]
    public void ADraftsAssetWithoutADigestIsReplaced()
    {
        using PublishFixture publish = new();
        publish.Api.AddRelease(Tag, draft: true, (AssetNames[0], publish.Content(AssetNames[0]), false));

        ScriptRun run = publish.Run();

        Assert.Equal(0, run.ExitCode);
        Assert.Single(publish.Api.Requests, request => request.StartsWith("DELETE ", StringComparison.Ordinal));
    }

    /// <summary>
    /// A dispatch that rebuilds a published release produces the same bytes,
    /// so nothing is uploaded, deleted, created, or changed.
    /// </summary>
    [ReleaseScriptFact]
    public void APublishedReleaseWithTheSameBytesIsLeftAlone()
    {
        using PublishFixture publish = new();
        publish.Api.AddRelease(Tag, draft: false, [.. AssetNames.Select(name => (name, publish.Content(name), true))]);

        ScriptRun run = publish.Run();

        Assert.Equal(0, run.ExitCode);
        Assert.All(publish.Api.Requests, request => Assert.StartsWith("GET ", request, StringComparison.Ordinal));
        Assert.Contains("already attached with the same bytes", run.Stdout, StringComparison.Ordinal);
    }

    /// <summary>
    /// A published asset with other bytes, or with no digest to compare, is
    /// refused and left exactly as it is: a reproducible build of one commit
    /// cannot produce two, and replacing it would change the release under
    /// whoever downloaded it.
    /// </summary>
    [ReleaseScriptFact]
    public void APublishedAssetWithOtherOrUnverifiableBytesIsRefusedAndKept()
    {
        foreach (bool digest in new[] { true, false })
        {
            using PublishFixture publish = new();
            byte[] content = digest ? Binary() : publish.Content(AssetNames[0]);
            publish.Api.AddRelease(Tag, draft: false, (AssetNames[0], content, digest));

            ScriptRun run = publish.Run();

            Assert.Equal(1, run.ExitCode);
            Assert.Contains($"{AssetNames[0]} is already on the {Tag} release with different or unverifiable bytes", run.Stderr, StringComparison.Ordinal);
            Assert.All(publish.Api.Requests, request => Assert.StartsWith("GET ", request, StringComparison.Ordinal));
        }
    }

    [ReleaseScriptFact]
    public void AFailedUploadFailsTheRunAndLeavesTheDraftUnpublished()
    {
        using PublishFixture publish = new();
        publish.Api.UploadFails = System.Net.HttpStatusCode.InternalServerError;

        ScriptRun run = publish.Run();

        Assert.Equal(1, run.ExitCode);
        Assert.Contains($"uploading {AssetNames[0]} answered 500", run.Stderr, StringComparison.Ordinal);
        Assert.True(Assert.Single(publish.Api.Releases)["draft"]!.GetValue<bool>());
        Assert.DoesNotContain(publish.Api.Requests, request => request.StartsWith("PATCH ", StringComparison.Ordinal));
    }

    /// <summary>
    /// The tag moved after the build: publishing stops before it creates or
    /// changes anything.
    /// </summary>
    [ReleaseScriptFact]
    public void ATagMovedBeforePublishingStopsItBeforeAnyWrite()
    {
        using PublishFixture publish = new();
        publish.Api.Tags[Tag] = OtherCommit;

        ScriptRun run = publish.Run();

        Assert.Equal(1, run.ExitCode);
        Assert.Contains($"tag {Tag} has moved", run.Stderr, StringComparison.Ordinal);
        Assert.All(publish.Api.Requests, request => Assert.StartsWith("GET ", request, StringComparison.Ordinal));
        Assert.Empty(publish.Api.Releases);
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

            Dictionary<string, string?> environment = Api(ApiDirectory.Path);
            foreach ((string name, string? value) in Environment)
            {
                environment[name] = value;
            }

            return ReleaseScript.Run(
                Directory.Path,
                environment,
                ["source", "--tag", Tag, "--commit", expected, .. options]);
        }

        /// <summary>Variables added to the guard's environment.</summary>
        public Dictionary<string, string?> Environment { get; } = new(StringComparer.Ordinal);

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
    /// The three assets built for <see cref="Tag"/> from
    /// <see cref="BuiltCommit"/>, release notes, and a fake releases API in
    /// which the tag names that commit.
    /// </summary>
    private sealed class PublishFixture : IDisposable
    {
        private readonly Dictionary<string, byte[]> contents = new(StringComparer.Ordinal);

        public PublishFixture()
        {
            foreach (string name in AssetNames)
            {
                contents[name] = Binary();
                Local.Write(name, contents[name]);
            }

            Notes = Notebook.Write("release-notes.md", "### vault 1.2.3\n"u8.ToArray());
            Api.Tags[Tag] = BuiltCommit;
        }

        public FakeReleasesApi Api { get; } = new();

        public ScratchDirectory Local { get; } = new();

        public ScratchDirectory Notebook { get; } = new();

        public string Notes { get; }

        public byte[] Content(string name)
        {
            return contents[name];
        }

        public ScriptRun Run()
        {
            return ReleaseScript.Run(
                RepositoryFiles.Root,
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["GITHUB_API_URL"] = Api.BaseUrl,
                    ["GITHUB_REPOSITORY"] = FakeReleasesApi.Repository,
                },
                ["publish", "--tag", Tag, "--commit", BuiltCommit, "--directory", Local.Path, "--notes", Notes, .. AssetNames.SelectMany(name => new[] { "--asset", name })]);
        }

        public void Dispose()
        {
            Api.Dispose();
            Local.Dispose();
            Notebook.Dispose();
        }
    }

    /// <summary>
    /// The three assets built for <see cref="Tag"/>, and a canned published
    /// release that carries each of them whole until a test breaks one.
    /// </summary>
    private sealed class ReleaseFixture : IDisposable
    {
        private static readonly string[] Names = AssetNames;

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

        /// <summary>The commit the tag names on GitHub at read-back.</summary>
        public string TagOnGitHub { get; set; } = BuiltCommit;

        public ScriptRun ReadBack()
        {
            ApiDirectory.Write($"repos/{Repository}/commits/refs/tags/{Tag}", Encoding.ASCII.GetBytes(TagOnGitHub));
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
                ["readback", "--tag", Tag, "--commit", BuiltCommit, "--directory", Local.Path, .. Names.SelectMany(name => new[] { "--asset", name })]);
        }

        public void Dispose()
        {
            Local.Dispose();
            ApiDirectory.Dispose();
        }
    }
}
