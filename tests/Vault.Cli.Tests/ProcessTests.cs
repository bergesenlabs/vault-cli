using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Vault.Cli.Tests;

/// <summary>
/// The built CLI run as a process, the way a script runs it. These hold what
/// only a real process shows: its argument vector, the files it leaves in its
/// temporary directory, what the runtime does with the proxy variables in its
/// environment, and what a real <c>SIGTERM</c> does.
/// </summary>
/// <remarks>
/// The child gets a scrubbed environment and a temporary directory of its
/// own, so nothing inherited from the test host decides the outcome and every
/// file it creates is visible.
/// </remarks>
public sealed class ProcessTests
{
    private static readonly TimeSpan ProcessLimit = TimeSpan.FromSeconds(60);

    private static readonly string[] IgnoredProxyVariables =
        ["HTTP_PROXY", "http_proxy", "ALL_PROXY", "all_proxy"];

    /// <summary>
    /// Each failure path the process can reach without a server it trusts.
    /// The token is never in the argument vector, never in a file under the
    /// temporary directory, and never on stderr, and nothing reaches stdout.
    /// </summary>
    [Fact]
    public async Task TheTokenAppearsInNoArgumentFileOrDiagnostic()
    {
        string key = CliHarness.IssuedKey();
        using QuietListener plaintext = new();
        using X509Certificate2 certificate = TestCertificates.CreateServerCertificate();
        await using TlsServer untrusted = new(certificate, _ => TlsServer.Json("{\"value\":\"must not\"}"));
        string reference = $"{CliHarness.EntryId:D}/Password";

        (string Name, int Expected, Dictionary<string, string> Environment, string[] Arguments)[] cases =
        [
            ("near-token", 101, Environment(key[..^1], CliHarness.Origin), ["get", reference]),
            ("key file", 101, With(Environment(key, CliHarness.Origin), ("VAULT_AGENT_KEY_FILE", "/run/secrets/key")), ["get", reference]),
            ("plaintext", 103, Environment(key, $"http://127.0.0.1:{plaintext.Port}"), ["get", reference]),
            ("refused", 102, Environment(key, $"https://127.0.0.1:{QuietListener.ClosedPort()}"), ["get", reference]),
            ("untrusted", 102, Environment(key, untrusted.Origin), ["get", reference]),
            ("malformed", 100, Environment(key, CliHarness.Origin), ["get", "not-a-reference"]),
            ("over-long title", 100, Environment(key, CliHarness.Origin), ["get", $"Personal/{new string('t', 201)}/Password"]),
        ];

        foreach ((string name, int expected, Dictionary<string, string> environment, string[] arguments) in cases)
        {
            ProcessRun run = await ProcessRun.StartAsync(environment, arguments);

            Assert.True(expected == run.ExitCode, $"{name}: exited {run.ExitCode}, expected {expected}. {run.Stderr}");
            Assert.Empty(run.Stdout);
            Assert.StartsWith("vault: ", run.Stderr, StringComparison.Ordinal);
            Assert.DoesNotContain(key[..^1], run.Stderr, StringComparison.Ordinal);
            Assert.DoesNotContain(run.Arguments, argument => argument.Contains(key[..^1], StringComparison.Ordinal));
            Assert.True(run.TemporaryFiles.Length == 0, $"{name}: left {string.Join(", ", run.TemporaryFiles)}");
        }

        Assert.False(plaintext.WasConnected, "The plaintext endpoint was contacted.");
        Assert.All(await untrusted.ConnectionsAsync(), connection => Assert.Equal(0, connection.ApplicationBytes));
    }

    /// <summary>
    /// Every proxy variable the .NET default proxy reads, but the two HTTPS
    /// ones the CLI chooses for itself, points at a recording listener, and
    /// the request still goes straight to the origin. On Linux the origin's
    /// certificate is made trusted through <c>SSL_CERT_FILE</c>, where the
    /// platform reads trust anchors, so the request succeeds end to end.
    /// Elsewhere the handshake proves the connection went to the origin, and
    /// the trust failure ends it.
    /// </summary>
    [Fact]
    public async Task TheNonHttpsProxyVariablesAreIgnored()
    {
        string key = CliHarness.IssuedKey();
        using QuietListener proxy = new();
        using X509Certificate2 certificate = TestCertificates.CreateServerCertificate();
        await using TlsServer origin = new(certificate, _ => TlsServer.Json("{\"value\":\"direct\"}"));
        using TemporaryDirectory anchors = new();
        Dictionary<string, string> environment = Environment(key, origin.Origin);
        foreach (string variable in IgnoredProxyVariables)
        {
            environment[variable] = $"http://127.0.0.1:{proxy.Port}";
        }

        environment["NO_PROXY"] = string.Empty;
        environment["no_proxy"] = string.Empty;
        if (OperatingSystem.IsLinux())
        {
            string pem = Path.Combine(anchors.Path, "anchor.pem");
            await File.WriteAllTextAsync(pem, TestCertificates.Pem(certificate));
            environment["SSL_CERT_FILE"] = pem;
            environment["SSL_CERT_DIR"] = anchors.Path;
        }

        ProcessRun run = await ProcessRun.StartAsync(environment, ["get", $"{CliHarness.EntryId:D}/Password"]);

        Assert.False(proxy.WasConnected, "The CLI connected to a proxy named in its environment.");
        ServedConnection connection = Assert.Single(await origin.ConnectionsAsync());
        if (OperatingSystem.IsLinux())
        {
            Assert.True(run.ExitCode == 0, run.Stderr);
            Assert.Equal("direct"u8.ToArray(), run.Stdout);
            Assert.NotNull(connection.RequestHead);
        }
        else
        {
            Assert.Equal(102, run.ExitCode);
            Assert.Equal(0, connection.ApplicationBytes);
        }
    }

    /// <summary>
    /// The process reads <c>HTTPS_PROXY</c> and a key file named by
    /// <c>--key-file</c> from its real environment and file system, with no
    /// <c>VAULT_AGENT_KEY</c> at all: the recording proxy sees the
    /// <c>CONNECT</c> and, on Linux, where the origin is made trusted and the
    /// key file is checked through <c>statx</c>, the value comes back through
    /// the tunnel.
    /// </summary>
    [Fact]
    public async Task TheProcessReadsTheHttpsProxyAndTheKeyFile()
    {
        string key = CliHarness.IssuedKey();
        using X509Certificate2 certificate = TestCertificates.CreateServerCertificate();
        await using TlsServer origin = new(certificate, _ => TlsServer.Json("{\"value\":\"through\"}"));
        await using ConnectProxy proxy = new();
        using TemporaryDirectory files = new();
        string keyFile = Path.Combine(files.Path, "key");
        await File.WriteAllTextAsync(keyFile, key + "\n");
        Dictionary<string, string> environment = new(StringComparer.Ordinal)
        {
            [CliEndpoint.Variable] = origin.Origin,
            [CliProxy.Variable] = proxy.Address,
        };
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(keyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            string pem = Path.Combine(files.Path, "anchor.pem");
            await File.WriteAllTextAsync(pem, TestCertificates.Pem(certificate));
            environment["SSL_CERT_FILE"] = pem;
            environment["SSL_CERT_DIR"] = files.Path;
        }

        ProcessRun run = await ProcessRun.StartAsync(
            environment,
            ["get", $"{CliHarness.EntryId:D}/Password", "--key-file", keyFile]);

        string head = Assert.Single(await proxy.HeadsAsync());
        Assert.StartsWith($"CONNECT 127.0.0.1:{origin.Port} ", head, StringComparison.Ordinal);
        Assert.DoesNotContain(key, run.Stderr, StringComparison.Ordinal);
        if (OperatingSystem.IsLinux())
        {
            Assert.True(run.ExitCode == 0, run.Stderr);
            Assert.Equal("through"u8.ToArray(), run.Stdout);
            Assert.Contains(
                $"Authorization: Bearer {key}",
                Assert.Single(await origin.ConnectionsAsync()).RequestHead,
                StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(102, run.ExitCode);
        }
    }

    /// <summary>
    /// The real process, whose stdout is a pipe, writes a listing as JSON
    /// without being asked, because the choice is made from the process's own
    /// stdout. Linux only, where the origin can be made trusted.
    /// </summary>
    [LinuxFact]
    public async Task ARedirectedListingIsJson()
    {
        string key = CliHarness.IssuedKey();
        using X509Certificate2 certificate = TestCertificates.CreateServerCertificate();
        await using TlsServer origin = new(certificate, _ => TlsServer.Json("{\"items\":[]}"));
        using TemporaryDirectory files = new();
        string pem = Path.Combine(files.Path, "anchor.pem");
        await File.WriteAllTextAsync(pem, TestCertificates.Pem(certificate));
        Dictionary<string, string> environment = new(StringComparer.Ordinal)
        {
            [CliEndpoint.Variable] = origin.Origin,
            [CliCredential.KeyVariable] = key,
            ["SSL_CERT_FILE"] = pem,
            ["SSL_CERT_DIR"] = files.Path,
        };

        ProcessRun run = await ProcessRun.StartAsync(environment, ["vaults"]);

        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Equal("{\"items\":[]}\n"u8.ToArray(), run.Stdout);
    }

    /// <summary>
    /// A real <c>SIGTERM</c>, delivered while the request waits on a server
    /// that never answers, exits 115 with nothing on stdout. While it waits,
    /// the kernel's copy of its argument vector holds no token. Linux only:
    /// Windows has neither the signal nor <c>/proc</c>.
    /// </summary>
    [Fact]
    public async Task ATerminationSignalExits115AndTheArgumentVectorHoldsNoToken()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        string key = CliHarness.IssuedKey();
        using QuietListener silent = new();

        ProcessRun run = await ProcessRun.StartAsync(
            Environment(key, $"https://127.0.0.1:{silent.Port}"),
            ["get", $"{CliHarness.EntryId:D}/Password"],
            async process =>
            {
                Stopwatch waited = Stopwatch.StartNew();
                while (!silent.WasConnected && waited.Elapsed < TimeSpan.FromSeconds(20))
                {
                    await Task.Delay(50);
                }

                Assert.True(silent.WasConnected, "The CLI never connected.");
                byte[] commandLine = await File.ReadAllBytesAsync($"/proc/{process.Id}/cmdline");
                string[] argv = Encoding.UTF8.GetString(commandLine).Split('\0', StringSplitOptions.RemoveEmptyEntries);
                Assert.Contains(argv, argument => argument.EndsWith("vault.dll", StringComparison.Ordinal));
                Assert.DoesNotContain(argv, argument => argument.Contains(key, StringComparison.Ordinal));

                using Process kill = Process.Start("kill", ["-TERM", process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)])!;
                await kill.WaitForExitAsync();
            });

        Assert.Equal(115, run.ExitCode);
        Assert.Empty(run.Stdout);
        Assert.Contains("interrupted", run.Stderr, StringComparison.Ordinal);
    }

    /// <summary>
    /// The real process, run as a script runs it: the child writes to the
    /// CLI's own stdout, which is a pipe here, so the streams are inherited;
    /// the child sees the value and not the key; and no file under the CLI's
    /// temporary directory holds the value. Linux only, where the origin can
    /// be made trusted.
    /// </summary>
    [LinuxFact]
    public async Task ARunInheritsTheStreamsAndLeavesNoFile()
    {
        const string value = "process-run-value-41d";
        await using TrustedOrigin origin = await TrustedOrigin.StartAsync(value);

        ProcessRun run = await ProcessRun.StartAsync(
            origin.Environment,
            [
                "run", "--secret", $"DB_PASSWORD={CliHarness.EntryId:D}/Password", "--",
                "sh", "-c", "printf '%s %s' \"${#DB_PASSWORD}\" \"${VAULT_AGENT_KEY:-none}\"; exit 3",
            ]);

        Assert.True(run.ExitCode == 3, run.Stderr);
        Assert.Equal($"{value.Length} none", Encoding.UTF8.GetString(run.Stdout));
        Assert.Empty(run.Stderr);
        Assert.DoesNotContain(run.Arguments, argument => argument.Contains(value, StringComparison.Ordinal));
        foreach (string file in run.TemporaryFiles)
        {
            Assert.DoesNotContain(value, await File.ReadAllTextAsync(file), StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Each signal sent to the CLI while its child runs reaches the child
    /// exactly once, and the CLI exits with the child's status only once the
    /// child has exited. The CLI is started under <c>setsid</c>, in a session
    /// with no controlling terminal, so <c>SIGINT</c> and <c>SIGQUIT</c> are
    /// forwarded too, whatever terminal the test host itself has.
    /// </summary>
    [LinuxTheory]
    [InlineData("TERM", "SIGTERM")]
    [InlineData("INT", "SIGINT")]
    [InlineData("HUP", "SIGHUP")]
    [InlineData("QUIT", "SIGQUIT")]
    public async Task ASignalToTheCliReachesTheChild(string signal, string recorded)
    {
        await using TrustedOrigin origin = await TrustedOrigin.StartAsync("signal-value");
        using RunHarness files = new();
        Dictionary<string, string> environment = new(origin.Environment, StringComparer.Ordinal)
        {
            [TestChild.ReportVariable] = files.ReportPath,
            [TestChild.WaitVariable] = "1",
            [TestChild.ExitVariable] = "7",
        };

        ProcessRun run = await ProcessRun.StartAsync(
            environment,
            ["run", "--secret", $"DB_PASSWORD={CliHarness.EntryId:D}/Password", "--", .. RunHarness.Child()],
            launcher: "setsid",
            whileRunning: async process =>
            {
                Stopwatch waited = Stopwatch.StartNew();
                while (ChildReport.Read(files.ReportPath)?.Events.Contains("ready") != true
                    && waited.Elapsed < TimeSpan.FromSeconds(30))
                {
                    await Task.Delay(50);
                }

                Assert.False(process.HasExited, "The CLI exited before its child.");
                using Process kill = Process.Start("kill", [$"-{signal}", process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)])!;
                await kill.WaitForExitAsync();
            });

        Assert.True(run.ExitCode == 7, run.Stderr);
        Assert.Empty(run.Stderr);
        Assert.Equal(["ready", "signal " + recorded], ChildReport.Read(files.ReportPath)!.Events);
    }

    /// <summary>
    /// Started with <c>SIGHUP</c> ignored, as <c>nohup</c> starts it, the CLI
    /// leaves it ignored: a hangup sent to it neither ends it nor reaches the
    /// child, which inherits the ignored disposition, and a later
    /// <c>SIGTERM</c> is still forwarded. <c>SIGPIPE</c>, which the runtime
    /// keeps from ending the CLI, reaches the child not ignored.
    /// </summary>
    [LinuxFact]
    public async Task AnIgnoredHangupStaysIgnored()
    {
        await using TrustedOrigin origin = await TrustedOrigin.StartAsync("nohup-value");
        using RunHarness files = new();
        Dictionary<string, string> environment = new(origin.Environment, StringComparer.Ordinal)
        {
            [TestChild.ReportVariable] = files.ReportPath,
            [TestChild.WaitVariable] = "1",
            [TestChild.ExitVariable] = "7",
        };
        string cliMasks = "unread";

        ProcessRun run = await ProcessRun.StartAsync(
            environment,
            ["-c", "trap '' HUP; exec \"$0\" \"$@\"", RunHarness.DotnetHost(), Path.Combine(AppContext.BaseDirectory, "vault.dll"),
                "run", "--secret", $"DB_PASSWORD={CliHarness.EntryId:D}/Password", "--", .. RunHarness.Child()],
            launcher: "sh",
            hostless: true,
            whileRunning: async process =>
            {
                Stopwatch waited = Stopwatch.StartNew();
                while (ChildReport.Read(files.ReportPath)?.Events.Contains("ready") != true
                    && waited.Elapsed < TimeSpan.FromSeconds(30))
                {
                    await Task.Delay(50);
                }

                string id = process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
                cliMasks = SignalMasks($"/proc/{id}/status");
                using (Process hangup = Process.Start("kill", ["-HUP", id])!)
                {
                    await hangup.WaitForExitAsync();
                }

                await Task.Delay(1500);
                Assert.False(process.HasExited, "A hangup the CLI was started ignoring ended it.");
                using Process term = Process.Start("kill", ["-TERM", id])!;
                await term.WaitForExitAsync();
            });

        Assert.True(run.ExitCode == 7, run.Stderr);
        ChildReport child = ChildReport.Read(files.ReportPath)!;
        Assert.Equal(["ready", "signal SIGTERM"], child.Events);
        string mask = child.IgnoredSignals!;
        ulong ignored = ulong.Parse(mask, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
        Assert.True((ignored & 1) != 0, "The child did not inherit SIGHUP ignored: SigIgn " + mask);

        // SIGPIPE is bit 13, mask 0x1000. The runtime keeps the CLI from
        // dying on a closed pipe, and that must not reach the child, or
        // `yes | head -1` under the CLI would print write errors.
        Assert.True(
            (ignored & 0x1000) == 0,
            $"The child inherited SIGPIPE ignored: SigIgn {mask}; the CLI's {cliMasks}; this test host's {SignalMasks("/proc/self/status")}");
    }

    /// <summary>The <c>SigIgn</c> and <c>SigCgt</c> lines of a status file, for a failure message.</summary>
    private static string SignalMasks(string status)
    {
        try
        {
            return string.Join(", ", File.ReadLines(status)
                .Where(line => line.StartsWith("SigIgn:", StringComparison.Ordinal) || line.StartsWith("SigCgt:", StringComparison.Ordinal))
                .Select(line => line.Replace("\t", " ", StringComparison.Ordinal)));
        }
        catch (IOException exception)
        {
            return "unread (" + exception.GetType().Name + ")";
        }
    }

    /// <summary>
    /// Every signal the CLI handles, sent while <c>vault run</c> is still
    /// waiting on a server that never answers, exits 115 and starts no child.
    /// </summary>
    [LinuxTheory]
    [InlineData("TERM")]
    [InlineData("INT")]
    [InlineData("QUIT")]
    [InlineData("HUP")]
    public async Task ASignalBeforeTheChildStartsExits115(string signal)
    {
        using QuietListener silent = new();
        using RunHarness files = new();
        Dictionary<string, string> environment = Environment(CliHarness.IssuedKey(), $"https://127.0.0.1:{silent.Port}");
        environment[TestChild.ReportVariable] = files.ReportPath;

        ProcessRun run = await ProcessRun.StartAsync(
            environment,
            ["run", "--secret", $"DB_PASSWORD={CliHarness.EntryId:D}/Password", "--", .. RunHarness.Child()],
            async process =>
            {
                Stopwatch waited = Stopwatch.StartNew();
                while (!silent.WasConnected && waited.Elapsed < TimeSpan.FromSeconds(20))
                {
                    await Task.Delay(50);
                }

                Assert.True(silent.WasConnected, "The CLI never connected.");
                using Process kill = Process.Start("kill", [$"-{signal}", process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)])!;
                await kill.WaitForExitAsync();
            });

        Assert.True(run.ExitCode == 115, run.Stderr);
        Assert.Empty(run.Stdout);
        Assert.Null(ChildReport.Read(files.ReportPath));
    }

    /// <summary>
    /// Under a terminal, a Ctrl+C typed there reaches every process in the
    /// foreground group, the child included, so the CLI does not send a
    /// second copy: the child records exactly one <c>SIGINT</c>, and the CLI
    /// exits with its status. <c>script</c> gives the run a terminal of its
    /// own, with the CLI as its session leader, and the Ctrl+C is typed into it.
    /// </summary>
    [LinuxFact]
    public async Task ACtrlCAtATerminalReachesTheChildOnce()
    {
        await using TrustedOrigin origin = await TrustedOrigin.StartAsync("terminal-value");
        using RunHarness files = new();
        string[] child = RunHarness.Child();
        string command = string.Join(' ', new[]
        {
            RunHarness.DotnetHost(), Path.Combine(AppContext.BaseDirectory, "vault.dll"), "run", "--secret",
            $"DB_PASSWORD={CliHarness.EntryId:D}/Password", "--",
        }.Concat(child).Select(Quote));
        ProcessStartInfo start = new("script")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string argument in new[] { "-q", "-e", "-c", "exec " + command, "/dev/null" })
        {
            start.ArgumentList.Add(argument);
        }

        foreach ((string name, string value) in origin.Environment)
        {
            start.Environment[name] = value;
        }

        start.Environment.Remove(CliCredential.KeyFileVariable);
        start.Environment.Remove(CliCredential.KeyCredentialVariable);
        start.Environment[TestChild.ReportVariable] = files.ReportPath;
        start.Environment[TestChild.WaitVariable] = "1";
        start.Environment[TestChild.ExitVariable] = "7";

        using Process script = Process.Start(start)!;
        Task<string> stdout = script.StandardOutput.ReadToEndAsync();
        Task<string> stderr = script.StandardError.ReadToEndAsync();
        Stopwatch waited = Stopwatch.StartNew();
        while (ChildReport.Read(files.ReportPath)?.Events.Contains("ready") != true
            && waited.Elapsed < TimeSpan.FromSeconds(30))
        {
            await Task.Delay(50);
        }

        await script.StandardInput.WriteAsync('\u0003');
        await script.StandardInput.FlushAsync();
        try
        {
            await script.WaitForExitAsync().WaitAsync(ProcessLimit);
        }
        finally
        {
            if (!script.HasExited)
            {
                script.Kill(entireProcessTree: true);
            }
        }

        string output = await stdout;
        Assert.True(
            ChildReport.Read(files.ReportPath)!.Events.SequenceEqual(["ready", "signal SIGINT"]),
            $"events: {string.Join(", ", ChildReport.Read(files.ReportPath)!.Events)}; output: {output}; {await stderr}");
        Assert.Equal(7, script.ExitCode);
    }

    private static string Quote(string argument)
    {
        return "'" + argument.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }

    private static Dictionary<string, string> Environment(string key, string url)
    {
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [CliCredential.KeyVariable] = key,
            [CliEndpoint.Variable] = url,
        };
    }

    private static Dictionary<string, string> With(
        Dictionary<string, string> environment,
        (string Name, string Value) extra)
    {
        environment[extra.Name] = extra.Value;
        return environment;
    }

    private sealed record ProcessRun(
        int ExitCode,
        byte[] Stdout,
        string Stderr,
        string[] Arguments,
        string[] TemporaryFiles)
    {
        /// <summary>
        /// The variables the runtime itself needs to start and to open a
        /// socket. Nothing else is inherited, so no proxy or credential
        /// variable from the test host reaches the child.
        /// </summary>
        private static readonly string[] Inherited =
            ["PATH", "SystemRoot", "windir", "SystemDrive", "HOME", "USERPROFILE", "DOTNET_ROOT"];

        public static async Task<ProcessRun> StartAsync(
            Dictionary<string, string> environment,
            string[] arguments,
            Func<Process, Task>? whileRunning = null,
            string? launcher = null,
            bool hostless = false)
        {
            using TemporaryDirectory temporary = new();
            ProcessStartInfo start = new(launcher ?? DotnetHost())
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            if (launcher is not null && !hostless)
            {
                // A launcher that execs the CLI in place, such as setsid,
                // so the process the test signals is the CLI itself.
                start.ArgumentList.Add(DotnetHost());
            }

            if (!hostless)
            {
                // Hostless: the arguments start the CLI themselves, as a
                // shell that execs it does.
                start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "vault.dll"));
            }
            foreach (string argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }

            start.Environment.Clear();
            foreach (string name in Inherited)
            {
                if (System.Environment.GetEnvironmentVariable(name) is string value)
                {
                    start.Environment[name] = value;
                }
            }

            start.Environment["TMPDIR"] = temporary.Path;
            start.Environment["TMP"] = temporary.Path;
            start.Environment["TEMP"] = temporary.Path;
            foreach ((string name, string value) in environment)
            {
                start.Environment[name] = value;
            }

            using Process process = Process.Start(start)!;
            using MemoryStream stdout = new();
            Task copying = process.StandardOutput.BaseStream.CopyToAsync(stdout);
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            try
            {
                if (whileRunning is not null)
                {
                    await whileRunning(process);
                }

                await process.WaitForExitAsync().WaitAsync(ProcessLimit);
                await Task.WhenAll(copying, stderr).WaitAsync(ProcessLimit);
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }

            return new ProcessRun(
                process.ExitCode,
                stdout.ToArray(),
                await stderr,
                [.. start.ArgumentList],
                temporary.NonEmptyFiles());
        }

        private static string DotnetHost()
        {
            if (System.Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host
                && File.Exists(host))
            {
                return host;
            }

            string executable = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
            if (System.Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } root
                && File.Exists(Path.Combine(root, executable)))
            {
                return Path.Combine(root, executable);
            }

            return executable;
        }
    }

    /// <summary>
    /// A TLS origin that answers every field read with one value, made
    /// trusted for the CLI process through <c>SSL_CERT_FILE</c>, with the
    /// environment that points the CLI at it with a valid key.
    /// </summary>
    private sealed class TrustedOrigin : IAsyncDisposable
    {
        private readonly X509Certificate2 certificate;
        private readonly TlsServer server;
        private readonly TemporaryDirectory anchors;

        private TrustedOrigin(X509Certificate2 certificate, TlsServer server, TemporaryDirectory anchors, Dictionary<string, string> environment)
        {
            this.certificate = certificate;
            this.server = server;
            this.anchors = anchors;
            Environment = environment;
        }

        public Dictionary<string, string> Environment { get; }

        public static async Task<TrustedOrigin> StartAsync(string value)
        {
            X509Certificate2 certificate = TestCertificates.CreateServerCertificate();
            TlsServer server = new(certificate, _ => TlsServer.Json(Json.Field(value)));
            TemporaryDirectory anchors = new();
            string pem = Path.Combine(anchors.Path, "anchor.pem");
            await File.WriteAllTextAsync(pem, TestCertificates.Pem(certificate));
            return new TrustedOrigin(certificate, server, anchors, new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [CliEndpoint.Variable] = server.Origin,
                [CliCredential.KeyVariable] = CliHarness.IssuedKey(),
                ["SSL_CERT_FILE"] = pem,
                ["SSL_CERT_DIR"] = anchors.Path,
            });
        }

        public async ValueTask DisposeAsync()
        {
            await server.DisposeAsync();
            anchors.Dispose();
            certificate.Dispose();
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = Directory.CreateTempSubdirectory("vault-cli-238-").FullName;
        }

        public string Path { get; }

        /// <summary>
        /// Every file left with content. A socket or a pipe the runtime opens
        /// for diagnostics has no length and is not read, because reading a
        /// pipe with no writer would block.
        /// </summary>
        public string[] NonEmptyFiles()
        {
            return [.. Directory
                .EnumerateFiles(Path, "*", SearchOption.AllDirectories)
                .Where(file => new FileInfo(file).Length > 0)];
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
                // A runtime socket still closing can hold the directory for a
                // moment; the system's own cleanup takes it from there.
            }
        }
    }
}
