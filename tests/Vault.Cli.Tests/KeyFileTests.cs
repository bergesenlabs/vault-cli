using System.Diagnostics;
using System.Text;

namespace Vault.Cli.Tests;

/// <summary>
/// The three credential sources and the key-file preconditions of ADR 0015,
/// against real files on the platform's own file system, and against a
/// scripted one for the branches a test without root cannot reach: an owner
/// that is not the effective user, and a file replaced between being
/// inspected and being opened.
/// </summary>
/// <remarks>
/// Every refusal is 101 with no request sent and the handler never built, and
/// its one stderr line names neither the key nor the path, which the caller
/// typed or set and which a CI log keeps.
/// </remarks>
public sealed class KeyFileTests : IDisposable
{
    private const int OwnerOnly = 0b110_000_000;

    private const int GroupReadable = 0b110_100_000;

    private const int WorldReadable = 0b110_100_100;

    private readonly string directory = Directory.CreateTempSubdirectory("vault-cli-509-").FullName;

    private readonly string key = CliHarness.IssuedKey();

    public void Dispose()
    {
        Directory.Delete(directory, recursive: true);
    }

    public static TheoryData<string, string[]> MoreThanOneSource()
    {
        return new()
        {
            { "variable and variable file", [CliCredential.KeyVariable, CliCredential.KeyFileVariable] },
            { "variable and option", [CliCredential.KeyVariable, CliArguments.KeyFileOption] },
            { "variable file and option", [CliCredential.KeyFileVariable, CliArguments.KeyFileOption] },
            { "all three", [CliCredential.KeyVariable, CliCredential.KeyFileVariable, CliArguments.KeyFileOption] },
        };
    }

    /// <summary>
    /// Every source given is valid on its own, so the refusal can only be
    /// the rule against more than one, and no source is silently preferred.
    /// </summary>
    [Theory]
    [MemberData(nameof(MoreThanOneSource))]
    public async Task MoreThanOneSourceIsRefusedBeforeAnyRequest(string name, string[] sources)
    {
        _ = name;
        string file = WriteKeyFile("key", key + "\n");

        CliRun run = await RunRefused(Sources(sources, file), file);

        Assert.Contains("more than one credential source is set", run.Stderr, StringComparison.Ordinal);
        Assert.All(sources, source => Assert.Contains(source, run.Stderr, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(CliCredential.KeyVariable)]
    [InlineData(CliCredential.KeyFileVariable)]
    [InlineData(CliArguments.KeyFileOption)]
    public async Task ASourceSetButEmptyIsRefusedRatherThanSkipped(string source)
    {
        (Dictionary<string, string?> environment, string[] options) = Sources([source], string.Empty);

        CliRun run = await RunRefused((environment, options), null);

        Assert.Equal($"vault: {source} is set but empty\n", run.Stderr);
    }

    [Fact]
    public async Task NoSourceIsRefused()
    {
        CliRun run = await RunRefused(Sources([], string.Empty), null);

        Assert.Contains("no credential", run.Stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(CliCredential.KeyFileVariable)]
    [InlineData(CliArguments.KeyFileOption)]
    public async Task AKeyFileFromEitherSourceIsSentAsTheBearerToken(string source)
    {
        string file = WriteKeyFile("key", key);
        StubHandler stub = StubHandler.Value("v");

        CliRun run = await Run(Sources([source], file), stub);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("Bearer " + key, Assert.Single(stub.Requests).Authorization);
    }

    /// <summary>
    /// <c>echo</c> ends the file with a newline, and an editor on Windows with
    /// a carriage return as well; the ASCII whitespace around the key is
    /// trimmed. The largest file accepted is exactly the bound.
    /// </summary>
    [Theory]
    [InlineData("", "\n")]
    [InlineData("", "\r\n")]
    [InlineData(" \t", " \n\n")]
    [InlineData("", "PAD")]
    public async Task WhitespaceAroundTheKeyIsTrimmed(string before, string after)
    {
        string padding = after == "PAD" ? new string(' ', KeyFile.MaximumBytes - before.Length - key.Length) : after;
        string file = WriteKeyFile("key", before + key + padding);
        StubHandler stub = StubHandler.Value("v");

        CliRun run = await Run(Sources([CliArguments.KeyFileOption], file), stub);

        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Equal("Bearer " + key, Assert.Single(stub.Requests).Authorization);
    }

    public static TheoryData<string, string, string> RefusedContent()
    {
        string issued = CliHarness.IssuedKey();
        return new()
        {
            { "one byte past the bound", issued + new string(' ', KeyFile.MaximumBytes + 1 - issued.Length), "larger than 1024 bytes" },
            { "endless spaces", issued + new string(' ', 64 * 1024), "larger than 1024 bytes" },
            { "a second line", issued + "\n" + issued + "\n", "more than one line" },
            { "a comment line", "# deploy key\n" + issued, "more than one line" },
            { "64 characters", issued[..^1], "does not hold an agent key" },
            { "66 characters", issued + "A", "does not hold an agent key" },
            { "empty", string.Empty, "does not hold an agent key" },
            { "only whitespace", " \n\t\n", "does not hold an agent key" },
            { "outside ASCII", issued[..^1] + "é", "does not hold an agent key" },
            { "a byte-order mark", "\uFEFF" + issued, "does not hold an agent key" },
            { "assignment syntax", "VAULT_AGENT_KEY=" + issued, "does not hold an agent key" },
        };
    }

    [Theory]
    [MemberData(nameof(RefusedContent))]
    public async Task ContentThatIsNotOneKeyIsRefused(string name, string content, string expected)
    {
        _ = name;
        string file = WriteKeyFile("key", content);

        CliRun run = await RunRefused(Sources([CliArguments.KeyFileOption], file), file, content);

        Assert.Contains(expected, run.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMissingFileIsRefused()
    {
        string file = Path.Combine(directory, "absent");

        CliRun run = await RunRefused(Sources([CliCredential.KeyFileVariable], file), file);

        Assert.Contains("does not exist", run.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADirectoryIsRefused()
    {
        string file = Directory.CreateDirectory(Path.Combine(directory, "keys")).FullName;

        CliRun run = await RunRefused(Sources([CliArguments.KeyFileOption], file), file);

        Assert.Contains("is a directory, not a regular file", run.Stderr, StringComparison.Ordinal);
    }

    /// <summary>
    /// A FIFO with no writer is refused inside the timeout, so nothing on the
    /// way waited for one. That the refusal comes before any open is
    /// <see cref="ANonRegularPathIsRefusedBeforeItIsOpened"/>'s to show, and
    /// that the open would not wait either is
    /// <see cref="OpeningAFifoDoesNotWaitForAWriter"/>'s. The run starts on another thread because everything up to the
    /// key-file read is synchronous: on the calling thread a blocked open
    /// would hang the test before the timeout was ever attached to it.
    /// </summary>
    [LinuxFact]
    public async Task AFifoIsRefusedWithoutBeingOpened()
    {
        string file = Path.Combine(directory, "fifo");
        using (Process mkfifo = Process.Start("mkfifo", ["-m", "600", file]))
        {
            await mkfifo.WaitForExitAsync();
            Assert.Equal(0, mkfifo.ExitCode);
        }

        CliRun run = await Task.Run(() => RunRefused(Sources([CliArguments.KeyFileOption], file), file))
            .WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Contains("is a FIFO, not a regular file", run.Stderr, StringComparison.Ordinal);
    }

    /// <summary>
    /// Windows has no FIFO in the file system, but a named pipe opens like a
    /// file and blocks a reader as one does. It opens, reports no length, and
    /// is refused before any read. The pipe has spare instances because each
    /// existence check on the path connects to one, and with none left the
    /// open that follows meets a busy pipe and is refused as unopenable
    /// instead, which would leave the length check untested.
    /// </summary>
    [WindowsFact]
    public async Task ANamedPipeIsRefusedOnWindows()
    {
        string name = $"vault-cli-509-{Guid.NewGuid():N}";
        await using System.IO.Pipes.NamedPipeServerStream first = Pipe(name);
        await using System.IO.Pipes.NamedPipeServerStream second = Pipe(name);
        await using System.IO.Pipes.NamedPipeServerStream third = Pipe(name);
        await using System.IO.Pipes.NamedPipeServerStream fourth = Pipe(name);
        string file = $@"\\.\pipe\{name}";

        CliRun run = await Task.Run(() => RunRefused(Sources([CliArguments.KeyFileOption], file), file))
            .WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Contains("is something other than a file, not a regular file", run.Stderr, StringComparison.Ordinal);

        static System.IO.Pipes.NamedPipeServerStream Pipe(string name)
        {
            return new(
                name,
                System.IO.Pipes.PipeDirection.InOut,
                4,
                System.IO.Pipes.PipeTransmissionMode.Byte,
                System.IO.Pipes.PipeOptions.Asynchronous);
        }
    }

    /// <summary>
    /// The open itself does not wait for a FIFO's writer, so a FIFO swapped
    /// in between the inspection and the open, which no test can time, is
    /// opened at once and inspected as what it is. Opened through the real
    /// file system on another thread, inside a timeout it would otherwise
    /// blow.
    /// </summary>
    [LinuxFact]
    public async Task OpeningAFifoDoesNotWaitForAWriter()
    {
        string file = Path.Combine(directory, "fifo");
        using (Process mkfifo = Process.Start("mkfifo", ["-m", "600", file]))
        {
            await mkfifo.WaitForExitAsync();
            Assert.Equal(0, mkfifo.ExitCode);
        }

        KeyFileStatus opened = await Task.Run(() =>
        {
            using KeyFileHandle handle = KeyFileSystem.Platform.Open(file);
            return handle.Stat();
        }).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(KeyFileKind.Fifo, opened.Kind);
    }

    [LinuxFact]
    public async Task AGroupReadableFileIsRefused()
    {
        string file = WriteKeyFile("key", key, GroupReadable);

        CliRun run = await RunRefused(Sources([CliArguments.KeyFileOption], file), file);

        Assert.Contains("grants access to group or other", run.Stderr, StringComparison.Ordinal);
    }

    [LinuxFact]
    public async Task AWorldReadableFileIsRefused()
    {
        string file = WriteKeyFile("key", key, WorldReadable);

        CliRun run = await RunRefused(Sources([CliCredential.KeyFileVariable], file), file);

        Assert.Contains("grants access to group or other", run.Stderr, StringComparison.Ordinal);
    }

    /// <summary>
    /// The owner-only bits are the ones that pass; execute and read-only are
    /// owner bits too, and are accepted.
    /// </summary>
    [LinuxFact]
    public async Task OwnerOnlyModesAreAccepted()
    {
        foreach (int mode in new[] { 0b100_000_000, 0b110_000_000, 0b111_000_000 })
        {
            string file = WriteKeyFile($"key-{mode}", key, mode);
            StubHandler stub = StubHandler.Value("v");

            CliRun run = await Run(Sources([CliArguments.KeyFileOption], file), stub);

            Assert.True(run.ExitCode == 0, $"Mode {Convert.ToString(mode, 8)}: {run.Stderr}");
        }
    }

    /// <summary>
    /// A link to an owner-only file is read through, and a link to a
    /// world-readable one is refused, although the link itself is
    /// <c>0777</c> both times: the checks are made on the target.
    /// </summary>
    [LinuxFact]
    public async Task ASymbolicLinkIsJudgedByItsTarget()
    {
        string good = WriteKeyFile("good", key);
        string bad = WriteKeyFile("bad", key, WorldReadable);
        string toGood = File.CreateSymbolicLink(Path.Combine(directory, "to-good"), good).FullName;
        string toBad = File.CreateSymbolicLink(Path.Combine(directory, "to-bad"), bad).FullName;
        StubHandler stub = StubHandler.Value("v");

        CliRun accepted = await Run(Sources([CliArguments.KeyFileOption], toGood), stub);
        CliRun refused = await RunRefused(Sources([CliArguments.KeyFileOption], toBad), toBad);

        Assert.True(accepted.ExitCode == 0, accepted.Stderr);
        Assert.Equal("Bearer " + key, Assert.Single(stub.Requests).Authorization);
        Assert.Contains("grants access to group or other", refused.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void AnOwnerOtherThanTheEffectiveUserIsRefused()
    {
        ScriptedKeyFileSystem files = new(
            1000,
            [ScriptedKeyFileSystem.File(7)],
            [ScriptedKeyFileSystem.File(7, owner: 0)],
            Encoding.ASCII.GetBytes(key));

        CliFailure failure = Assert.Throws<CliFailure>(() => KeyFile.Read("/k", CliArguments.KeyFileOption, files));

        Assert.Equal(CliExitCode.Credential, failure.Code);
        Assert.Contains("not owned by the user vault runs as", failure.Message, StringComparison.Ordinal);
        Assert.Equal((1, 1, 1), (files.PathStatCalls, files.HandleStatCalls, files.Opens));
    }

    /// <summary>
    /// The mode that counts is the opened file's. A path that inspected as
    /// owner-only but opened as world-readable is refused, and the reverse
    /// is accepted, so neither check can have been made on the path alone.
    /// </summary>
    [Fact]
    public void TheModeIsCheckedOnTheOpenedFile()
    {
        ScriptedKeyFileSystem widened = new(
            1000,
            [ScriptedKeyFileSystem.File(7)],
            [ScriptedKeyFileSystem.File(7, mode: WorldReadable)],
            Encoding.ASCII.GetBytes(key));
        ScriptedKeyFileSystem narrowed = new(
            1000,
            [ScriptedKeyFileSystem.File(7, mode: WorldReadable)],
            [ScriptedKeyFileSystem.File(7)],
            Encoding.ASCII.GetBytes(key));

        CliFailure failure = Assert.Throws<CliFailure>(() => KeyFile.Read("/k", CliArguments.KeyFileOption, widened));

        Assert.Contains("grants access to group or other", failure.Message, StringComparison.Ordinal);
        Assert.Equal(key, KeyFile.Read("/k", CliArguments.KeyFileOption, narrowed));
    }

    [Fact]
    public void AFileReplacedTwiceAndThenStillIsRead()
    {
        ScriptedKeyFileSystem files = new(
            1000,
            [ScriptedKeyFileSystem.File(1), ScriptedKeyFileSystem.File(2), ScriptedKeyFileSystem.File(3)],
            [ScriptedKeyFileSystem.File(2), ScriptedKeyFileSystem.File(3), ScriptedKeyFileSystem.File(3)],
            Encoding.ASCII.GetBytes(key + "\n"));

        Assert.Equal(key, KeyFile.Read("/k", CliArguments.KeyFileOption, files));
        Assert.Equal((3, 3, 3), (files.PathStatCalls, files.HandleStatCalls, files.Opens));
    }

    [Fact]
    public void AFileReplacedUnderEveryAttemptIsRefused()
    {
        ScriptedKeyFileSystem files = new(
            1000,
            [ScriptedKeyFileSystem.File(1), ScriptedKeyFileSystem.File(2), ScriptedKeyFileSystem.File(3)],
            [ScriptedKeyFileSystem.File(2), ScriptedKeyFileSystem.File(3), ScriptedKeyFileSystem.File(4)],
            Encoding.ASCII.GetBytes(key));

        CliFailure failure = Assert.Throws<CliFailure>(() => KeyFile.Read("/k", CliArguments.KeyFileOption, files));

        Assert.Equal(CliExitCode.Credential, failure.Code);
        Assert.Contains("replaced while it was being opened, 3 times", failure.Message, StringComparison.Ordinal);
        Assert.Equal((3, 3, 3), (files.PathStatCalls, files.HandleStatCalls, files.Opens));
    }

    /// <summary>
    /// A FIFO swapped in between the inspection and the open: the open sees a
    /// different file, so the attempt starts again from the inspection,
    /// which finds the FIFO and refuses it before a second open.
    /// </summary>
    [Fact]
    public void AFifoSwappedInAfterTheInspectionIsRefusedByTheNextInspection()
    {
        KeyFileStatus fifo = ScriptedKeyFileSystem.File(2) with { Kind = KeyFileKind.Fifo };
        ScriptedKeyFileSystem files = new(
            1000,
            [ScriptedKeyFileSystem.File(1), fifo],
            [fifo],
            Encoding.ASCII.GetBytes(key));

        CliFailure failure = Assert.Throws<CliFailure>(() => KeyFile.Read("/k", CliArguments.KeyFileOption, files));

        Assert.Contains("is a FIFO, not a regular file", failure.Message, StringComparison.Ordinal);
        Assert.Equal((2, 1, 1), (files.PathStatCalls, files.HandleStatCalls, files.Opens));
    }

    /// <summary>
    /// A FIFO swapped in on the last attempt leaves no next inspection to
    /// find it, so the refusal is the replaced-file one, with no read.
    /// </summary>
    [Fact]
    public void AFifoSwappedInOnTheLastAttemptIsRefusedAsReplaced()
    {
        KeyFileStatus fifo = ScriptedKeyFileSystem.File(9) with { Kind = KeyFileKind.Fifo };
        ScriptedKeyFileSystem files = new(
            1000,
            [ScriptedKeyFileSystem.File(1), ScriptedKeyFileSystem.File(2), ScriptedKeyFileSystem.File(3)],
            [ScriptedKeyFileSystem.File(2), ScriptedKeyFileSystem.File(3), fifo],
            Encoding.ASCII.GetBytes(key));

        CliFailure failure = Assert.Throws<CliFailure>(() => KeyFile.Read("/k", CliArguments.KeyFileOption, files));

        Assert.Contains("replaced while it was being opened, 3 times", failure.Message, StringComparison.Ordinal);
        Assert.Equal((3, 3, 3), (files.PathStatCalls, files.HandleStatCalls, files.Opens));
    }

    /// <summary>
    /// A non-regular file with the inspected file's own identity, which inode
    /// reuse could produce, is refused by the check on the handle, with no
    /// second inspection.
    /// </summary>
    [Fact]
    public void ANonRegularHandleWithTheInspectedIdentityIsRefused()
    {
        ScriptedKeyFileSystem files = new(
            1000,
            [ScriptedKeyFileSystem.File(1)],
            [ScriptedKeyFileSystem.File(1) with { Kind = KeyFileKind.Fifo }],
            Encoding.ASCII.GetBytes(key));

        CliFailure failure = Assert.Throws<CliFailure>(() => KeyFile.Read("/k", CliArguments.KeyFileOption, files));

        Assert.Contains("is a FIFO, not a regular file", failure.Message, StringComparison.Ordinal);
        Assert.Equal((1, 1, 1), (files.PathStatCalls, files.HandleStatCalls, files.Opens));
    }

    /// <summary>
    /// The same inode on another device is another file.
    /// </summary>
    [Fact]
    public void TheSameInodeOnAnotherDeviceIsAReplacement()
    {
        KeyFileStatus elsewhere = ScriptedKeyFileSystem.File(7) with { Device = 1 };
        ScriptedKeyFileSystem files = new(
            1000,
            [ScriptedKeyFileSystem.File(7), ScriptedKeyFileSystem.File(7), ScriptedKeyFileSystem.File(7)],
            [elsewhere, elsewhere, elsewhere],
            Encoding.ASCII.GetBytes(key));

        Assert.Throws<CliFailure>(() => KeyFile.Read("/k", CliArguments.KeyFileOption, files));
        Assert.Equal(3, files.Opens);
    }

    /// <summary>
    /// What the path inspects as decides whether it is opened at all: a FIFO,
    /// a socket, a device, or a directory is refused with no open.
    /// </summary>
    [Theory]
    [InlineData(nameof(KeyFileKind.Fifo), "a FIFO")]
    [InlineData(nameof(KeyFileKind.SocketFile), "a socket")]
    [InlineData(nameof(KeyFileKind.Device), "a device")]
    [InlineData(nameof(KeyFileKind.Directory), "a directory")]
    [InlineData(nameof(KeyFileKind.Other), "something other than a file")]
    public void ANonRegularPathIsRefusedBeforeItIsOpened(string kind, string described)
    {
        ScriptedKeyFileSystem files = new(
            1000,
            [ScriptedKeyFileSystem.File(7) with { Kind = Enum.Parse<KeyFileKind>(kind) }],
            [],
            []);

        CliFailure failure = Assert.Throws<CliFailure>(() => KeyFile.Read("/k", CliArguments.KeyFileOption, files));

        Assert.Contains($"is {described}, not a regular file", failure.Message, StringComparison.Ordinal);
        Assert.Equal((1, 0), (files.PathStatCalls, files.Opens));
    }

    /// <summary>
    /// On Windows nothing checks an owner or a mode, which docs/cli.md says;
    /// a file the scripted system would refuse on POSIX is read there.
    /// </summary>
    [Fact]
    public void WithoutOwnershipChecksTheOwnerAndModeAreNotRead()
    {
        WindowsLikeKeyFileSystem files = new(Encoding.ASCII.GetBytes(key));

        Assert.Equal(key, KeyFile.Read("C:\\k", CliArguments.KeyFileOption, files));
    }

    /// <summary>
    /// A platform without <c>statx</c> refuses the key file rather than
    /// reading it unchecked, and names the variable that still works.
    /// </summary>
    [Fact]
    public void APlatformThatCannotInspectRefusesTheFile()
    {
        CliFailure failure = Assert.Throws<CliFailure>(
            () => KeyFile.Read("/k", CliCredential.KeyFileVariable, new UnsupportedKeyFileSystem()));

        Assert.Equal(CliExitCode.Credential, failure.Code);
        Assert.Contains($"set {CliCredential.KeyVariable} instead", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The real file system on this platform reports a file just written as
    /// regular, the same file through the path and the handle, and, on
    /// Linux, owned by this user at the mode it was given. The scripted
    /// tests above rely on the real one behaving like this.
    /// </summary>
    [Fact]
    public void ThePlatformFileSystemInspectsARealFileConsistently()
    {
        string file = WriteKeyFile("key", key);
        KeyFileSystem files = KeyFileSystem.Platform;

        KeyFileStatus inspected = files.Stat(file);
        KeyFileStatus opened;
        using (KeyFileHandle handle = files.Open(file))
        {
            opened = handle.Stat();
        }

        Assert.Equal(KeyFileKind.Regular, inspected.Kind);
        Assert.Equal(KeyFileKind.Regular, opened.Kind);
        Assert.True(opened.IsSameFile(inspected));
        Assert.Equal(OperatingSystem.IsWindows(), !files.ChecksOwnership);
        if (OperatingSystem.IsLinux())
        {
            Assert.Equal(files.EffectiveUserId, opened.OwnerId);
            Assert.Equal((uint)OwnerOnly, opened.Mode);
            Assert.NotEqual(0UL, opened.Inode);
            File.Move(file, file + ".moved");
            File.WriteAllText(file, key);
            Assert.False(files.Stat(file).IsSameFile(opened), "A replaced file inspected as the same file.");
        }
    }

    private string WriteKeyFile(string name, string content, int mode = OwnerOnly)
    {
        string file = Path.Combine(directory, name);
        File.WriteAllBytes(file, Encoding.UTF8.GetBytes(content));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(file, (UnixFileMode)mode);
        }

        return file;
    }

    /// <summary>
    /// The environment and options that set exactly <paramref name="sources"/>,
    /// each to <paramref name="value"/>, or to a valid key for the variable.
    /// </summary>
    private (Dictionary<string, string?> Environment, string[] Options) Sources(string[] sources, string value)
    {
        Dictionary<string, string?> environment = CliHarness.Environment(key);
        environment.Remove(CliCredential.KeyVariable);
        List<string> options = [];
        foreach (string source in sources)
        {
            switch (source)
            {
                case CliCredential.KeyVariable:
                    environment[source] = value.Length == 0 ? string.Empty : key;
                    break;
                case CliCredential.KeyFileVariable:
                    environment[source] = value;
                    break;
                default:
                    options.Add($"{CliArguments.KeyFileOption}={value}");
                    break;
            }
        }

        return (environment, [.. options]);
    }

    private static Task<CliRun> Run((Dictionary<string, string?> Environment, string[] Options) sources, StubHandler stub)
    {
        return CliHarness.RunAsync(
            sources.Environment,
            _ => stub,
            null,
            null,
            [.. CliHarness.Get(), .. sources.Options]);
    }

    private async Task<CliRun> RunRefused(
        (Dictionary<string, string?> Environment, string[] Options) sources,
        string? path,
        string? content = null)
    {
        int created = 0;
        StubHandler stub = StubHandler.Value("v");

        CliRun run = await CliHarness.RunAsync(
            sources.Environment,
            _ =>
            {
                created++;
                return stub;
            },
            null,
            null,
            [.. CliHarness.Get(), .. sources.Options]);

        Assert.Equal(101, run.ExitCode);
        Assert.Empty(stub.Requests);
        Assert.Equal(0, created);
        Assert.DoesNotContain(key, run.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(key[..20], run.Stderr, StringComparison.Ordinal);
        if (path is { Length: > 0 })
        {
            Assert.DoesNotContain(path, run.Stderr, StringComparison.Ordinal);
            Assert.DoesNotContain(directory, run.Stderr, StringComparison.Ordinal);
        }

        if (content is { Length: > 8 })
        {
            Assert.DoesNotContain(content.Trim(), run.Stderr, StringComparison.Ordinal);
        }

        return run;
    }

    private sealed class WindowsLikeKeyFileSystem(byte[] content) : KeyFileSystem
    {
        private readonly ScriptedKeyFileSystem scripted = new(
            1000,
            [ScriptedKeyFileSystem.File(0, owner: 0, mode: WorldReadable)],
            [ScriptedKeyFileSystem.File(0, owner: 0, mode: WorldReadable)],
            content);

        public override bool ChecksOwnership => false;

        public override uint EffectiveUserId => 1000;

        public override KeyFileStatus Stat(string path)
        {
            return scripted.Stat(path);
        }

        public override KeyFileHandle Open(string path)
        {
            return scripted.Open(path);
        }
    }

    private sealed class UnsupportedKeyFileSystem : KeyFileSystem
    {
        public override bool ChecksOwnership => true;

        public override uint EffectiveUserId => throw new PlatformNotSupportedException();

        public override KeyFileStatus Stat(string path)
        {
            throw new PlatformNotSupportedException();
        }

        public override KeyFileHandle Open(string path)
        {
            throw new PlatformNotSupportedException();
        }
    }
}
