using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Vault.Cli.Tests;

/// <summary>
/// <c>vault run</c> in process, starting a real child: the value reaches the
/// child's environment and nowhere else, the credential variables do not,
/// nothing starts unless every reference resolved, and the child's status
/// comes back as ADR 0015 "Exit codes" says.
/// </summary>
public sealed class RunCommandTests
{
    /// <summary>Writes the <c>SigIgn</c> mask of the process that reads it to the file in <c>$1</c>.</summary>
    private const string ReportIgnoredSignals = "sed -n 's/^SigIgn:[[:space:]]*//p' /proc/self/status > \"$1\"";

    private static readonly string[] Secret = ["--secret", "DB_PASSWORD=" + RunHarness.Reference()];

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(99)]
    public async Task TheChildGetsTheValueAndItsStatusPassesThrough(int status)
    {
        using RunHarness harness = new();
        StubHandler stub = RunHarness.Serving();
        Dictionary<string, string> before = Snapshot();

        RunOutcome run = await harness.RunAsync(
            stub,
            Secret,
            RunHarness.Child("first", "second"),
            Variables((TestChild.ExitVariable, status.ToString(System.Globalization.CultureInfo.InvariantCulture))));

        Assert.Equal(status, run.ExitCode);
        Assert.Empty(run.Stderr);
        ChildReport child = Assert.IsType<ChildReport>(run.Child);
        Assert.Equal(RunHarness.Value, child.Environment["DB_PASSWORD"]);
        Assert.Equal(["first", "second"], child.Arguments);
        Assert.Single(stub.Requests);
        Assert.Equal($"/api/v1/entries/{CliHarness.EntryId:D}/fields/Password", stub.Requests[0].Uri.AbsolutePath);

        // The test process is the parent: its own environment is exactly as
        // it was, and holds the value under no name.
        Assert.Equal(before, Snapshot());
        Assert.DoesNotContain(RunHarness.Value, before.Values);
    }

    /// <summary>
    /// The child's own view shows the name, and on Linux so does
    /// <c>/proc/self/environ</c>; a sibling started from the parent's
    /// environment after the run shows neither.
    /// </summary>
    [Fact]
    public async Task OnlyTheChildSeesTheValueNotASiblingFromTheParent()
    {
        using RunHarness harness = new();

        RunOutcome run = await harness.RunAsync(RunHarness.Serving(), Secret, RunHarness.Child());

        Assert.Equal(0, run.ExitCode);
        ChildReport child = run.Child!;
        Assert.Equal(RunHarness.Value, child.Environment["DB_PASSWORD"]);
        if (OperatingSystem.IsLinux())
        {
            Assert.Equal(RunHarness.Value, child.ProcEnvironment["DB_PASSWORD"]);
        }

        string siblingReport = Path.Combine(harness.Folder, "sibling");
        string[] sibling = RunHarness.Child();
        ProcessStartInfo start = new(sibling[0]) { UseShellExecute = false };
        foreach (string argument in sibling.Skip(1))
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment[TestChild.ReportVariable] = siblingReport;
        using (Process process = Process.Start(start)!)
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        }

        ChildReport siblingView = ChildReport.Read(siblingReport)!;
        Assert.False(siblingView.Environment.ContainsKey("DB_PASSWORD"));
        Assert.DoesNotContain(RunHarness.Value, siblingView.Environment.Values);
        Assert.DoesNotContain(RunHarness.Value, siblingView.ProcEnvironment.Values);
    }

    /// <summary>
    /// All three credential variables in the parent, and none in the child's
    /// view; a <c>--secret</c> named <c>VAULT_AGENT_KEY</c> is neither a
    /// collision nor stripped, and carries the resolved value.
    /// </summary>
    [Fact]
    public async Task TheCredentialVariablesNeverReachTheChildUnlessPlacedBySecret()
    {
        using RunHarness harness = new();
        Dictionary<string, string?> credentials = Variables(
            (CliCredential.KeyFileVariable, "/run/secrets/vault-key"),
            (CliCredential.KeyCredentialVariable, "vault.example/agent"));

        RunOutcome stripped = await harness.RunAsync(RunHarness.Serving(), Secret, RunHarness.Child(), credentials);

        Assert.Equal(0, stripped.ExitCode);
        foreach (string credential in ChildEnvironment.CredentialVariables)
        {
            Assert.False(stripped.Child!.Environment.ContainsKey(credential), credential);
            Assert.False(stripped.Child.ProcEnvironment.ContainsKey(credential), credential);
        }

        Assert.DoesNotContain(harness.Key, stripped.Child!.Environment.Values);
        File.Delete(harness.ReportPath);

        RunOutcome placed = await harness.RunAsync(
            RunHarness.Serving("narrower-key"),
            ["--secret", $"{CliCredential.KeyVariable}={RunHarness.Reference()}"],
            RunHarness.Child(),
            credentials,
            secrets: ["narrower-key"]);

        Assert.Equal(0, placed.ExitCode);
        Assert.Equal("narrower-key", placed.Child!.Environment[CliCredential.KeyVariable]);
        Assert.False(placed.Child.Environment.ContainsKey(CliCredential.KeyFileVariable));
        Assert.False(placed.Child.Environment.ContainsKey(CliCredential.KeyCredentialVariable));
    }

    /// <summary>
    /// Each failure to resolve starts no child and exits with its own code.
    /// The second of two references fails, so a value already read is not
    /// enough to start one either.
    /// </summary>
    [Theory]
    [InlineData("absent", 106)]
    [InlineData("ambiguous", 107)]
    [InlineData("forbidden", 105)]
    [InlineData("transport", 102)]
    public async Task AFailedReferenceStartsNoChild(string failure, int expected)
    {
        using RunHarness harness = new();
        string first = failure == "ambiguous"
            ? $"{NameReferenceTests.Entry1}/Password"
            : RunHarness.Reference();
        string second = failure == "ambiguous"
            ? "Personal/Prod DB/Password"
            : $"{NameReferenceTests.Entry2}/Password";
        StubHandler stub = failure switch
        {
            "absent" => Routes(HttpStatusCode.NotFound),
            "forbidden" => Routes(HttpStatusCode.Forbidden),
            "transport" => new StubHandler((request, _) =>
                request.RequestUri!.AbsolutePath.Contains(NameReferenceTests.Entry2, StringComparison.Ordinal)
                    ? throw new HttpRequestException("connection refused")
                    : Task.FromResult(Field("first"))),
            _ => NameReferenceTests.Server(
                NameReferenceTests.Hits(
                    false,
                    NameReferenceTests.Hit(NameReferenceTests.Entry1, NameReferenceTests.Vault, null, "prod db"),
                    NameReferenceTests.Hit(NameReferenceTests.Entry2, NameReferenceTests.Vault, null, "prod db")),
                (NameReferenceTests.Entry1, "Prod DB"),
                (NameReferenceTests.Entry2, "Prod DB")),
        };

        RunOutcome run = await harness.RunAsync(
            stub,
            ["--secret", "FIRST=" + first, "--secret", "SECOND=" + second],
            RunHarness.Child());

        Assert.Equal(expected, run.ExitCode);
        Assert.Null(run.Child);
    }

    /// <summary>
    /// A name given twice, an invalid name, and a name the inherited
    /// environment already holds each exit 100 before any request, so no
    /// disclosure is asked for a run that cannot proceed.
    /// </summary>
    [Theory]
    [InlineData("duplicate")]
    [InlineData("invalid")]
    [InlineData("collision")]
    public async Task AnUnusableNameExits100WithNoRequest(string kind)
    {
        using RunHarness harness = new();
        StubHandler stub = RunHarness.Serving();
        string[] options = kind switch
        {
            "duplicate" => ["--secret", "TOKEN=" + RunHarness.Reference(), "--secret", "TOKEN=" + RunHarness.Reference("Other")],
            "invalid" => ["--secret", "1TOKEN=" + RunHarness.Reference()],
            _ => ["--secret", "VAULT_RUN_TEST_TAKEN=" + RunHarness.Reference()],
        };

        RunOutcome run = await harness.RunAsync(
            stub,
            options,
            RunHarness.Child(),
            Variables(("VAULT_RUN_TEST_TAKEN", "already here")));

        Assert.Equal(100, run.ExitCode);
        Assert.Empty(stub.Requests);
        Assert.Null(run.Child);
        Assert.DoesNotContain("TOKEN", run.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("VAULT_RUN_TEST_TAKEN", run.Stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(100)]
    [InlineData(117)]
    [InlineData(125)]
    public async Task AChildStatusInTheReservedRangeExits125AndSaysWhatItWas(int status)
    {
        using RunHarness harness = new();

        RunOutcome run = await harness.RunAsync(
            RunHarness.Serving(),
            Secret,
            RunHarness.Child(),
            Variables((TestChild.ExitVariable, status.ToString(System.Globalization.CultureInfo.InvariantCulture))));

        Assert.Equal(125, run.ExitCode);
        Assert.Equal(
            $"vault: the child exited with status {status}, which vault run reports as 125 because the CLI"
                + " reserves 100 to 125\n",
            run.Stderr);
    }

    /// <summary>
    /// A value holding a NUL cannot be one environment variable: on Windows
    /// the rest would become variables of its own. It is refused as a
    /// response the CLI cannot use, and no child starts.
    /// </summary>
    [Fact]
    public async Task AValueHoldingANulStartsNoChild()
    {
        using RunHarness harness = new();

        RunOutcome run = await harness.RunAsync(
            RunHarness.Serving("abc\u0000PYTHONPATH=injected"),
            Secret,
            RunHarness.Child(),
            secrets: ["PYTHONPATH=injected"]);

        Assert.Equal(110, run.ExitCode);
        Assert.Equal(
            "vault: a value holds a NUL character, which no environment variable can carry, so no child was started\n",
            run.Stderr);
        Assert.Null(run.Child);
    }

    [Fact]
    public async Task AChildStatusAboveTheRangePassesThrough()
    {
        using RunHarness harness = new();

        RunOutcome run = await harness.RunAsync(
            RunHarness.Serving(),
            Secret,
            RunHarness.Child(),
            Variables((TestChild.ExitVariable, "126")));

        Assert.Equal(126, run.ExitCode);
        Assert.Empty(run.Stderr);
    }

    [LinuxFact]
    public async Task AChildKilledBySigkillIsReportedAs137()
    {
        using RunHarness harness = new();

        RunOutcome run = await harness.RunAsync(
            RunHarness.Serving(),
            Secret,
            RunHarness.Child(),
            Variables((TestChild.KillVariable, "1")));

        Assert.Equal(137, run.ExitCode);
        Assert.Empty(run.Stderr);
        Assert.NotNull(run.Child);
    }

    /// <summary>
    /// A Windows <c>NTSTATUS</c> whose low byte is in the range folds, so Git
    /// Bash's <c>$?</c> never reads a crash as a CLI code; one whose low byte
    /// is not passes through whole.
    /// </summary>
    [WindowsFact]
    public async Task AWindowsStatusFoldsOnItsLowByte()
    {
        using RunHarness harness = new();

        RunOutcome heap = await harness.RunAsync(
            RunHarness.Serving(),
            Secret,
            RunHarness.Child(),
            Variables((TestChild.ExitVariable, unchecked((int)0xC0000374).ToString(System.Globalization.CultureInfo.InvariantCulture))));
        File.Delete(harness.ReportPath);
        RunOutcome access = await harness.RunAsync(
            RunHarness.Serving(),
            Secret,
            RunHarness.Child(),
            Variables((TestChild.ExitVariable, unchecked((int)0xC0000005).ToString(System.Globalization.CultureInfo.InvariantCulture))));

        Assert.Equal(125, heap.ExitCode);
        Assert.Contains("status -1073740940 (0xC0000374)", heap.Stderr, StringComparison.Ordinal);
        Assert.Equal(unchecked((int)0xC0000005), access.ExitCode);
        Assert.Empty(access.Stderr);
    }

    /// <summary>
    /// Every argument up to three characters over the characters the C
    /// runtime's and the shell's quoting branch on, plus named regressions,
    /// arrives in the child exactly as given. On Windows that is the round
    /// trip through one command line, the one <c>python.exe</c> reads.
    /// </summary>
    [Fact]
    public async Task EveryArgumentReachesTheChildExactly()
    {
        using RunHarness harness = new();
        char[] alphabet = [' ', '\t', '"', '\\', 'a'];
        List<string> arguments = [string.Empty];
        List<string> layer = [string.Empty];
        for (int length = 1; length <= 3; length++)
        {
            layer = [.. layer.SelectMany(prefix => alphabet.Select(character => prefix + character))];
            arguments.AddRange(layer);
        }

        arguments.AddRange(
        [
            "%DB_PASSWORD%", "$DB_PASSWORD", "`whoami`", "a&b|c<d>e^f", "it's", "*?", "-c", "--", "é日本",
            "trailing\\", "\\\\server\\share\\", "say \"hi\"", "new\nline",
        ]);

        RunOutcome run = await harness.RunAsync(RunHarness.Serving(), Secret, RunHarness.Child([.. arguments]));

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(arguments, run.Child!.Arguments);
    }

    /// <summary>
    /// A file the lookup accepts but the operating system will not start, a
    /// script without a <c>#!</c> line on Linux or a text file named
    /// <c>.exe</c> on Windows, is found only at the start, after the value
    /// was read: it exits 114, and no child runs.
    /// </summary>
    [Fact]
    public async Task AFileTheSystemWillNotStartExits114AtTheStart()
    {
        using RunHarness harness = new();
        string tool = Path.Combine(harness.Folder, OperatingSystem.IsWindows() ? "tool.exe" : "tool");
        await File.WriteAllTextAsync(tool, "exit 0\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        StubHandler stub = RunHarness.Serving();

        RunOutcome run = await harness.RunAsync(stub, Secret, [tool]);

        Assert.Equal(114, run.ExitCode);
        Assert.StartsWith("vault: the command could not be started (error ", run.Stderr, StringComparison.Ordinal);
        Assert.Single(stub.Requests);
        Assert.Null(run.Child);
    }

    /// <summary>
    /// A reference <c>vault run</c> cannot use is refused with 100 before any
    /// request, and named by its position, never by what was typed.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("a//b")]
    [InlineData("a%zz/b")]
    [InlineData("only-one-part")]
    [InlineData("long")]
    public async Task AnUnusableReferenceExits100WithNoRequest(string reference)
    {
        using RunHarness harness = new();
        StubHandler stub = RunHarness.Serving();
        if (reference == "long")
        {
            reference = $"Personal/{new string('t', 201)}/Password";
        }

        RunOutcome run = await harness.RunAsync(stub, ["--secret", "PW=" + reference], RunHarness.Child());

        Assert.Equal(100, run.ExitCode);
        Assert.Empty(stub.Requests);
        Assert.Null(run.Child);
        Assert.StartsWith("vault: --secret 1: ", run.Stderr, StringComparison.Ordinal);
        if (reference.Length > 2)
        {
            Assert.DoesNotContain(reference, run.Stderr, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ACommandThatDoesNotExistExits114WithNoRequest()
    {
        using RunHarness harness = new();
        StubHandler stub = RunHarness.Serving();

        RunOutcome missing = await harness.RunAsync(stub, Secret, ["vault-run-no-such-command-3c1d"]);
        RunOutcome missingPath = await harness.RunAsync(
            stub,
            Secret,
            [Path.Combine(harness.Folder, "absent", "tool")]);

        Assert.Equal(114, missing.ExitCode);
        Assert.Equal("vault: the command was not found on PATH\n", missing.Stderr);
        Assert.Equal(114, missingPath.ExitCode);
        Assert.Equal("vault: the command was not found\n", missingPath.Stderr);
        Assert.Empty(stub.Requests);
    }

    [LinuxFact]
    [UnsupportedOSPlatform("windows")]
    public async Task AFileWithoutExecutePermissionExits114()
    {
        using RunHarness harness = new();
        string script = Path.Combine(harness.Folder, "script.sh");
        await File.WriteAllTextAsync(script, "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        StubHandler stub = RunHarness.Serving();

        RunOutcome run = await harness.RunAsync(stub, Secret, [script]);
        RunOutcome onPath = await harness.RunAsync(
            stub,
            Secret,
            ["script.sh"],
            Variables(("PATH", harness.Folder)));

        Assert.Equal(114, run.ExitCode);
        Assert.Equal("vault: the command is not an executable file\n", run.Stderr);
        Assert.Equal(114, onPath.ExitCode);
        Assert.Equal("vault: the command is not an executable file\n", onPath.Stderr);
        Assert.Empty(stub.Requests);
    }

    /// <summary>
    /// The command is found through <c>PATH</c> by its bare name, as
    /// <c>python</c> is, and on Windows without its <c>.exe</c>.
    /// </summary>
    [Fact]
    public async Task ABareNameIsFoundOnPath()
    {
        using RunHarness harness = new();
        string[] child = RunHarness.Child();
        string directory = Path.GetDirectoryName(child[0])!;
        string pathVariable = directory + Path.PathSeparator
            + System.Environment.GetEnvironmentVariable("PATH");

        RunOutcome run = await harness.RunAsync(
            RunHarness.Serving(),
            Secret,
            ["dotnet", .. child.Skip(1)],
            Variables(("PATH", pathVariable)));

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(RunHarness.Value, run.Child!.Environment["DB_PASSWORD"]);
    }

    /// <summary>
    /// An interrupt while a value is being read exits 115, and no child
    /// starts.
    /// </summary>
    [Fact]
    public async Task AnInterruptBeforeTheChildStartsExits115()
    {
        using RunHarness harness = new();
        using CliInterrupt interrupt = new();
        StubHandler stub = new(async (_, cancellationToken) =>
        {
            interrupt.Raise(PosixSignal.SIGINT);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("The interrupt did not cancel the request.");
        });

        RunOutcome run = await harness.RunAsync(stub, Secret, RunHarness.Child(), interrupt: interrupt);

        Assert.Equal(115, run.ExitCode);
        Assert.Null(run.Child);
    }

    /// <summary>
    /// An interrupt that lands as the last value arrives is still the run's:
    /// nothing starts.
    /// </summary>
    [Fact]
    public async Task AnInterruptAsTheLastValueArrivesStartsNoChild()
    {
        using RunHarness harness = new();
        using CliInterrupt interrupt = new();
        RecordingLauncher launcher = new();
        StubHandler stub = new((_, _) =>
        {
            interrupt.Raise(PosixSignal.SIGTERM);
            return Task.FromResult(Field(RunHarness.Value));
        });

        RunOutcome run = await harness.RunAsync(
            stub,
            Secret,
            RunHarness.Child(),
            interrupt: interrupt,
            launcher: launcher);

        Assert.Equal(115, run.ExitCode);
        Assert.Null(run.Child);
        Assert.Equal(0, launcher.Started);
    }

    /// <summary>
    /// A signal that arrives while the child is being started, raised on
    /// another thread from inside the start, is the run's and not the
    /// child's: the child did not exist when the signal was sent, so the CLI
    /// kills it, waits until it has been reaped, and exits 115. Forwarding
    /// is not relied on, because on Windows, and on Linux in a terminal's
    /// foreground group, nothing is forwarded.
    /// </summary>
    [Fact]
    public async Task ASignalDuringTheStartKillsAndReapsTheChildAndExits115()
    {
        using RunHarness harness = new();
        using CliInterrupt interrupt = new();
        InterruptingLauncher launcher = new(interrupt);

        RunOutcome run = await harness.RunAsync(
            RunHarness.Serving(),
            Secret,
            RunHarness.Child(),
            Variables((TestChild.WaitVariable, "1")),
            interrupt: interrupt,
            launcher: launcher);
        launcher.Signaller!.Join();

        Assert.True(launcher.Counted, "The signal was never raised during the start.");
        Assert.Equal(115, run.ExitCode);
        Assert.Throws<ArgumentException>(() => Process.GetProcessById(launcher.ProcessId));
    }

    /// <summary>
    /// A failure after the child started kills it and waits for it before
    /// the CLI exits 117: by the time the run returns, the process is gone.
    /// </summary>
    [Fact]
    public async Task AnInternalErrorAfterTheStartKillsAndReapsTheChild()
    {
        using RunHarness harness = new();
        RecordingLauncher launcher = new(failWait: true);

        RunOutcome run = await harness.RunAsync(
            RunHarness.Serving(),
            Secret,
            RunHarness.Child(),
            Variables((TestChild.WaitVariable, "1")),
            launcher: launcher);

        Assert.Equal(117, run.ExitCode);
        Assert.Equal(
            "vault: internal error after the child started (InvalidOperationException); the child was killed\n",
            run.Stderr);
        Assert.Equal(1, launcher.Started);
        Assert.True(launcher.Terminated);
        Assert.Throws<ArgumentException>(() => Process.GetProcessById(launcher.ProcessId));
    }

    [Fact]
    public async Task TheStartIsGivenTheResolvedFileAndTheArgumentsUnchanged()
    {
        using RunHarness harness = new();
        RecordingLauncher launcher = new();
        string[] child = RunHarness.Child("x", "y z");

        RunOutcome run = await harness.RunAsync(RunHarness.Serving(), Secret, child, launcher: launcher);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(Path.GetFullPath(child[0]), Path.GetFullPath(launcher.Path!));
        Assert.Equal(child.Skip(1), launcher.Arguments!);
        Assert.Equal(RunHarness.Value, launcher.Environment!["DB_PASSWORD"]);
    }

    /// <summary>
    /// The launcher's own forwarding, on a real child, both ways. On Linux
    /// <c>SIGTERM</c> is always sent on and the child records it, and so are
    /// <c>SIGINT</c>, <c>SIGQUIT</c>, and <c>SIGHUP</c> unless this test host
    /// is in a terminal's foreground group, as the CI runner is, where they
    /// are the terminal's and nothing is sent. On Windows nothing is ever
    /// sent, because the console delivers Ctrl+C itself. Where nothing is
    /// sent the child is still waiting, unsignalled, until it is killed.
    /// </summary>
    [Theory]
    [InlineData(PosixSignal.SIGTERM, "signal SIGTERM")]
    [InlineData(PosixSignal.SIGINT, "signal SIGINT")]
    [InlineData(PosixSignal.SIGQUIT, "signal SIGQUIT")]
    [InlineData(PosixSignal.SIGHUP, "signal SIGHUP")]
    public async Task TheLauncherForwardsASignalOnPosixOnly(PosixSignal signal, string recorded)
    {

        using RunHarness harness = new();
        Dictionary<string, string> environment = harness.ParentEnvironment(
            Variables((TestChild.WaitVariable, "1"), (TestChild.ExitVariable, "4")));
        string[] command = RunHarness.Child();

        using ChildProcess child = ChildLauncher.Platform.Start(command[0], command[1..], environment);
        Stopwatch waited = Stopwatch.StartNew();
        while (ChildReport.Read(harness.ReportPath)?.Events.Contains("ready") != true
            && waited.Elapsed < TimeSpan.FromSeconds(30))
        {
            await Task.Delay(50);
        }

        Assert.Contains("ready", ChildReport.Read(harness.ReportPath)!.Events);
        child.Forward(signal);
        bool terminalOwnsIt = signal is PosixSignal.SIGINT or PosixSignal.SIGQUIT or PosixSignal.SIGHUP
            && TerminalProbe.InForeground();
        if (OperatingSystem.IsWindows() || terminalOwnsIt)
        {
            await Task.Delay(500);
            child.TerminateAndWait();
            Assert.DoesNotContain(recorded, ChildReport.Read(harness.ReportPath)!.Events);
            return;
        }

        Assert.Equal(4, await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(["ready", recorded], ChildReport.Read(harness.ReportPath)!.Events);
    }

    /// <summary>
    /// The runtime ignores <c>SIGPIPE</c> in this test host as it does in the
    /// CLI. The launcher's child starts with it at its default action, so a
    /// pipeline stops when its reader does, and the host still ignores it
    /// once the start has returned. The child is <c>sh</c> and <c>sed</c>, not
    /// the test child, because a .NET child's own runtime ignores
    /// <c>SIGPIPE</c> before it could report what it inherited.
    /// </summary>
    [LinuxFact]
    public async Task TheChildStartsWithBrokenPipeAtItsDefault()
    {
        using RunHarness harness = new();
        Assert.True(BrokenPipeIgnored(IgnoredSignals("/proc/self/status")), "The runtime does not ignore SIGPIPE here, so this proves nothing.");

        using ChildProcess child = ChildLauncher.Platform.Start(
            "/bin/sh",
            ["-c", ReportIgnoredSignals, "sh", harness.ReportPath],
            harness.ParentEnvironment());
        Assert.Equal(0, await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)));

        string mask = File.ReadAllText(harness.ReportPath).Trim();
        Assert.False(BrokenPipeIgnored(Parse(mask)), "The child started with SIGPIPE ignored: SigIgn " + mask);
        Assert.True(BrokenPipeIgnored(IgnoredSignals("/proc/self/status")), "The start left SIGPIPE at its default in the host.");
    }

    /// <summary>
    /// The negative control, and the reason the launcher resets
    /// <c>SIGPIPE</c>: a plain <see cref="Process.Start(ProcessStartInfo)"/>
    /// from this host leaves its child with <c>SIGPIPE</c> ignored. If the
    /// runtime ever stops passing it on, this fails and the reset can go.
    /// The start holds the launcher's gate, because other tests in this
    /// host start children through the launcher at the same time, and each
    /// sets <c>SIGPIPE</c> to its default for the moment of its start.
    /// </summary>
    [LinuxFact]
    public async Task APlainStartPassesAnIgnoredBrokenPipeOn()
    {
        using RunHarness harness = new();
        ProcessStartInfo start = new("/bin/sh") { UseShellExecute = false };
        foreach (string argument in new[] { "-c", ReportIgnoredSignals, "sh", harness.ReportPath })
        {
            start.ArgumentList.Add(argument);
        }

        Process process;
        lock (ProcessChildLauncher.StartGate)
        {
            process = Process.Start(start)!;
        }

        using (process)
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        }

        string mask = File.ReadAllText(harness.ReportPath).Trim();
        Assert.True(BrokenPipeIgnored(Parse(mask)), "A plain start already gives the child SIGPIPE at its default: SigIgn " + mask);
    }

    private static ulong IgnoredSignals(string status)
    {
        string line = File.ReadLines(status).First(entry => entry.StartsWith("SigIgn:", StringComparison.Ordinal));
        return Parse(line["SigIgn:".Length..].Trim());
    }

    private static ulong Parse(string mask)
    {
        return ulong.Parse(mask, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary><c>SIGPIPE</c> is signal 13, bit 0x1000 of the mask.</summary>
    private static bool BrokenPipeIgnored(ulong mask)
    {
        return (mask & 0x1000) != 0;
    }

    private static Dictionary<string, string> Snapshot()
    {
        return new Dictionary<string, string>(ChildEnvironment.Current(), StringComparer.Ordinal);
    }

    private static Dictionary<string, string?> Variables(params (string Name, string? Value)[] variables)
    {
        return variables.ToDictionary(variable => variable.Name, variable => variable.Value, StringComparer.Ordinal);
    }

    private static HttpResponseMessage Field(string value)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = StubHandler.AsJson(new StringContent(Json.Field(value), Encoding.UTF8)),
        };
    }

    /// <summary>
    /// The first reference's field answered, the second's with
    /// <paramref name="failure"/>.
    /// </summary>
    private static StubHandler Routes(HttpStatusCode failure)
    {
        return RouteStub.Serve(
            ($"/api/v1/entries/{CliHarness.EntryId:D}/fields/Password", HttpStatusCode.OK, Json.Field("first")),
            ($"/api/v1/entries/{NameReferenceTests.Entry2}/fields/Password", failure, RouteStub.Problem((int)failure, "x", "Refused", "refused")));
    }

    /// <summary>
    /// The real launcher, recording what it was asked to start, and able to
    /// fail the wait after the start.
    /// </summary>
    private sealed class RecordingLauncher(bool failWait = false) : ChildLauncher
    {
        public int Started { get; private set; }

        public bool Terminated { get; private set; }

        public int ProcessId { get; private set; }

        public string? Path { get; private set; }

        public IReadOnlyList<string>? Arguments { get; private set; }

        public Dictionary<string, string>? Environment { get; private set; }

        public override ChildProcess Start(
            string path,
            IReadOnlyList<string> arguments,
            IReadOnlyDictionary<string, string> environment)
        {
            Path = path;
            Arguments = [.. arguments];
            Environment = new Dictionary<string, string>(environment, ChildEnvironment.PlatformNames);
            ChildProcess child = Platform.Start(path, arguments, environment);
            Started++;
            ProcessId = child.Id;
            return failWait ? new FailingChild(child, this) : child;
        }

        internal void MarkTerminated()
        {
            Terminated = true;
        }
    }

    /// <summary>
    /// The real launcher, raising a signal on another thread once the child
    /// exists and before the start returns, and returning only once that
    /// signal has been counted, so it is waiting on the start.
    /// </summary>
    private sealed class InterruptingLauncher(CliInterrupt interrupt) : ChildLauncher
    {
        public int ProcessId { get; private set; }

        public Thread? Signaller { get; private set; }

        public bool Counted { get; private set; }

        public override ChildProcess Start(
            string path,
            IReadOnlyList<string> arguments,
            IReadOnlyDictionary<string, string> environment)
        {
            ChildProcess child = Platform.Start(path, arguments, environment);
            ProcessId = child.Id;
            int before = interrupt.Received;
            Signaller = new Thread(() => interrupt.Raise(PosixSignal.SIGINT));
            Signaller.Start();
            Counted = SpinWait.SpinUntil(() => interrupt.Received > before, TimeSpan.FromSeconds(10));
            return child;
        }
    }

    private sealed class FailingChild(ChildProcess inner, RecordingLauncher launcher) : ChildProcess
    {
        public override int Id => inner.Id;

        public override Task<int> WaitForExitAsync()
        {
            throw new InvalidOperationException("injected after the start");
        }

        public override void Forward(PosixSignal signal)
        {
            inner.Forward(signal);
        }

        public override void TerminateAndWait()
        {
            inner.TerminateAndWait();
            launcher.MarkTerminated();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }
        }
    }
}
