using System.Diagnostics;
using System.Text;

namespace Vault.Cli.Tests;

/// <summary>
/// <c>.github/scripts/build-binaries.sh</c>, the build-twice comparison, run
/// with a fake <c>dotnet</c> on PATH that records how it was called and can be
/// told to make its second round differ.
/// </summary>
public sealed class BuildBinariesScriptTests
{
    private static readonly string ScriptPath =
        Path.Combine(RepositoryFiles.Root, ".github", "scripts", "build-binaries.sh");

    /// <summary>
    /// Two identical rounds pass, and each round publishes both targets,
    /// stamped with the version, from a locked restore.
    /// </summary>
    [BashFact]
    public void IdenticalRoundsPassAndEachPublishesBothTargets()
    {
        using ScratchDirectory work = new();

        ScriptRun run = Build(work, "1.2.3", differ: null);

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("linux-x64/vault: identical across both builds", run.Stdout, StringComparison.Ordinal);
        Assert.Contains("win-x64/vault.exe: identical across both builds", run.Stdout, StringComparison.Ordinal);
        string[] calls = File.ReadAllLines(work.Combine("calls.log"));
        Assert.Equal(4, calls.Length);
        Assert.Equal(["linux-x64", "win-x64", "linux-x64", "win-x64"], calls.Select(Runtime));
        Assert.All(calls, call =>
        {
            Assert.StartsWith("publish src/Vault.Cli/Vault.Cli.csproj ", call, StringComparison.Ordinal);
            Assert.Contains("-p:Version=1.2.3", call, StringComparison.Ordinal);
            Assert.Contains("-p:RestoreLockedMode=true", call, StringComparison.Ordinal);
            Assert.Contains("-p:ContinuousIntegrationBuild=true", call, StringComparison.Ordinal);
        });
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

    private static string Runtime(string call)
    {
        string[] words = call.Split(' ');
        return words[Array.IndexOf(words, "--runtime") + 1];
    }

    /// <summary>
    /// Runs the script in <paramref name="work"/>, with a fake dotnet that
    /// writes the target's binary into <c>--output</c>; with
    /// <paramref name="differ"/>, its fourth call (the second round's win-x64)
    /// adds a byte or a file.
    /// </summary>
    private static ScriptRun Build(ScratchDirectory work, string version, string? differ)
    {
        string bin = work.Combine("fake-bin");
        Directory.CreateDirectory(bin);
        string fake = Path.Combine(bin, "dotnet");
        File.WriteAllBytes(fake, Encoding.ASCII.GetBytes(
            "#!/usr/bin/env bash\n"
            + "set -eu\n"
            + "echo \"$*\" >> calls.log\n"
            + "n=$(wc -l < calls.log)\n"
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
