using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Vault.Cli.Tests;

/// <summary>
/// A fact that needs Git for Windows' POSIX tools, <c>ln</c> and
/// <c>mkfifo</c>, and is reported as skipped where they are not installed.
/// </summary>
internal sealed class GitBashFactAttribute : FactAttribute
{
    public GitBashFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Git Bash links are Windows behaviour; CI runs this on its Windows job.";
        }
        else if (!File.Exists(GitBash.Tool("ln")) || !File.Exists(GitBash.Tool("mkfifo")))
        {
            Skip = "Git for Windows is not installed here, so there is no ln or mkfifo to make its links with.";
        }
    }
}

/// <summary>
/// A fact that needs 8.3 short names, reported as skipped on Linux and where
/// the temporary directory's volume does not make them.
/// </summary>
internal sealed class ShortNameFactAttribute : FactAttribute
{
    public ShortNameFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "8.3 short names are Windows behaviour; CI runs this on its Windows job.";
        }
        else if (!WindowsShortNames.AreMade())
        {
            Skip = "The temporary directory's volume makes no 8.3 short names.";
        }
    }
}

/// <summary>Git for Windows' POSIX tools, run as a test needs them.</summary>
internal static class GitBash
{
    public static string Tool(string name)
    {
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "usr", "bin", name + ".exe");
    }

    /// <summary>
    /// Runs a tool in <paramref name="directory"/>, with <c>MSYS</c> set to
    /// <paramref name="msys"/> or removed, and asserts it succeeded.
    /// </summary>
    public static async Task RunAsync(string directory, string? msys, string tool, params string[] arguments)
    {
        ProcessStartInfo start = new(Tool(tool))
        {
            UseShellExecute = false,
            WorkingDirectory = directory,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment.Remove("MSYS");
        if (msys is not null)
        {
            start.Environment["MSYS"] = msys;
        }

        using Process process = Process.Start(start)!;
        Task<string> error = process.StandardError.ReadToEndAsync();
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(process.ExitCode == 0, $"{tool} {string.Join(' ', arguments)} exited {process.ExitCode}: {await error}{await output}");
    }
}

/// <summary>8.3 short names, read with <c>GetShortPathNameW</c>.</summary>
internal static partial class WindowsShortNames
{
    /// <summary>The path with every component that has a short name spelt by it.</summary>
    public static string Of(string path)
    {
        char[] buffer = new char[512];
        uint length = GetShortPathName(path, buffer, (uint)buffer.Length);
        Assert.True(length > 0 && length < buffer.Length, $"GetShortPathNameW failed for {path}.");
        return new string(buffer, 0, (int)length);
    }

    /// <summary>Whether a long file name made in the temporary directory gets a short one.</summary>
    public static bool AreMade()
    {
        DirectoryInfo probe = Directory.CreateTempSubdirectory("vault-cli-short-");
        try
        {
            string file = Path.Combine(probe.FullName, "a-long-file-name-probe.txt");
            File.WriteAllBytes(file, []);
            char[] buffer = new char[512];
            uint length = GetShortPathName(file, buffer, (uint)buffer.Length);
            return length > 0
                && length < buffer.Length
                && !string.Equals(Path.GetFileName(new string(buffer, 0, (int)length)), "a-long-file-name-probe.txt", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            probe.Delete(recursive: true);
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetShortPathNameW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetShortPathName(string longPath, [Out] char[] shortPath, uint length);
}
