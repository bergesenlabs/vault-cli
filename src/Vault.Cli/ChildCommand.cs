using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Vault.Cli;

/// <summary>
/// The executable <c>vault run</c> starts: <see cref="Path"/> is what is
/// started, so the child sees the name it was invoked by, and
/// <see cref="Canonical"/> is that file with every symbolic link and
/// <c>..</c> resolved, for deciding what it really is.
/// </summary>
internal sealed record ResolvedCommand(string Path, string Canonical);

/// <summary>
/// Resolves the command <c>vault run</c> was given to one file, the way the
/// caller's shell would, before anything is resolved from Vault, so a command
/// that cannot start never costs a disclosure (114).
/// </summary>
/// <remarks>
/// <para>
/// The CLI resolves the command itself and starts the file it found, so the
/// interactive-shell check and the start agree on one file. On POSIX that is
/// <c>execvp</c>'s rule: a name with a <c>/</c> is a path, and any other name
/// is looked up in each <c>PATH</c> entry in turn, an empty entry being the
/// working directory, skipping files that are not executable.
/// </para>
/// <para>
/// On Windows a name with a directory part is a path, and any other name is
/// looked up in each <c>PATH</c> entry, trying it as given and then with each
/// <c>PATHEXT</c> extension, as PowerShell and <c>cmd</c> do. The working
/// directory is not searched unless <c>PATH</c> names it, as in PowerShell,
/// so a file planted in the directory a script runs from cannot stand in for
/// <c>python</c>. Only an <c>.exe</c> or <c>.com</c> file is started. A
/// <c>.bat</c> or <c>.cmd</c> file is refused, because Windows starts one
/// through <c>cmd.exe</c>, which reads its arguments by different quoting
/// rules from the ones every argument is written in, so an argument could be
/// read as more commands; <c>cmd /c</c> runs one where that is meant. Any
/// other <c>PATHEXT</c> match, such as a <c>.vbs</c> or a <c>.py</c> file, is
/// refused as well when it is the first match, rather than passed over for a
/// program in a later folder, because the first match is what PowerShell
/// would run. An executable's canonical name has its 8.3 short names
/// expanded, so <c>POWERS~1</c> is seen as <c>powershell</c>.
/// </para>
/// </remarks>
internal static partial class ChildCommand
{
    private const string LibC = "libc";

    private const string DefaultPosixPath = "/usr/local/bin:/usr/bin:/bin";

    private const string DefaultPathExt = ".COM;.EXE;.BAT;.CMD";

    private static readonly string[] WindowsExecutables = [".exe", ".com"];

    private static readonly string[] WindowsBatchFiles = [".bat", ".cmd"];

    public static ResolvedCommand Resolve(
        string command,
        Func<string, string?> environment,
        string workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(environment);
        if (OperatingSystem.IsWindows())
        {
            return ResolveWindows(command, environment("PATH"), environment("PATHEXT"), workingDirectory);
        }

        return ResolvePosix(command, environment("PATH"), workingDirectory);
    }

    [UnsupportedOSPlatform("windows")]
    public static ResolvedCommand ResolvePosix(string command, string? path, string workingDirectory)
    {
        ArgumentException.ThrowIfNullOrEmpty(command);
        if (command.Contains('/', StringComparison.Ordinal))
        {
            string candidate = System.IO.Path.IsPathRooted(command)
                ? command
                : System.IO.Path.Join(workingDirectory, command);
            return PosixCandidate(candidate) switch
            {
                (Candidate.Executable, string canonical) => new ResolvedCommand(candidate, canonical),
                (Candidate.NotExecutable, _) => throw NotExecutable(),
                _ => throw new CliFailure(CliExitCode.ChildNotStarted, "the command was not found"),
            };
        }

        bool sawNotExecutable = false;
        foreach (string entry in (path ?? DefaultPosixPath).Split(':'))
        {
            // Joined, not cleaned: realpath resolves the entry's own links
            // and .. against the directories as they are, as execvp does.
            string directory = entry.Length == 0
                ? workingDirectory
                : System.IO.Path.IsPathRooted(entry) ? entry : System.IO.Path.Join(workingDirectory, entry);
            string candidate = System.IO.Path.Join(directory, command);
            switch (PosixCandidate(candidate))
            {
                case (Candidate.Executable, string canonical):
                    return new ResolvedCommand(candidate, canonical);
                case (Candidate.NotExecutable, _):
                    sawNotExecutable = true;
                    break;
            }
        }

        throw sawNotExecutable
            ? NotExecutable()
            : new CliFailure(CliExitCode.ChildNotStarted, "the command was not found on PATH");
    }

    public static ResolvedCommand ResolveWindows(
        string command,
        string? path,
        string? pathExt,
        string workingDirectory)
    {
        ArgumentException.ThrowIfNullOrEmpty(command);
        string[] extensions = [.. (pathExt ?? DefaultPathExt)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(extension => extension.Length > 1 && extension[0] == '.')];
        bool hasDirectory = command.IndexOfAny(['\\', '/', ':']) >= 0;
        IEnumerable<string> bases = hasDirectory
            ? [System.IO.Path.GetFullPath(command, workingDirectory)]
            : WindowsPathEntries(path, workingDirectory).Select(directory => System.IO.Path.Join(directory, command));

        string? notExecutable = null;
        foreach (string basePath in bases)
        {
            if (WindowsMatch(basePath, extensions) is string match)
            {
                string extension = System.IO.Path.GetExtension(match);
                if (WindowsExecutables.Contains(extension, StringComparer.OrdinalIgnoreCase))
                {
                    // The long name, so an 8.3 spelling such as POWERS~1
                    // cannot hide a shell's name from the shell rule.
                    return new ResolvedCommand(match, LongPath(LinkTarget(match)));
                }

                if (WindowsBatchFiles.Contains(extension, StringComparer.OrdinalIgnoreCase))
                {
                    throw new CliFailure(
                        CliExitCode.ChildNotStarted,
                        "the command is a batch file, which Windows starts through cmd.exe with quoting rules of its"
                            + " own, so an argument could be read as another command; start it with cmd /c where"
                            + " that is meant");
                }

                // The first match decides, as in PowerShell: a script a later
                // folder's program would have run is not passed over.
                throw new CliFailure(
                    CliExitCode.ChildNotStarted,
                    $"the command is a {extension.ToLowerInvariant()} file, which Windows opens with the program its"
                        + " type is associated with rather than starting it; vault run starts only an .exe or a .com"
                        + " file, so name the program that runs it");
            }

            if (notExecutable is null && File.Exists(basePath))
            {
                notExecutable = basePath;
            }
        }

        if (notExecutable is not null)
        {
            throw new CliFailure(
                CliExitCode.ChildNotStarted,
                "the command is not a program Windows can start: only an .exe or a .com file is started");
        }

        throw new CliFailure(
            CliExitCode.ChildNotStarted,
            hasDirectory ? "the command was not found" : "the command was not found on PATH");
    }

    /// <summary>
    /// The first file a base path names as Windows shells look for it: as
    /// given when its extension is one of <c>PATHEXT</c>, and then with each
    /// <c>PATHEXT</c> extension in order. A file with any other extension is
    /// not a match, so the search goes on to the next directory.
    /// </summary>
    private static string? WindowsMatch(string basePath, string[] extensions)
    {
        string given = System.IO.Path.GetExtension(basePath);
        if (given.Length > 0
            && extensions.Contains(given, StringComparer.OrdinalIgnoreCase)
            && File.Exists(basePath))
        {
            return basePath;
        }

        foreach (string extension in extensions)
        {
            if (File.Exists(basePath + extension))
            {
                return basePath + extension;
            }
        }

        return null;
    }

    private static IEnumerable<string> WindowsPathEntries(string? path, string workingDirectory)
    {
        foreach (string entry in (path ?? string.Empty).Split(';'))
        {
            string directory = entry.Trim().Trim('"');
            if (directory.Length > 0)
            {
                yield return System.IO.Path.GetFullPath(directory, workingDirectory);
            }
        }
    }

    /// <summary>
    /// A Windows path with every 8.3 short name expanded to its long name,
    /// or the path as given where it has none, or off Windows.
    /// </summary>
    private static string LongPath(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return path;
        }

        char[] buffer = new char[512];
        uint length = GetLongPathName(path, buffer, (uint)buffer.Length);
        if (length > buffer.Length)
        {
            buffer = new char[length];
            length = GetLongPathName(path, buffer, (uint)buffer.Length);
        }

        return length == 0 || length > buffer.Length ? path : new string(buffer, 0, (int)length);
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetLongPathNameW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetLongPathName(string shortPath, [Out] char[] longPath, uint length);

    /// <summary>
    /// The file a path names once every link is followed. A reparse point
    /// .NET cannot follow, such as an app execution alias, is its own target.
    /// </summary>
    private static string LinkTarget(string path)
    {
        try
        {
            return File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
        }
        catch (IOException)
        {
            return path;
        }
        catch (UnauthorizedAccessException)
        {
            return path;
        }
    }

    private static CliFailure NotExecutable()
    {
        return new CliFailure(CliExitCode.ChildNotStarted, "the command is not an executable file");
    }

    /// <summary>
    /// What a POSIX path names, decided on the file the kernel would reach:
    /// <c>realpath</c> resolves every link and every <c>..</c> against the
    /// directories as they are, which a lexical clean-up would not.
    /// </summary>
    [UnsupportedOSPlatform("windows")]
    private static (Candidate Kind, string? Canonical) PosixCandidate(string path)
    {
        if (RealPath(path) is not string canonical)
        {
            return (Candidate.Missing, null);
        }

        if (!File.Exists(canonical))
        {
            return (Directory.Exists(canonical) ? Candidate.NotExecutable : Candidate.Missing, null);
        }

        // access(2) asks the kernel whether this process may execute the
        // file, which owner, group, and mode bits alone do not settle: a
        // noexec mount, or another user's file with only its owner's bit.
        const int executeOk = 1;
        return Access(canonical, executeOk) == 0
            ? (Candidate.Executable, canonical)
            : (Candidate.NotExecutable, null);
    }

    [LibraryImport(LibC, EntryPoint = "access", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Access(string path, int mode);

    [UnsupportedOSPlatform("windows")]
    internal static string? RealPath(string path)
    {
        nint resolved = RealPathNative(path, 0);
        if (resolved == 0)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUTF8(resolved);
        }
        finally
        {
            Free(resolved);
        }
    }

    [LibraryImport(LibC, EntryPoint = "realpath", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint RealPathNative(string path, nint resolved);

    [LibraryImport(LibC, EntryPoint = "free")]
    private static partial void Free(nint pointer);

    private enum Candidate
    {
        Missing,
        NotExecutable,
        Executable,
    }
}
