using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Vault.Cli;

/// <summary>
/// Starts <c>vault run</c>'s child. <see cref="Platform"/> starts a real
/// process; a test wraps it to inject a failure after the start.
/// </summary>
internal abstract class ChildLauncher
{
    public static ChildLauncher Platform { get; } = new ProcessChildLauncher();

    /// <summary>
    /// Starts <paramref name="path"/> with exactly <paramref name="arguments"/>
    /// and exactly <paramref name="environment"/>, inheriting the CLI's stdin,
    /// stdout, stderr, and working directory. Throws
    /// <see cref="Win32Exception"/> when the operating system will not start
    /// it.
    /// </summary>
    public abstract ChildProcess Start(
        string path,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string> environment);
}

/// <summary>A started child.</summary>
internal abstract class ChildProcess : IDisposable
{
    public abstract int Id { get; }

    /// <summary>The child's exit status, once it has exited.</summary>
    public abstract Task<int> WaitForExitAsync();

    /// <summary>
    /// Passes on a signal the CLI received. Called with the interrupt's lock
    /// held, so the child is not disposed while it runs.
    /// </summary>
    public abstract void Forward(PosixSignal signal);

    /// <summary>Kills the child and waits until it has been reaped.</summary>
    public abstract void TerminateAndWait();

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected abstract void Dispose(bool disposing);
}

/// <summary>
/// The child as a <see cref="Process"/>.
/// </summary>
/// <remarks>
/// <para>
/// Arguments go through <see cref="ProcessStartInfo.ArgumentList"/>, never a
/// joined string, so on Windows each is quoted the way the C runtime and
/// <c>CommandLineToArgvW</c> read it back, and on POSIX each is one
/// <c>argv</c> entry as given. No stream is redirected, so the child shares
/// the CLI's terminal, pipes, and files.
/// </para>
/// <para>
/// Forwarding: on POSIX, <c>SIGTERM</c> is always sent on, and so are
/// <c>SIGINT</c>, <c>SIGQUIT</c>, and <c>SIGHUP</c> unless the CLI is in the
/// foreground process group of its controlling terminal. There, a Ctrl+C or a
/// Ctrl+Backslash typed at the terminal has already reached the child, which
/// shares that group, and a second copy would land in the child's own handler
/// for the first. A real hangup takes the terminal away before the CLI
/// handles it, so it is forwarded, and the child can receive it twice. On Windows the console delivers Ctrl+C and
/// Ctrl+Break to every process attached to it, the child included, so
/// nothing is sent on; the CLI only keeps itself alive until the child exits.
/// A closing console, a log-off, or a shutdown ends the CLI as soon as its
/// handler returns, and the child receives the same event on its own.
/// </para>
/// <para>
/// <c>SIGPIPE</c>: the .NET runtime ignores it in the CLI, so that a write to
/// a closed pipe or socket fails instead of ending the process, and an
/// ignored signal survives <c>exec</c>. Started that way, <c>yes | head -1</c>
/// would print write errors and a pipeline would not stop when its reader
/// did. On POSIX the CLI therefore sets an ignored <c>SIGPIPE</c> to its
/// default action for the moment of the start and ignores it again once the
/// child has been started, so the child starts with the default, as Python's
/// <c>subprocess</c> starts a child by default. In that moment the CLI
/// writes to no pipe, and its sockets never raise the signal.
/// </para>
/// </remarks>
internal sealed partial class ProcessChildLauncher : ChildLauncher
{
    private const string LibC = "libc";

    /// <summary><c>SIGPIPE</c>, 13 on Linux and macOS alike.</summary>
    private const int BrokenPipe = 13;

    /// <summary><c>SIG_DFL</c>.</summary>
    private const nint DefaultAction = 0;

    /// <summary><c>SIG_IGN</c>.</summary>
    private const nint IgnoreAction = 1;

    /// <summary><c>SIG_ERR</c>.</summary>
    private const nint SignalError = -1;

    /// <summary>
    /// Room for a <c>struct sigaction</c>, which is 152 bytes on 64-bit
    /// glibc and smaller on macOS and musl.
    /// </summary>
    private const int SigactionSize = 512;

    /// <summary>
    /// One start at a time changes the process-wide disposition. Another
    /// start in the same process that must see the disposition as it is,
    /// such as a test's plain <see cref="Process.Start(ProcessStartInfo)"/>,
    /// takes it too.
    /// </summary>
    internal static Lock StartGate { get; } = new();

    public override ChildProcess Start(
        string path,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string> environment)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(environment);
        ProcessStartInfo start = new(path)
        {
            UseShellExecute = false,
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment.Clear();
        foreach ((string name, string value) in environment)
        {
            start.Environment[name] = value;
        }

        try
        {
            return new ProcessChild(StartWithDefaultBrokenPipe(start)
                ?? throw new CliFailure("the operating system started no process"));
        }
        finally
        {
            // Hygiene, not a control: the copy the start information held.
            start.Environment.Clear();
        }
    }

    /// <summary>
    /// Starts the process with <c>SIGPIPE</c> at its default action for the
    /// child, restoring the CLI's own disposition once it has started. On
    /// Windows there is no such signal, and the start is plain.
    /// </summary>
    private static Process? StartWithDefaultBrokenPipe(ProcessStartInfo start)
    {
        if (OperatingSystem.IsWindows())
        {
            return Process.Start(start);
        }

        lock (StartGate)
        {
            // Only an ignored SIGPIPE is changed. A default one is inherited
            // as it is, and a handler is reset to the default in the child by
            // the runtime itself; neither is touched, so no handler's flags
            // are lost by a restore through signal().
            if (!BrokenPipeIgnored() || Signal(BrokenPipe, DefaultAction) == SignalError)
            {
                return Process.Start(start);
            }

            try
            {
                return Process.Start(start);
            }
            finally
            {
                _ = Signal(BrokenPipe, IgnoreAction);
            }
        }
    }

    /// <summary>
    /// Whether <c>SIGPIPE</c> is ignored in this process, read with
    /// <c>sigaction</c>, whose handler is the structure's first member on
    /// Linux and macOS alike.
    /// </summary>
    private static bool BrokenPipeIgnored()
    {
        nint action = Marshal.AllocHGlobal(SigactionSize);
        try
        {
            return SignalAction(BrokenPipe, 0, action) == 0 && Marshal.ReadIntPtr(action) == IgnoreAction;
        }
        finally
        {
            Marshal.FreeHGlobal(action);
        }
    }

    [LibraryImport(LibC, EntryPoint = "signal")]
    private static partial nint Signal(int signal, nint handler);

    [LibraryImport(LibC, EntryPoint = "sigaction")]
    private static partial int SignalAction(int signal, nint action, nint previous);

    [LibraryImport(LibC, EntryPoint = "kill", SetLastError = true)]
    private static partial int Kill(int process, int signal);

    [LibraryImport(LibC, EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Open(string path, int flags);

    [LibraryImport(LibC, EntryPoint = "close")]
    private static partial int Close(int descriptor);

    [LibraryImport(LibC, EntryPoint = "tcgetpgrp")]
    private static partial int TerminalProcessGroup(int descriptor);

    [LibraryImport(LibC, EntryPoint = "getpgrp")]
    private static partial int ProcessGroup();

    /// <summary>
    /// Whether this process is in the foreground process group of its
    /// controlling terminal, so the terminal's own <c>SIGINT</c> reaches
    /// every process in the group. With no controlling terminal it is not.
    /// </summary>
    private static bool InTerminalForeground()
    {
        // O_RDONLY. /dev/tty names the terminal this process already has, so
        // opening it never acquires one.
        int terminal = Open("/dev/tty", 0);
        if (terminal < 0)
        {
            return false;
        }

        try
        {
            int foreground = TerminalProcessGroup(terminal);
            return foreground > 0 && foreground == ProcessGroup();
        }
        finally
        {
            _ = Close(terminal);
        }
    }

    /// <summary>
    /// The POSIX signal number, which Linux and macOS share for these four.
    /// </summary>
    private static int? Number(PosixSignal signal)
    {
        return signal switch
        {
            PosixSignal.SIGHUP => 1,
            PosixSignal.SIGINT => 2,
            PosixSignal.SIGQUIT => 3,
            PosixSignal.SIGTERM => 15,
            _ => null,
        };
    }

    /// <summary>
    /// The signals a terminal sends its whole foreground process group.
    /// </summary>
    private static bool FromTerminal(PosixSignal signal)
    {
        return signal is PosixSignal.SIGINT or PosixSignal.SIGQUIT or PosixSignal.SIGHUP;
    }

    private sealed class ProcessChild(Process process) : ChildProcess
    {
        public override int Id => process.Id;

        public override async Task<int> WaitForExitAsync()
        {
            await process.WaitForExitAsync(CancellationToken.None);
            return process.ExitCode;
        }

        public override void Forward(PosixSignal signal)
        {
            if (OperatingSystem.IsWindows() || process.HasExited || Number(signal) is not int number)
            {
                return;
            }

            if (FromTerminal(signal) && InTerminalForeground())
            {
                return;
            }

            _ = Kill(process.Id, number);
        }

        public override void TerminateAndWait()
        {
            try
            {
                process.Kill();
            }
            catch (InvalidOperationException)
            {
                // It had already exited.
            }

            process.WaitForExit();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                process.Dispose();
            }
        }
    }
}
