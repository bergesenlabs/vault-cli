using System.Diagnostics;
using System.Text;

namespace Vault.Cli.Tests;

/// <summary>
/// <c>.github/scripts/build-binaries.sh</c>, the build-twice comparison, run
/// in a throwaway git repository with a fake <c>dotnet</c> on PATH that
/// records each call, refuses to run over a leftover <c>obj/</c>, and can be
/// told to make its second round differ.
/// </summary>
public sealed class BuildBinariesScriptTests
{
    private static readonly string ScriptPath =
        Path.Combine(RepositoryFiles.Root, ".github", "scripts", "build-binaries.sh");

    /// <summary>
    /// Two identical rounds pass. Each publishes both targets, stamped with
    /// the version, from a locked restore; the first in the checkout with the
    /// environment's package cache, the second in a worktree of the same
    /// commit elsewhere with a cache of its own, each from no obj/.
    /// </summary>
    [BashFact]
    public void IdenticalRoundsPassAndTheSecondBuildsElsewhere()
    {
        using ScratchDirectory work = new();

        ScriptRun run = Build(work, "1.2.3", differ: null);

        if (run.ExitCode != 0)
        {
            Assert.Fail(run.Stderr);
        }

        Assert.Contains("linux-x64/vault: identical across both builds", run.Stdout, StringComparison.Ordinal);
        Assert.Contains("win-x64/vault.exe: identical across both builds", run.Stdout, StringComparison.Ordinal);
        Call[] calls = Calls(work);
        Assert.Equal(["linux-x64", "win-x64", "linux-x64", "win-x64"], calls.Select(call => call.Runtime));
        Assert.All(calls, call =>
        {
            Assert.StartsWith("publish src/Vault.Cli/Vault.Cli.csproj ", call.Arguments, StringComparison.Ordinal);
            Assert.Contains("-p:Version=1.2.3", call.Arguments, StringComparison.Ordinal);
            Assert.Contains("-p:RestoreLockedMode=true", call.Arguments, StringComparison.Ordinal);
            Assert.Contains("-p:ContinuousIntegrationBuild=true", call.Arguments, StringComparison.Ordinal);
        });
        Assert.Equal(calls[0].Directory, calls[1].Directory);
        Assert.Equal(calls[2].Directory, calls[3].Directory);
        Assert.NotEqual(calls[0].Directory, calls[2].Directory);
        Assert.EndsWith("/out/tree", calls[2].Directory, StringComparison.Ordinal);
        Assert.Equal("first-cache", calls[0].Cache);
        Assert.EndsWith("/out/nuget-second", calls[2].Cache, StringComparison.Ordinal);
        Assert.False(Directory.Exists(work.Combine("out", "tree")), "The second round's worktree was left behind.");
    }

    /// <summary>
    /// One byte of difference, or one extra file, in the second round fails
    /// the run and names the target.
    /// </summary>
    [BashFact]
    public void ARoundThatDiffersByAByteOrAFileFails()
    {
        foreach (string differ in new[] { "byte", "file" })
        {
            using ScratchDirectory work = new();

            ScriptRun run = Build(work, "1.2.3", differ);

            Assert.Equal(1, run.ExitCode);
            Assert.Contains("win-x64: the two builds of one commit differ", run.Stderr, StringComparison.Ordinal);
            Assert.DoesNotContain("linux-x64: the two builds", run.Stderr, StringComparison.Ordinal);
        }
    }

    [BashFact]
    public void AVersionThatIsNotMajorMinorPatchBuildsNothing()
    {
        foreach (string version in new[] { "1.2", "v1.2.3", "1.2.3-rc.1", "01.2.3", string.Empty })
        {
            using ScratchDirectory work = new();

            ScriptRun run = Build(work, version, differ: null);

            Assert.NotEqual(0, run.ExitCode);
            Assert.False(File.Exists(work.Combine("calls.log")), $"dotnet ran for version '{version}'.");
        }
    }

    private static Call[] Calls(ScratchDirectory work)
    {
        return
        [
            .. File.ReadAllLines(work.Combine("calls.log")).Select(line =>
            {
                string[] parts = line.Split('|');
                string[] words = parts[2].Split(' ');
                return new Call(parts[0], parts[1], parts[2], words[Array.IndexOf(words, "--runtime") + 1]);
            }),
        ];
    }

    /// <summary>
    /// Runs the script in <paramref name="work"/>, made a git repository with
    /// one commit, with a fake dotnet that logs its directory, its package
    /// cache, and its arguments, fails if <c>src/Vault.Cli/obj</c> exists when
    /// it starts, and writes the target's binary into <c>--output</c>; with
    /// <paramref name="differ"/>, its fourth call (the second round's win-x64)
    /// adds a byte or a file.
    /// </summary>
    private static ScriptRun Build(ScratchDirectory work, string version, string? differ)
    {
        work.Write("src/Vault.Cli/Vault.Cli.csproj", "<Project />"u8.ToArray());
        work.Write(".gitignore", "out/\nfake-bin/\ncalls.log\nsrc/Vault.Cli/obj/\n"u8.ToArray());
        Git(work, "init", "--quiet", "--initial-branch=main");
        Git(work, "add", ".");
        Git(work, "commit", "--quiet", "--message", "fixture");

        string bin = work.Combine("fake-bin");
        Directory.CreateDirectory(bin);
        string fake = Path.Combine(bin, "dotnet");
        File.WriteAllBytes(fake, Encoding.ASCII.GetBytes(
            "#!/usr/bin/env bash\n"
            + "set -eu\n"
            + "if [ -e src/Vault.Cli/obj ]; then echo 'obj/ left from an earlier build' >&2; exit 3; fi\n"
            + "mkdir -p src/Vault.Cli/obj\n"
            + "echo \"$(pwd)|${NUGET_PACKAGES:-}|$*\" >> \"$FAKE_LOG\"\n"
            + "n=$(wc -l < \"$FAKE_LOG\")\n"
            + "rid=''; out=''\n"
            + "while [ $# -gt 0 ]; do case \"$1\" in --runtime) rid=$2; shift;; --output) out=$2; shift;; esac; shift; done\n"
            + "mkdir -p \"$out\"\n"
            + "name=vault; [ \"$rid\" = win-x64 ] && name=vault.exe\n"
            + "printf 'binary for %s' \"$rid\" > \"$out/$name\"\n"
            + "if [ \"$n\" -eq 4 ] && [ \"${FAKE_DIFFER:-}\" = byte ]; then printf 'x' >> \"$out/$name\"; fi\n"
            + "if [ \"$n\" -eq 4 ] && [ \"${FAKE_DIFFER:-}\" = file ]; then printf 'extra' > \"$out/extra.dll\"; fi\n"));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        ProcessStartInfo start = new(BashFactAttribute.Bash!)
        {
            WorkingDirectory = work.Path,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(ScriptPath.Replace('\\', '/'));
        start.ArgumentList.Add(version);
        start.ArgumentList.Add("out");
        start.Environment["PATH"] = bin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        start.Environment["FAKE_LOG"] = work.Combine("calls.log").Replace('\\', '/');
        start.Environment["NUGET_PACKAGES"] = "first-cache";
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        if (differ is not null)
        {
            start.Environment["FAKE_DIFFER"] = differ;
        }

        using Process process = Process.Start(start)!;
        process.StandardInput.Close();
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromSeconds(60)))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("build-binaries.sh did not finish.");
        }

        return new ScriptRun(process.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
    }

    private static void Git(ScratchDirectory work, params string[] arguments)
    {
        ProcessStartInfo start = new("git")
        {
            WorkingDirectory = work.Path,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string argument in (string[])["-c", "user.name=build-test", "-c", "user.email=build-test@example.invalid", "-c", "core.autocrlf=false", "-c", "commit.gpgsign=false", .. arguments])
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        using Process process = Process.Start(start)!;
        string error = process.StandardError.ReadToEnd();
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            Assert.Fail($"git {string.Join(' ', arguments)} failed: {error}");
        }
    }

    private sealed record Call(string Directory, string Cache, string Arguments, string Runtime);
}

/// <summary>
/// A fact that needs bash. On Linux, where the release runs, it always runs;
/// on Windows it runs under Git for Windows' bash when that is installed and
/// is skipped otherwise.
/// </summary>
internal sealed class BashFactAttribute : FactAttribute
{
    public BashFactAttribute()
    {
        if (Bash is null)
        {
            Skip = "No bash; build-binaries.sh runs on Linux, where CI runs this.";
        }
    }

    public static string? Bash { get; } = Locate();

    private static string? Locate()
    {
        if (!OperatingSystem.IsWindows())
        {
            return "bash";
        }

        string gitBash = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Git",
            "bin",
            "bash.exe");
        return File.Exists(gitBash) ? gitBash : null;
    }
}
