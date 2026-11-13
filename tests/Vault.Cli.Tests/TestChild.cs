using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Vault.Cli.Tests;

/// <summary>
/// The child <c>vault run</c> starts in these tests: this test assembly,
/// run as <c>dotnet Vault.Cli.Tests.dll child [args...]</c>. It writes what it
/// was given to the file <see cref="ReportVariable"/> names, then exits with
/// the status <see cref="ExitVariable"/> asks for.
/// </summary>
/// <remarks>
/// The report holds one line per fact, each part base64 so no argument or
/// value can break the format: <c>pid</c>, each <c>arg</c>, each <c>env</c>
/// variable as .NET reads it, and on Linux each <c>proc</c> variable as
/// <c>/proc/self/environ</c> holds it. With <see cref="WaitVariable"/> set it
/// then writes <c>ready</c> and waits for <c>SIGTERM</c>, <c>SIGINT</c>, <c>SIGHUP</c>, or <c>SIGQUIT</c>,
/// recording every one that arrives, for a second more after the first, so
/// a signal delivered twice shows twice. With <see cref="KillVariable"/> set it kills
/// itself, which on Linux is <c>SIGKILL</c>.
/// </remarks>
internal static class TestChild
{
    public const string Marker = "child";

    public const string ReportVariable = "VAULT_TEST_CHILD_REPORT";

    public const string ExitVariable = "VAULT_TEST_CHILD_EXIT";

    public const string WaitVariable = "VAULT_TEST_CHILD_WAIT";

    public const string KillVariable = "VAULT_TEST_CHILD_KILL";

    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(60);

    public static int Main(string[] args)
    {
        if (args is not [Marker, ..] || Environment.GetEnvironmentVariable(ReportVariable) is not { Length: > 0 } report)
        {
            return 2;
        }

        StringBuilder lines = new();
        lines.Append("pid ").Append(Environment.ProcessId.ToString(CultureInfo.InvariantCulture)).Append('\n');
        foreach (string argument in args.Skip(1))
        {
            lines.Append("arg ").Append(Encode(argument)).Append('\n');
        }

        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            lines.Append("env ").Append(Encode((string)entry.Key)).Append(' ')
                .Append(Encode((string?)entry.Value ?? string.Empty)).Append('\n');
        }

        if (OperatingSystem.IsLinux())
        {
            string ignored = File.ReadLines("/proc/self/status").First(line => line.StartsWith("SigIgn:", StringComparison.Ordinal));
            lines.Append("sigign ").Append(ignored["SigIgn:".Length..].Trim()).Append('\n');
            foreach (string variable in Encoding.UTF8.GetString(File.ReadAllBytes("/proc/self/environ"))
                .Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                int equals = variable.IndexOf('=', StringComparison.Ordinal);
                lines.Append("proc ").Append(Encode(variable[..equals])).Append(' ')
                    .Append(Encode(variable[(equals + 1)..])).Append('\n');
            }
        }

        File.AppendAllText(report, lines.ToString());
        int status = int.Parse(Environment.GetEnvironmentVariable(ExitVariable) ?? "0", CultureInfo.InvariantCulture);
        if (Environment.GetEnvironmentVariable(KillVariable) == "1")
        {
            using Process self = Process.GetCurrentProcess();
            self.Kill();
        }

        if (Environment.GetEnvironmentVariable(WaitVariable) == "1")
        {
            using ManualResetEventSlim signalled = new();
            using PosixSignalRegistration term = Record(PosixSignal.SIGTERM, "SIGTERM", report, signalled);
            using PosixSignalRegistration interrupt = Record(PosixSignal.SIGINT, "SIGINT", report, signalled);
            using PosixSignalRegistration hangup = Record(PosixSignal.SIGHUP, "SIGHUP", report, signalled);
            using PosixSignalRegistration quit = Record(PosixSignal.SIGQUIT, "SIGQUIT", report, signalled);
            File.AppendAllText(report, "ready\n");
            if (!signalled.Wait(WaitLimit))
            {
                File.AppendAllText(report, "timeout\n");
                return 98;
            }

            Thread.Sleep(TimeSpan.FromSeconds(1));
        }

        return status;
    }

    public static string Encode(string text)
    {
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
    }

    public static string Decode(string text)
    {
        return Encoding.UTF8.GetString(Convert.FromBase64String(text));
    }

    private static PosixSignalRegistration Record(
        PosixSignal signal,
        string name,
        string report,
        ManualResetEventSlim signalled)
    {
        return PosixSignalRegistration.Create(signal, context =>
        {
            context.Cancel = true;
            File.AppendAllText(report, "signal " + name + "\n");
            signalled.Set();
        });
    }
}

/// <summary>
/// What the test child reported, or nothing when it never ran.
/// </summary>
internal sealed record ChildReport(
    int ProcessId,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> Environment,
    IReadOnlyDictionary<string, string> ProcEnvironment,
    IReadOnlyList<string> Events,
    string? IgnoredSignals = null)
{
    public static ChildReport? Read(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        int processId = 0;
        List<string> arguments = [];
        Dictionary<string, string> environment = new(ChildEnvironment.PlatformNames);
        Dictionary<string, string> proc = new(StringComparer.Ordinal);
        List<string> events = [];
        string? ignored = null;
        // Read while the child may still be appending: on Windows a reader
        // that does not share write access fails, and fails the child's
        // next append, so both sides would see a broken report.
        string text;
        using (FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (StreamReader reader = new(stream))
        {
            text = reader.ReadToEnd();
        }

        // A line still being written is left for the next read.
        text = text[..(text.LastIndexOf('\n') + 1)];

        foreach (string line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = line.Split(' ');
            switch (parts[0])
            {
                case "pid":
                    processId = int.Parse(parts[1], CultureInfo.InvariantCulture);
                    break;
                case "arg":
                    arguments.Add(parts.Length > 1 ? TestChild.Decode(parts[1]) : string.Empty);
                    break;
                case "env":
                    environment[TestChild.Decode(parts[1])] = TestChild.Decode(parts[2]);
                    break;
                case "sigign":
                    ignored = parts[1];
                    break;
                case "proc":
                    proc[TestChild.Decode(parts[1])] = TestChild.Decode(parts[2]);
                    break;
                default:
                    events.Add(line);
                    break;
            }
        }

        return new ChildReport(processId, arguments, environment, proc, events, ignored);
    }
}
