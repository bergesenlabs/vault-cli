using System.Diagnostics;

namespace Vault.Cli.Tests;

/// <summary>
/// Runs <c>.github/scripts/release.py</c>, the release workflow's guards, as
/// the workflow runs it: a python3 process with the arguments and environment
/// a step gives it.
/// </summary>
internal static class ReleaseScript
{
    private static readonly TimeSpan ProcessLimit = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The interpreter, or <see langword="null"/> where none is installed.
    /// The release runs on Linux, where python3 is required; on Windows the
    /// tests run when a python is on PATH and are skipped otherwise.
    /// </summary>
    public static string? Python { get; } = Locate();

    public static string ScriptPath { get; } =
        Path.Combine(RepositoryFiles.Root, ".github", "scripts", "release.py");

    public static ScriptRun Run(
        string workingDirectory,
        IReadOnlyDictionary<string, string?> environment,
        params string[] arguments)
    {
        string python = Python ?? throw new InvalidOperationException("python3 is required for the release script tests.");
        ProcessStartInfo start = new(python)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add("-I");
        start.ArgumentList.Add(ScriptPath);
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        // Nothing from the test host's own GitHub or git configuration may
        // decide the outcome.
        foreach (string name in new[] { "GITHUB_API_URL", "GITHUB_REPOSITORY", "GITHUB_TOKEN" })
        {
            start.Environment.Remove(name);
        }

        foreach ((string name, string? value) in environment)
        {
            if (value is null)
            {
                start.Environment.Remove(name);
            }
            else
            {
                start.Environment[name] = value;
            }
        }

        using Process process = Process.Start(start)!;
        process.StandardInput.Close();
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(ProcessLimit))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"release.py {string.Join(' ', arguments)} did not finish.");
        }

        return new ScriptRun(process.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
    }

    private static string? Locate()
    {
        string[] names = OperatingSystem.IsWindows() ? ["python.exe", "python3.exe"] : ["python3"];
        foreach (string directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            // The Microsoft Store's python.exe is a stub that opens the store.
            if (directory.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (string name in names)
            {
                string candidate = Path.Combine(directory, name);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }
}

/// <summary>What one run of the release script produced.</summary>
internal sealed record ScriptRun(int ExitCode, string Stdout, string Stderr);

/// <summary>
/// A fact that needs python3. On Linux, where the release runs, it always
/// runs, so a runner without python3 fails it rather than skipping. On
/// Windows it is skipped when no python is on PATH.
/// </summary>
internal sealed class ReleaseScriptFactAttribute : FactAttribute
{
    public ReleaseScriptFactAttribute()
    {
        if (!OperatingSystem.IsLinux() && ReleaseScript.Python is null)
        {
            Skip = "No python on PATH; the release script runs on Linux, where CI runs this.";
        }
    }
}

/// <summary>A temporary directory removed when disposed.</summary>
internal sealed class ScratchDirectory : IDisposable
{
    public ScratchDirectory()
    {
        Path = Directory.CreateTempSubdirectory("vault-cli-release-").FullName;
    }

    public string Path { get; }

    public string Combine(params string[] parts)
    {
        return System.IO.Path.Combine([Path, .. parts]);
    }

    public string Write(string relative, byte[] content)
    {
        string path = Combine(relative.Split('/'));
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        return path;
    }

    public void Dispose()
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(Path, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
            // A temporary directory left behind is not a test failure.
        }
        catch (UnauthorizedAccessException)
        {
            // As above.
        }
    }
}
