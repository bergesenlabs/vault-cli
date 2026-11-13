using System.ComponentModel;
using System.Globalization;
using System.Security.Cryptography;

namespace Vault.Cli;

/// <summary>
/// What <c>vault run</c> settled before any request: the references, the
/// child's environment without its values, and the file to start with its
/// arguments.
/// </summary>
internal sealed record RunPlan(
    IReadOnlyList<RunSecret> Secrets,
    IReadOnlyList<EntryReference> References,
    Dictionary<string, string> Environment,
    ResolvedCommand Command,
    IReadOnlyList<string> Arguments);

/// <summary>
/// <c>vault run</c>: resolve every reference, start the child with the
/// values in its environment and nowhere else, wait for it, and exit with its
/// status (ADR 0015, "Environment-variable injection" and "Exit codes").
/// </summary>
/// <remarks>
/// <para>
/// Everything that can refuse the run without a request does so first: the
/// references and names (100), the command (114), and an interactive shell
/// (113). Then each value is read, one field read per value, through the run's
/// one session and its one rate-limit budget. If any read fails, no child
/// starts and the run exits with that failure's code.
/// </para>
/// <para>
/// Once the child has started, the CLI's only jobs are to pass signals on and
/// to wait, and it does not exit before the child does on any signal it
/// handles. A signal it does not handle that ends a process, a kill it cannot
/// catch, and on Windows a closing console, a log-off, or a shutdown end it
/// whatever it asks. A failure the CLI did not
/// anticipate after the start kills the child, waits until it has been
/// reaped, and exits 117.
/// </para>
/// </remarks>
internal static class ChildRun
{
    /// <summary>The first and last codes the CLI reserves, 100 to 125.</summary>
    private const int ReservedFirst = (int)CliExitCode.Usage;

    private const int ReservedLast = (int)CliExitCode.ChildStatusFolded;

    public static RunPlan Prepare(CliInvocation invocation, CliArguments arguments)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(arguments);
        IReadOnlyList<RunSecret> secrets = arguments.Secrets!;
        List<EntryReference> references = [];
        foreach (RunSecret secret in secrets)
        {
            if (!EntryReference.TryParse(secret.Reference, totp: false, out EntryReference? reference, out string? error))
            {
                throw new CliFailure(
                    CliExitCode.Usage,
                    $"{CliArguments.SecretOption} {secret.Position}: {error ?? "the reference could not be read"}");
            }

            try
            {
                VaultCli.RequireSearchableTitle(reference!);
            }
            catch (CliFailure failure)
            {
                throw new CliFailure(failure.Code, $"{CliArguments.SecretOption} {secret.Position}: {failure.Message}");
            }
            references.Add(reference!);
        }

        Dictionary<string, string> parent = new(ChildEnvironment.PlatformNames);
        foreach ((string name, string value) in (invocation.ReadEnvironment ?? ChildEnvironment.Current)())
        {
            parent[name] = value;
        }

        Dictionary<string, string> environment = ChildEnvironment.Inherited(parent, secrets, ChildEnvironment.PlatformNames);
        IReadOnlyList<string> command = arguments.ChildCommand!;
        string workingDirectory = invocation.WorkingDirectory ?? Environment.CurrentDirectory;
        ResolvedCommand resolved = ChildCommand.Resolve(
            command[0],
            name => parent.GetValueOrDefault(name),
            workingDirectory);
        IReadOnlyList<string> childArguments = [.. command.Skip(1)];
        if (!arguments.AllowInteractiveShell
            && InteractiveShell.Refusal(resolved, childArguments, workingDirectory) is string shell)
        {
            throw new CliFailure(
                CliExitCode.InteractiveShellRefused,
                $"the command is the shell {shell} in a form vault run does not allow, which could read commands"
                    + $" from a terminal or stdin and hold the values for every one; give it -c and a command, or a"
                    + $" script file, as docs/cli.md lists under \"Interactive shells\", or pass"
                    + $" {CliArguments.AllowInteractiveShellOption}");
        }

        return new RunPlan(secrets, references, environment, resolved, childArguments);
    }

    /// <summary>
    /// Resolves the values, starts the child, and returns the status the CLI
    /// exits with.
    /// </summary>
    public static async Task<int> RunAsync(RestSession session, RunPlan plan, CliInvocation invocation)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(invocation);
        List<string> values = [];
        ChildProcess? child;
        try
        {
            foreach (EntryReference reference in plan.References)
            {
                Guid entryId = reference.Form == EntryReferenceForm.Id
                    ? reference.EntryId
                    : await NameResolution.ResolveEntryAsync(session, reference);
                byte[] body = await session.GetAsync(RestRequest.FieldUri(session.Origin, entryId, reference.Field!));
                try
                {
                    values.Add(EnvironmentValue(RestBodies.FieldValue(body)));
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(body);
                }
            }

            ChildEnvironment.Place(plan.Environment, plan.Secrets, values);
            ChildLauncher launcher = invocation.Launcher ?? ChildLauncher.Platform;
            try
            {
                child = invocation.Interrupt.StartChild(
                    () => launcher.Start(plan.Command.Path, plan.Arguments, plan.Environment));
            }
            catch (Win32Exception exception)
            {
                throw new CliFailure(
                    CliExitCode.ChildNotStarted,
                    $"the command could not be started (error {exception.NativeErrorCode.ToString(CultureInfo.InvariantCulture)})");
            }
        }
        finally
        {
            // Hygiene, not a control: strings cannot be wiped, and the block
            // the operating system holds is beyond reach.
            values.Clear();
            plan.Environment.Clear();
        }

        if (child is null)
        {
            throw RestRequest.Interrupted();
        }

        using (child)
        {
            int status;
            try
            {
                status = await child.WaitForExitAsync();
            }
#pragma warning disable CA1031 // Whatever failed, a started child is killed and reaped before the CLI exits 117.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                child.TerminateAndWait();
                throw new CliFailure(
                    CliExitCode.Internal,
                    $"internal error after the child started ({exception.GetType().Name}); the child was killed");
            }
            finally
            {
                invocation.Interrupt.ChildExited();
            }

            bool windows = OperatingSystem.IsWindows();
            if (!Folds(status, windows))
            {
                return status;
            }

            Report(invocation.Stderr, FoldMessage(status, windows));
            return ReservedLast;
        }
    }

    /// <summary>
    /// A value an environment variable can carry. A NUL ends a variable in
    /// the block the operating system is handed: on Windows the rest would be
    /// read as variables of its own, past the collision check, and on POSIX
    /// the value would be cut short. Vault does not store one in a text field,
    /// so a value that holds one is a response the CLI cannot use (110), and
    /// no child starts.
    /// </summary>
    private static string EnvironmentValue(string value)
    {
        return value.Contains('\0', StringComparison.Ordinal)
            ? throw new CliFailure(
                CliExitCode.ServerOrProtocol,
                "a value holds a NUL character, which no environment variable can carry, so no child was started")
            : value;
    }

    /// <summary>
    /// Whether a child's status is folded to 125: when it lies from 100 to
    /// 125, and on Windows also when its low byte does, because a POSIX shell
    /// on Windows reduces <c>$?</c> to the low byte (ADR 0015, "Exit codes").
    /// </summary>
    public static bool Folds(int status, bool windows)
    {
        return Reserved(status) || (windows && Reserved(status & 0xFF));
    }

    /// <summary>
    /// The one stderr line a folded status is reported with, carrying the
    /// child's actual status; on Windows a status outside 0 to 255, such as an
    /// <c>NTSTATUS</c>, is also shown in hexadecimal.
    /// </summary>
    public static string FoldMessage(int status, bool windows)
    {
        string actual = status.ToString(CultureInfo.InvariantCulture);
        if (windows && (status < 0 || status > 255))
        {
            actual += " (0x" + unchecked((uint)status).ToString("X8", CultureInfo.InvariantCulture) + ")";
        }

        return $"the child exited with status {actual}, which vault run reports as {ReservedLast}"
            + $" because the CLI reserves {ReservedFirst} to {ReservedLast}";
    }

    private static bool Reserved(int status)
    {
        return status is >= ReservedFirst and <= ReservedLast;
    }

    private static void Report(TextWriter stderr, string message)
    {
        try
        {
            stderr.Write("vault: " + message + "\n");
            stderr.Flush();
        }
        catch (IOException)
        {
            // The exit code still says the status was folded.
        }
    }
}
