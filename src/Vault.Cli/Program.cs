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
    /// there, because a closing console is the same.
    /// </summary>
    private static PosixSignalRegistration? OnSignal(PosixSignal signal, CliInterrupt interrupt)
    {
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
}
