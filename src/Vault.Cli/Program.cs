using System.Runtime.InteropServices;

namespace Vault.Cli;

/// <summary>
/// The process entry point: real streams, the real environment, the real
/// handler, file system, credential store, and clock, and the signal
/// handlers that raise <see cref="CliInterrupt"/>.
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        try
        {
            using CliInterrupt interrupt = new();
            using PosixSignalRegistration? sigint = OnSignal(PosixSignal.SIGINT, interrupt);
            using PosixSignalRegistration? sigterm = OnSignal(PosixSignal.SIGTERM, interrupt);
            using PosixSignalRegistration? sigquit = OnSignal(PosixSignal.SIGQUIT, interrupt);
            using PosixSignalRegistration? sighup = OperatingSystem.IsWindows()
                ? null
                : OnSignal(PosixSignal.SIGHUP, interrupt);
            await using Stream stdout = Console.OpenStandardOutput();
            return await VaultCli.RunAsync(new CliInvocation(
                args,
                Environment.GetEnvironmentVariable,
                stdout,
                Console.Error,
                interrupt,
                CliTransport.CreateHandler,
                CliTransport.Timeout,
                KeyFileSystem.Platform,
                CredentialStore.Platform,
                TimeProvider.System,
                StdoutIsTerminal: !Console.IsOutputRedirected,
                OpenStdin: Console.OpenStandardInput,
                StdinIsTerminal: !Console.IsInputRedirected,
                ReadEnvironment: ChildEnvironment.Current,
                Launcher: ChildLauncher.Platform,
                WorkingDirectory: Environment.CurrentDirectory));
        }
#pragma warning disable CA1031 // Even a failure setting up the streams exits 117, not with a runtime crash status.
        catch (Exception exception)
        {
            try
            {
                Console.Error.Write($"vault: internal error ({exception.GetType().Name})\n");
            }
            catch (Exception)
            {
                // Stderr itself is what failed; the exit code still says so.
            }

            return (int)CliExitCode.Internal;
        }
#pragma warning restore CA1031
    }

    /// <summary>
    /// Ctrl+C, <c>SIGTERM</c>, <c>SIGQUIT</c> (Ctrl+Break on Windows), and
    /// on POSIX <c>SIGHUP</c> cancel the run rather than kill the process, so
    /// it exits 115 on its own terms with nothing on stdout. Once
    /// <c>vault run</c> has started its child, they are the child's instead,
    /// and the CLI stays until the child exits. On Windows <c>SIGTERM</c> is
    /// a log-off or a shutdown, after which Windows ends the process as soon
    /// as the handler returns, whatever it asked; there is no SIGHUP handler
    /// there, because a closing console is the same. A signal the CLI was
    /// started with ignored, as <c>nohup</c> ignores <c>SIGHUP</c> and a shell
    /// ignores <c>SIGINT</c> for a background job, is left ignored, so the
    /// child inherits that too.
    /// </summary>
    private static PosixSignalRegistration? OnSignal(PosixSignal signal, CliInterrupt interrupt)
    {
        if (StartedIgnoring(signal))
        {
            return null;
        }

        try
        {
            return PosixSignalRegistration.Create(signal, context =>
            {
                context.Cancel = true;
                interrupt.Raise(signal);
            });
        }
        catch (PlatformNotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether the signal is ignored in this process, read from the
    /// <c>SigIgn</c> mask Linux publishes, before any handler is installed.
    /// Elsewhere nothing is read, and the signal is handled.
    /// </summary>
    private static bool StartedIgnoring(PosixSignal signal)
    {
        int number = signal switch
        {
            PosixSignal.SIGHUP => 1,
            PosixSignal.SIGINT => 2,
            PosixSignal.SIGQUIT => 3,
            PosixSignal.SIGTERM => 15,
            _ => 0,
        };
        if (!OperatingSystem.IsLinux() || number == 0)
        {
            return false;
        }

        try
        {
            foreach (string line in File.ReadLines("/proc/self/status"))
            {
                if (line.StartsWith("SigIgn:", StringComparison.Ordinal))
                {
                    ulong mask = ulong.Parse(line["SigIgn:".Length..].Trim(), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
                    return (mask & (1UL << (number - 1))) != 0;
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        catch (FormatException)
        {
        }

        return false;
    }
}
