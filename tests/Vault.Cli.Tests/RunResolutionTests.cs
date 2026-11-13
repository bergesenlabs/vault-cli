using System.Runtime.Versioning;

namespace Vault.Cli.Tests;

/// <summary>
/// How <c>vault run</c> finds the file it starts, and the interactive-shell
/// refusal decided on that file rather than on the word typed.
/// </summary>
public sealed class RunResolutionTests
{
    private static readonly string[] Secret = ["--secret", "DB_PASSWORD=" + RunHarness.Reference()];

    /// <summary>
    /// <c>bash</c> with nothing to run is refused however it is named: by an
    /// absolute path, a relative one, a symbolic link called
    /// <c>notashell</c>, a path through <c>..</c>, and a path through
    /// <c>..</c> whose directory is itself a link, which only resolving
    /// against the file system, not cleaning the text, gets right.
    /// </summary>
    [LinuxFact]
    [UnsupportedOSPlatform("windows")]
    public async Task BashWithNothingToRunIsRefusedHoweverItIsNamed()
    {
        using RunHarness harness = new();
        string bash = ChildCommand.ResolvePosix("bash", System.Environment.GetEnvironmentVariable("PATH"), "/").Canonical;
        string work = Path.Combine(harness.Folder, "work");
        string real = Path.Combine(harness.Folder, "real", "sub");
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(real);
        File.CreateSymbolicLink(Path.Combine(work, "notashell"), bash);
        File.CreateSymbolicLink(Path.Combine(harness.Folder, "real", "notabash"), bash);
        Directory.CreateSymbolicLink(Path.Combine(work, "link"), real);
        string relative = Path.GetRelativePath(work, bash);
        StubHandler stub = RunHarness.Serving();

        foreach (string command in new[]
        {
            bash,
            relative,
            "./notashell",
            Path.Combine(work, "notashell"),
            Path.Combine(work, "..", "work", "notashell"),
            "link/../notabash",
        })
        {
            RunOutcome run = await harness.RunAsync(stub, Secret, [command], workingDirectory: work);

            Assert.True(run.ExitCode == 113, $"{command}: exited {run.ExitCode}. {run.Stderr}");
            Assert.Equal(
                "vault: the command is the shell bash in a form vault run does not allow, which could read"
                    + " commands from a terminal or stdin and hold the values for every one; give it -c and a"
                    + " command, or a script file, as docs/cli.md lists under \"Interactive shells\", or pass"
                    + " --allow-interactive-shell\n",
                run.Stderr);
        }

        Assert.Empty(stub.Requests);
    }

    [LinuxFact]
    public async Task BashGivenSomethingToRunRuns()
    {
        using RunHarness harness = new();
        string script = Path.Combine(harness.Folder, "script.sh");
        await File.WriteAllTextAsync(script, "exit 3\n");

        RunOutcome command = await harness.RunAsync(RunHarness.Serving(), Secret, ["bash", "-c", "exit 0"]);
        RunOutcome file = await harness.RunAsync(RunHarness.Serving(), Secret, ["bash", script]);
        RunOutcome allowed = await harness.RunAsync(
            RunHarness.Serving(),
            ["--allow-interactive-shell", .. Secret],
            ["bash", "-i", "-c", "exit 7"]);
        RunOutcome refused = await harness.RunAsync(RunHarness.Serving(), Secret, ["bash", "-i", "-c", "exit 7"]);

        Assert.Equal(0, command.ExitCode);
        Assert.Equal(3, file.ExitCode);
        Assert.Equal(7, allowed.ExitCode);
        Assert.Equal(113, refused.ExitCode);
    }

    /// <summary>
    /// The Windows shells: <c>cmd</c> and <c>powershell</c> with nothing to
    /// run are refused, and each runs given a command.
    /// </summary>
    [WindowsFact]
    public async Task TheWindowsShellsAreRefusedWithNothingToRun()
    {
        using RunHarness harness = new();
        StubHandler stub = RunHarness.Serving();

        RunOutcome cmd = await harness.RunAsync(stub, Secret, ["cmd"]);
        RunOutcome cmdStays = await harness.RunAsync(stub, Secret, ["cmd.exe", "/k", "echo"]);
        RunOutcome powershell = await harness.RunAsync(stub, Secret, ["powershell", "-NoProfile"]);
        Assert.Empty(stub.Requests);

        RunOutcome cmdRuns = await harness.RunAsync(stub, Secret, ["cmd", "/c", "exit 3"]);
        RunOutcome powershellRuns = await harness.RunAsync(
            stub,
            Secret,
            ["powershell", "-NoProfile", "-Command", "exit $env:DB_PASSWORD.Length"]);

        Assert.Equal(113, cmd.ExitCode);
        Assert.Contains("the shell cmd in a form vault run does not allow", cmd.Stderr, StringComparison.Ordinal);
        Assert.Equal(113, cmdStays.ExitCode);
        Assert.Equal(113, powershell.ExitCode);
        Assert.Contains("the shell powershell in a form vault run does not allow", powershell.Stderr, StringComparison.Ordinal);
        Assert.Equal(3, cmdRuns.ExitCode);
        Assert.Equal(RunHarness.Value.Length, powershellRuns.ExitCode);
    }

    /// <summary>
    /// With the machine's own upper-case <c>PATHEXT</c>, a bare name finds
    /// its <c>.exe</c>.
    /// </summary>
    [WindowsFact]
    public void TheUpperCasePathextFindsAnExe()
    {
        using RunHarness harness = new();
        string directory = Folder(harness, "bin");
        Touch(directory, "tool.exe");

        ResolvedCommand resolved = Resolve("tool", directory, Folder(harness, "work"), ".COM;.EXE;.BAT;.CMD");

        Assert.Equal(Path.Combine(directory, "tool.exe"), resolved.Path, ignoreCase: true);
    }

    [WindowsFact]
    public async Task ABatchFileIsRefusedOnWindows()
    {
        using RunHarness harness = new();
        string batch = Path.Combine(harness.Folder, "deploy.cmd");
        await File.WriteAllTextAsync(batch, "@exit 0\r\n");
        StubHandler stub = RunHarness.Serving();

        RunOutcome run = await harness.RunAsync(stub, Secret, [batch]);
        RunOutcome onPath = await harness.RunAsync(stub, Secret, ["deploy"], OnPath(harness.Folder));

        Assert.Equal(114, run.ExitCode);
        Assert.StartsWith("vault: the command is a batch file", run.Stderr, StringComparison.Ordinal);
        Assert.Equal(114, onPath.ExitCode);
        Assert.Empty(stub.Requests);
    }

    /// <summary>
    /// The Windows search: a bare name tries each <c>PATHEXT</c> extension in
    /// each <c>PATH</c> directory, passes over a file whose extension is not
    /// in <c>PATHEXT</c>, refuses a first match that is not an <c>.exe</c> or
    /// a <c>.com</c> rather than looking further, and never searches the
    /// working directory on its own. These touch only the file system, so they run on every platform,
    /// with lower-case extensions so a case-sensitive file system finds the
    /// same files.
    /// </summary>
    [Fact]
    public void WindowsFindsAProgramByPathAndPathext()
    {
        using RunHarness harness = new();
        string first = Folder(harness, "first");
        string second = Folder(harness, "second");
        string work = Folder(harness, "work");
        Touch(first, "tool");
        Touch(first, "tool.py");
        Touch(second, "tool.exe");
        Touch(second, "tool.com");
        Touch(work, "planted.exe");
        Touch(second, "deploy.cmd");
        Touch(first, "only.py");
        string path = $"{first};\"{second}\";;";

        Assert.Equal(Path.Combine(second, "tool.com"), Resolve("tool", path, work).Path);
        Assert.Equal(Path.Combine(second, "tool.exe"), Resolve("tool", path, work, ".exe;.com").Path);
        Assert.Equal(Path.Combine(second, "tool.exe"), Resolve("tool.exe", path, work).Path);
        Assert.Equal(Path.Combine(second, "tool.exe"), Resolve(Path.Combine(second, "tool"), null, work, ".exe").Path);
        Assert.Equal(Path.Combine(work, "planted.exe"), Resolve(Path.Combine(work, "planted"), path, work).Path);

        Assert.Equal("the command was not found on PATH", Refused("planted", path, work));
        Assert.Equal("the command was not found on PATH", Refused("tool", null, work));
        Assert.Equal("the command was not found", Refused(Path.Combine(work, "absent"), path, work));
        Assert.Equal(
            "the command is not a program Windows can start: only an .exe or a .com file is started",
            Refused("only.py", path, work));
        Assert.Equal(
            "the command is not a program Windows can start: only an .exe or a .com file is started",
            Refused(Path.Combine(first, "tool"), path, work, ".txt"));
        Assert.StartsWith("the command is a batch file", Refused("deploy", path, work), StringComparison.Ordinal);
        Assert.StartsWith("the command is a batch file", Refused("deploy.cmd", path, work), StringComparison.Ordinal);

        // The first PATHEXT match decides, as in PowerShell: a .py the
        // machine's PATHEXT lists is refused, not passed over for the .com
        // and .exe in the next folder.
        Assert.StartsWith(
            "the command is a .py file, which Windows opens with the program its type is associated with",
            Refused("tool", path, work, ".py;.com;.exe;.bat;.cmd"),
            StringComparison.Ordinal);
        Assert.StartsWith("the command is a .py file", Refused("only", path, work, ".com;.exe;.py"), StringComparison.Ordinal);
    }

    /// <summary>
    /// The POSIX search: an empty <c>PATH</c> entry is the working directory,
    /// a file without execute permission and a directory are passed over for
    /// a later program, and a missing <c>PATH</c> falls back to the system's.
    /// </summary>
    [LinuxFact]
    [UnsupportedOSPlatform("windows")]
    public void PosixFindsAnExecutableByPath()
    {
        using RunHarness harness = new();
        string first = Folder(harness, "first");
        string second = Folder(harness, "second");
        string work = Folder(harness, "work");
        Touch(first, "tool");
        Directory.CreateDirectory(Path.Combine(first, "dir-tool"));
        Executable(Touch(second, "tool"));
        Executable(Touch(second, "dir-tool"));
        Executable(Touch(work, "here"));

        Assert.Equal(Path.Combine(second, "tool"), ChildCommand.ResolvePosix("tool", $"{first}:{second}", work).Path);
        Assert.Equal(Path.Combine(second, "dir-tool"), ChildCommand.ResolvePosix("dir-tool", $"{first}:{second}", work).Path);
        Assert.Equal(Path.Combine(work, "here"), ChildCommand.ResolvePosix("here", $"{first}::{second}", work).Path);

        // A PATH entry through a linked directory and .. is resolved on disk,
        // as execvp resolves it, not by cleaning the text.
        string real = Folder(harness, Path.Combine("real", "sub"));
        Executable(Touch(Folder(harness, Path.Combine("real", "bin")), "linked-tool"));
        Directory.CreateSymbolicLink(Path.Combine(work, "link"), real);
        Assert.Equal(
            Path.Combine(harness.Folder, "real", "bin", "linked-tool"),
            ChildCommand.ResolvePosix("linked-tool", Path.Combine(work, "link", "..", "bin"), work).Canonical);
        Assert.Equal(
            Path.Combine(harness.Folder, "real", "bin", "linked-tool"),
            ChildCommand.ResolvePosix("linked-tool", Path.Combine("link", "..", "bin"), work).Canonical);

        // An execute bit for the group alone does not let the file's owner
        // run it, which mode bits read as "some x bit" would miss.
        string groupOnly = Touch(first, "group-tool");
        File.SetUnixFileMode(groupOnly, UnixFileMode.UserRead | UnixFileMode.GroupExecute);
        Executable(Touch(second, "group-tool"));
        if (System.Environment.UserName != "root")
        {
            Assert.Equal(Path.Combine(second, "group-tool"), ChildCommand.ResolvePosix("group-tool", $"{first}:{second}", work).Path);
        }
        Assert.True(File.Exists(ChildCommand.ResolvePosix("sh", null, work).Path), "No sh on the default PATH.");

        CliFailure notExecutable = Assert.Throws<CliFailure>(() => ChildCommand.ResolvePosix("tool", first, work));
        CliFailure directory = Assert.Throws<CliFailure>(() => ChildCommand.ResolvePosix(first, null, work));
        CliFailure missing = Assert.Throws<CliFailure>(() => ChildCommand.ResolvePosix("here", first, work));
        Assert.Equal("the command is not an executable file", notExecutable.Message);
        Assert.Equal("the command is not an executable file", directory.Message);
        Assert.Equal("the command was not found on PATH", missing.Message);
        Assert.All([notExecutable, directory, missing], failure => Assert.Equal(CliExitCode.ChildNotStarted, failure.Code));
    }

    private static ResolvedCommand Resolve(string command, string? path, string work, string pathExt = ".com;.exe;.bat;.cmd")
    {
        return ChildCommand.ResolveWindows(command, path, pathExt, work);
    }

    private static string Refused(string command, string? path, string work, string pathExt = ".com;.exe;.bat;.cmd")
    {
        CliFailure failure = Assert.Throws<CliFailure>(() => Resolve(command, path, work, pathExt));
        Assert.Equal(CliExitCode.ChildNotStarted, failure.Code);
        return failure.Message;
    }

    private static string Folder(RunHarness harness, string name)
    {
        return Directory.CreateDirectory(Path.Combine(harness.Folder, name)).FullName;
    }

    private static string Touch(string directory, string name)
    {
        string path = Path.Combine(directory, name);
        File.WriteAllBytes(path, []);
        return path;
    }

    /// <summary>
    /// A shell given a script that leads to stdin or a terminal reads its
    /// commands from there, so <c>bash /dev/stdin</c> and the like exit 113
    /// before any request, as does a script that does not exist; a real
    /// script still runs.
    /// </summary>
    [LinuxFact]
    public async Task AScriptThatIsStdinOrMissingIsRefusedBeforeAnyRequest()
    {
        using RunHarness harness = new();
        StubHandler stub = RunHarness.Serving();

        foreach (string[] command in new[]
        {
            new[] { "bash", "/dev/stdin" },
            ["sh", "/dev/stdin"],
            ["bash", "-e", "--", "/dev/fd/0"],
            ["bash", "/proc/self/fd/0"],
            ["bash", Path.Combine(harness.Folder, "missing.sh")],
        })
        {
            RunOutcome run = await harness.RunAsync(stub, Secret, command);
            Assert.True(run.ExitCode == 113, $"{string.Join(' ', command)}: exited {run.ExitCode}. {run.Stderr}");
        }

        Assert.Empty(stub.Requests);
        string script = Path.Combine(harness.Folder, "script.sh");
        await File.WriteAllTextAsync(script, "exit 4\n");
        Assert.Equal(4, (await harness.RunAsync(RunHarness.Serving(), Secret, ["bash", script])).ExitCode);
        Assert.Equal(
            113,
            (await harness.RunAsync(RunHarness.Serving(), Secret, ["bash", "missing.sh"], workingDirectory: harness.Folder)).ExitCode);
    }

    /// <summary>
    /// The script check on Linux: a regular file with content, by any path
    /// or link, qualifies; stdin, a descriptor, a terminal, a FIFO, a
    /// directory, an empty file, a missing one, and a link to any of them do
    /// not.
    /// </summary>
    [LinuxFact]
    public async Task OnLinuxAScriptIsANonEmptyFileOutsideTheDeviceTrees()
    {
        using RunHarness harness = new();
        string work = harness.Folder;
        string script = Path.Combine(work, "script.sh");
        await File.WriteAllTextAsync(script, "exit 0\n");
        await File.WriteAllTextAsync(Path.Combine(work, "empty.sh"), string.Empty);
        Directory.CreateDirectory(Path.Combine(work, "dir"));
        File.CreateSymbolicLink(Path.Combine(work, "link.sh"), script);
        File.CreateSymbolicLink(Path.Combine(work, "stdin.sh"), "/dev/stdin");
        using (System.Diagnostics.Process mkfifo = System.Diagnostics.Process.Start("mkfifo", [Path.Combine(work, "fifo")])!)
        {
            await mkfifo.WaitForExitAsync();
            Assert.Equal(0, mkfifo.ExitCode);
        }

        foreach (string allowed in new[] { script, "script.sh", "./script.sh", "dir/../script.sh", "link.sh" })
        {
            Assert.True(InteractiveShell.IsScriptFile(allowed, work), allowed);
        }

        foreach (string refused in new[]
        {
            "/dev/stdin", "/dev/fd/0", "/proc/self/fd/0", "/dev/tty", "/dev/null", "/dev/zero",
            "fifo", "dir", "empty.sh", "missing.sh", "stdin.sh", "/proc/self/status",
        })
        {
            Assert.False(InteractiveShell.IsScriptFile(refused, work), refused);
        }
    }

    /// <summary>
    /// The script check on Windows: a file with content qualifies; a device
    /// name in any spelling, a directory, an empty file, and a missing one
    /// do not, and <c>powershell -File CON</c> exits 113 before any request.
    /// </summary>
    [WindowsFact]
    public async Task OnWindowsAScriptIsANonEmptyFileThatIsNoDevice()
    {
        using RunHarness harness = new();
        string work = harness.Folder;
        string script = Path.Combine(work, "script.ps1");
        await File.WriteAllTextAsync(script, "exit 0\n");
        await File.WriteAllTextAsync(Path.Combine(work, "empty.ps1"), string.Empty);
        Directory.CreateDirectory(Path.Combine(work, "dir"));

        foreach (string allowed in new[] { script, "script.ps1", @".\script.ps1", @"dir\..\script.ps1" })
        {
            Assert.True(InteractiveShell.IsScriptFile(allowed, work), allowed);
        }

        foreach (string refused in new[]
        {
            "CON", "NUL", "nul.ps1", "CONIN$", @"\\.\CON", "COM1", @"dir\NUL", "dir", "empty.ps1", "missing.ps1",
        })
        {
            Assert.False(InteractiveShell.IsScriptFile(refused, work), refused);
        }

        StubHandler stub = RunHarness.Serving();
        RunOutcome run = await harness.RunAsync(stub, Secret, ["powershell", "-NoProfile", "-File", "CON"]);
        Assert.Equal(113, run.ExitCode);
        Assert.Empty(stub.Requests);
    }

    /// <summary>
    /// Git Bash, MSYS2, and Cygwin store a symbolic link or a FIFO as a file
    /// Windows reads as ordinary: a small file with the System attribute
    /// holding a <c>!&lt;symlink&gt;</c> cookie, or a <c>.lnk</c> shell link.
    /// Their shells follow it to <c>/dev/tty</c> or a FIFO, so none is a
    /// script. These are made directly, so the test needs no Git Bash.
    /// </summary>
    [WindowsFact]
    public async Task OnWindowsALinkThePosixLayerFollowsIsNoScript()
    {
        using RunHarness harness = new();
        string work = harness.Folder;
        await File.WriteAllTextAsync(Path.Combine(work, "script.sh"), "exit 0\n");
        byte[] utf16Target = System.Text.Encoding.Unicode.GetBytes("/dev/tty\0");
        await File.WriteAllBytesAsync(Path.Combine(work, "system.sh"), [.. "!<symlink>"u8, 0xFF, 0xFE, .. utf16Target]);
        File.SetAttributes(Path.Combine(work, "system.sh"), FileAttributes.System);
        await File.WriteAllTextAsync(Path.Combine(work, "marked.sh"), "exit 0\n");
        File.SetAttributes(Path.Combine(work, "marked.sh"), FileAttributes.System);
        await File.WriteAllBytesAsync(Path.Combine(work, "cookie.sh"), [.. "!<symlink>/dev/tty"u8, 0]);
        await File.WriteAllBytesAsync(Path.Combine(work, "utf16.sh"), [0xFF, 0xFE, .. System.Text.Encoding.Unicode.GetBytes("!<symlink>/dev/tty")]);
        await File.WriteAllBytesAsync(Path.Combine(work, "header.sh"), [0x4C, 0x00, 0x00, 0x00, 0x01, 0x14, 0x02, 0x00]);
        await File.WriteAllTextAsync(Path.Combine(work, "t.sh.lnk"), "exit 0\n");

        try
        {
            Assert.True(InteractiveShell.IsScriptFile("script.sh", work));
            foreach (string refused in new[] { "system.sh", "marked.sh", "cookie.sh", "utf16.sh", "header.sh", "t.sh.lnk", "t.sh" })
            {
                Assert.False(InteractiveShell.IsScriptFile(refused, work), refused);
            }
        }
        finally
        {
            File.SetAttributes(Path.Combine(work, "system.sh"), FileAttributes.Normal);
            File.SetAttributes(Path.Combine(work, "marked.sh"), FileAttributes.Normal);
        }
    }

    /// <summary>
    /// The same links made by Git Bash itself: <c>ln -s /dev/tty</c> by
    /// default and with <c>MSYS=winsymlinks:lnk</c>, and <c>mkfifo</c>. None
    /// is a script, under the name a user would type or the file on disk.
    /// Skipped where Git for Windows is not installed.
    /// </summary>
    [GitBashFact]
    public async Task OnWindowsLinksGitBashMakesAreNoScript()
    {
        using RunHarness harness = new();
        string work = harness.Folder;
        try
        {
            await GitBash.RunAsync(work, null, "ln", "-s", "/dev/tty", "t.sh");
            await GitBash.RunAsync(work, "winsymlinks:lnk", "ln", "-s", "/dev/tty", "u.sh");
            await GitBash.RunAsync(work, null, "mkfifo", "f.sh");

            string[] names = ["t.sh", "t.sh.lnk", "u.sh", "u.sh.lnk", "f.sh", "f.sh.lnk"];
            Assert.True(
                names.Count(name => Path.Exists(Path.Combine(work, name))) >= 3,
                "Git Bash made fewer files than expected: " + string.Join(", ", Directory.GetFileSystemEntries(work).Select(Path.GetFileName)));
            foreach (string name in names)
            {
                Assert.False(InteractiveShell.IsScriptFile(name, work), name);
            }
        }
        finally
        {
            // Git Bash marks its link files read-only or system, which the
            // harness could not delete.
            foreach (string file in Directory.GetFiles(work))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
        }
    }

    /// <summary>
    /// A shell found on <c>PATH</c> by its 8.3 short name is still seen by
    /// its long one, so <c>POWERS~1 -NoExit</c> is refused as
    /// <c>powershell -NoExit</c> is. Skipped where the volume makes no short
    /// names.
    /// </summary>
    [ShortNameFact]
    public async Task OnWindowsAShortNameOnPathIsSeenByItsLongName()
    {
        using RunHarness harness = new();
        string bin = Folder(harness, "bin");
        string shell = Path.Combine(bin, "powershell.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "where.exe"), shell);
        string shortName = Path.GetFileNameWithoutExtension(WindowsShortNames.Of(shell));
        Assert.False(string.Equals("powershell", shortName, StringComparison.OrdinalIgnoreCase), "No short name: " + shortName);

        Assert.Equal("powershell", InteractiveShell.Name(Resolve(shortName, bin, harness.Folder).Canonical, windows: true));
        StubHandler stub = RunHarness.Serving();
        RunOutcome run = await harness.RunAsync(stub, Secret, [shortName, "-NoExit"], OnPath(bin));
        Assert.True(run.ExitCode == 113, $"{shortName}: exited {run.ExitCode}. {run.Stderr}");
        Assert.Empty(stub.Requests);
    }

    private static void Executable(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static Dictionary<string, string?> OnPath(string directory)
    {
        return new Dictionary<string, string?>(StringComparer.Ordinal) { ["PATH"] = directory };
    }
}
