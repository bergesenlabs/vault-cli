using System.Runtime.InteropServices;

namespace Vault.Cli.Tests;

/// <summary>
/// Whether this process is in the foreground process group of a controlling
/// terminal, by the same test the launcher makes before forwarding
/// <c>SIGINT</c> or <c>SIGQUIT</c>, so a test that expects either to be
/// forwarded can tell when the platform's own rule says it is not.
/// </summary>
internal static partial class TerminalProbe
{
    private const string LibC = "libc";

    public static bool InForeground()
    {
        if (OperatingSystem.IsWindows())
        {
            return false;
        }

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

    [LibraryImport(LibC, EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Open(string path, int flags);

    [LibraryImport(LibC, EntryPoint = "close")]
    private static partial int Close(int descriptor);

    [LibraryImport(LibC, EntryPoint = "tcgetpgrp")]
    private static partial int TerminalProcessGroup(int descriptor);

    [LibraryImport(LibC, EntryPoint = "getpgrp")]
    private static partial int ProcessGroup();
}
