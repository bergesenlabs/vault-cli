using System.Net;
using System.Text;

namespace Vault.Cli;

/// <summary>
/// Everything one run of the CLI reads from and writes to, so a test can
/// drive the whole path with a stub handler, an injected environment, file
/// system, credential store, clock, and timeout, and <c>Program</c> can drive it with the real
/// ones. <see cref="CreateHandler"/> is given the proxy the environment chose,
/// or <see langword="null"/> for none. <see cref="StdoutIsTerminal"/> decides
/// whether a listing is written as a table or as JSON when neither
/// <c>--table</c> nor <c>--json</c> chose. <see cref="OpenStdin"/> opens
/// what <c>--stdin</c> reads, and is called only for <c>--stdin</c>, so a run
/// without it never touches stdin, and <see cref="StdinIsTerminal"/> refuses it when a
/// person would be typing a value into an echoing terminal.
/// <see cref="ReadEnvironment"/>, <see cref="Launcher"/>, and
/// <see cref="WorkingDirectory"/> are what <c>vault run</c> builds its child
/// from, and each defaults to this process's own.
/// </summary>
internal sealed record CliInvocation(
    IReadOnlyList<string> Arguments,
    Func<string, string?> Environment,
    Stream Stdout,
    TextWriter Stderr,
    CliInterrupt Interrupt,
    Func<IWebProxy?, HttpMessageHandler> CreateHandler,
    TimeSpan Timeout,
    KeyFileSystem KeyFiles,
    CredentialStore Credentials,
    TimeProvider Time,
    bool StdoutIsTerminal = false,
    Func<Stream>? OpenStdin = null,
    bool StdinIsTerminal = false,
    Func<IReadOnlyDictionary<string, string>>? ReadEnvironment = null,
    ChildLauncher? Launcher = null,
    string? WorkingDirectory = null);

/// <summary>
/// One run: parse, check, send, and either write the value or the listing, or
/// report why not.
/// </summary>
/// <remarks>
/// <para>
/// The checks run in a fixed order, and each failure stops the run before
/// any later step: the command line, and the reference or the query (100),
/// for <c>vault run</c> its names (100), its command (114), and the
/// interactive-shell rule (113), what a write reads from stdin (100), the endpoint (100, then 103 for
/// <c>http://</c>), the proxy (100), and the credential (101). The token is read only once the endpoint it would go to is known to
/// be HTTPS and the route to it is settled, and the <c>Authorization</c>
/// header is built only after all of them pass.
/// </para>
/// <para>
/// Every failure before the write leaves stdout empty and writes one line to
/// stderr, and the value is written only once the whole response has been
/// read and parsed, so no failure of the request or the response leaves a
/// partial value, and nothing exits 0 with an empty one. An interrupt raised
/// before the write is reported as one, whatever failure it caused. The write
/// is the one step after which nothing can be taken back: if stdout itself
/// fails part way, the run exits 117 and says so.
/// </para>
/// <para>
/// A write is the other: once one has been sent, a failure that does not
/// settle whether the server applied it, a lost connection, an interrupt, or
/// an answer the CLI cannot read, says that it may have been applied, so a
/// script checks before it runs the write again.
/// </para>
/// </remarks>
internal static class VaultCli
{
    private const string DiagnosticPrefix = "vault: ";

    /// <summary>
    /// <c>vault --version</c>, alone, prints <c>vault MAJOR.MINOR.PATCH</c>
    /// and exits 0 before anything else is read: no credential, no endpoint,
    /// and no request. With anything beside it, it is an unknown option (100).
    /// </summary>
    private const string VersionOption = "--version";

    /// <summary>
    /// The JSON reader already refuses a body whose text is not valid
    /// Unicode, as 110, so a value that reaches the write always encodes. The
    /// encoder throws rather than substituting all the same, so a value that
    /// somehow did not would exit 117 instead of printing something other
    /// than the secret.
    /// </summary>
    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    public static async Task<int> RunAsync(CliInvocation invocation)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        RunState state = new();
        byte[] output;
        try
        {
            output = await PrepareAsync(invocation, state);
            if (state.ChildStatus is int status)
            {
                // The child's status, folded where it had to be. A signal
                // after the child started was the child's, not the run's.
                return status;
            }

            if (invocation.Interrupt.IsRaised)
            {
                throw RestRequest.Interrupted();
            }
        }
#pragma warning disable CA1031 // An interrupt decides the code whatever failure it caused, and anything unanticipated is 117.
        catch (Exception) when (invocation.Interrupt.IsRaised)
        {
            // Raised before the value was written, so the run reports the
            // interrupt rather than whichever failure the cancellation, or a
            // read that broke as it landed, happened to produce.
            return Fail(invocation, InDoubt(state, state switch
            {
                { WriteInDoubt: true } => new CliFailure(CliExitCode.Interrupted, "interrupted while a write was in flight"),
                { WriteApplied: true } => new CliFailure(CliExitCode.Interrupted, "interrupted before the result was written"),
                _ => RestRequest.Interrupted(),
            }));
        }
        catch (CliFailure failure)
        {
            return Fail(invocation, InDoubt(state, failure));
        }
        catch (Exception exception)
        {
            return Fail(invocation, InDoubt(state, Unanticipated(exception)));
        }

        try
        {
            await invocation.Stdout.WriteAsync(output, CancellationToken.None);
            await invocation.Stdout.FlushAsync(CancellationToken.None);
            return (int)CliExitCode.Success;
        }
        catch (IOException)
        {
            return Fail(invocation, new CliFailure(
                CliExitCode.Internal,
                state.Write
                    ? "stdout failed while the result was being written, and part of it may have reached stdout;"
                        + " the write itself was applied"
                    : "stdout failed while the value was being written, and part of it may have reached stdout"));
        }
        catch (Exception exception)
#pragma warning restore CA1031
        {
            return Fail(invocation, InDoubt(state, Unanticipated(exception)));
        }
    }

    private static int Fail(CliInvocation invocation, CliFailure failure)
    {
        Report(invocation.Stderr, failure.Message);
        return (int)failure.Code;
    }

    private static CliFailure Unanticipated(Exception exception)
    {
        return new CliFailure(CliExitCode.Internal, $"internal error ({exception.GetType().Name})");
    }

    /// <summary>
    /// The failure, saying the write may have been applied when one was sent
    /// and nothing settled whether it was, and that it was applied when the
    /// server answered it with its success status.
    /// </summary>
    private static CliFailure InDoubt(RunState state, CliFailure failure)
    {
        return state switch
        {
            { WriteInDoubt: true } => new CliFailure(
                failure.Code,
                failure.Message + "; the write may have been applied, so check before retrying it"),
            { WriteApplied: true } => new CliFailure(
                failure.Code,
                failure.Message + "; the server answered the write with its success status, so it was applied"),
            _ => failure,
        };
    }

    /// <summary>
    /// Everything before the write: the bytes to put on stdout, or the
    /// failure that stops the run with nothing written.
    /// </summary>
    private static async Task<byte[]> PrepareAsync(CliInvocation invocation, RunState state)
    {
        if (invocation.Arguments is [VersionOption])
        {
            return Encoding.UTF8.GetBytes($"vault {CliTransport.ReleaseVersion}\n");
        }

        CliArguments arguments = CliArguments.Parse(invocation.Arguments);
        state.Write = arguments.Command is CliCommand.Create or CliCommand.Set or CliCommand.Unset or CliCommand.Delete;
        EntryReference? reference = null;
        if (arguments.Command is CliCommand.Get or CliCommand.Set or CliCommand.Unset or CliCommand.Delete)
        {
            reference = ParseReference(arguments);
        }
        else if (arguments.Query is not null && NameResolution.QueryProblem(arguments.Query) is string problem)
        {
            throw new CliFailure(CliExitCode.Usage, problem);
        }

        RunPlan? plan = arguments.Command == CliCommand.Run ? ChildRun.Prepare(invocation, arguments) : null;

        if ((arguments.Command == CliCommand.Set && !EntryWrites.IsWellFormed(reference!.Field!))
            || (arguments.Create is CreateOptions create && !EntryWrites.IsWellFormed(create.Title)))
        {
            throw new CliFailure(
                CliExitCode.Usage,
                "a field name or a title on the command line holds half a surrogate pair, which would be sent as"
                    + " a different character");
        }

        IReadOnlyList<FieldRequestBody> createFields = [];
        string? value = null;
        if (arguments.Stdin)
        {
            byte[] input = await StdinInput.ReadAsync(
                invocation.OpenStdin,
                invocation.StdinIsTerminal,
                invocation.Interrupt.Token);
            if (arguments.Command == CliCommand.Create)
            {
                createFields = EntryWrites.ParseCreateInput(input);
            }
            else
            {
                value = StdinInput.Value(input);
            }
        }

        Uri origin = CliEndpoint.Resolve(
            arguments.Url,
            invocation.Environment(CliEndpoint.Variable));
        CliProxy? proxy = CliProxy.FromEnvironment(invocation.Environment);
        string token = CliCredential.Read(
            invocation.Environment,
            arguments.KeyFile,
            arguments.KeyCredential,
            invocation.KeyFiles,
            invocation.Credentials);

        invocation.Interrupt.Token.ThrowIfCancellationRequested();
        using HttpMessageHandler handler = invocation.CreateHandler(proxy);
        RestSession session = new(
            handler,
            origin,
            token,
            invocation.Interrupt,
            invocation.Timeout,
            new RateLimitBudget(invocation.Time),
            proxy);
        state.Session = session;
        bool table = arguments.Output switch
        {
            CliOutputMode.Table => true,
            CliOutputMode.Json => false,
            _ => invocation.StdoutIsTerminal,
        };

        string output = arguments.Command switch
        {
            CliCommand.Get => await GetAsync(session, arguments, reference!),
            CliCommand.Vaults => ListingOutput.Vaults(
                RestBodies.Parse(
                    await session.GetAsync(RestRequest.VaultsUri(origin)),
                    CliJsonContext.Default.VaultListBody),
                table),
            CliCommand.List => await ListAsync(session, arguments, table),
            CliCommand.Search => await SearchAsync(session, arguments, table),
            CliCommand.Create => await EntryWrites.CreateAsync(
                session,
                arguments.Create!,
                arguments.Vault,
                arguments.Collection,
                createFields),
            CliCommand.Set => await EntryWrites.SetAsync(session, reference!, value!, arguments.Sensitive),
            CliCommand.Unset => await EntryWrites.UnsetAsync(session, reference!),
            CliCommand.Run => await RunChildAsync(session, plan!, invocation, state),
            _ => await EntryWrites.DeleteAsync(session, reference!),
        };
        return StrictUtf8.GetBytes(output);
    }

    /// <summary>
    /// The reference, parsed, and, in the name form, checked against what
    /// search can answer, all before the endpoint or the key is read.
    /// <c>vault delete</c> takes a reference to a whole entry, with no field
    /// part; every other command that takes one names a field, or uses
    /// <c>--totp</c> in its place.
    /// </summary>
    private static EntryReference ParseReference(CliArguments arguments)
    {
        EntryReference? reference;
        string? error;
        if (arguments.Command == CliCommand.Delete
                ? !EntryReference.TryParseEntry(arguments.Reference!, out reference, out error)
                : !EntryReference.TryParse(arguments.Reference!, arguments.Totp, out reference, out error))
        {
            throw new CliFailure(CliExitCode.Usage, error ?? "the reference could not be read");
        }

        ArgumentNullException.ThrowIfNull(reference);
        RequireSearchableTitle(reference);
        return reference;
    }

    /// <summary>
    /// A name reference whose title is longer than search accepts cannot be
    /// resolved, so it is refused before any request (100).
    /// </summary>
    internal static void RequireSearchableTitle(EntryReference reference)
    {
        if (reference.Form == EntryReferenceForm.Name
            && reference.Title!.Trim().Length > NameResolution.MaximumQueryLength)
        {
            throw new CliFailure(
                CliExitCode.Usage,
                $"the title is longer than the {NameResolution.MaximumQueryLength} characters search accepts,"
                    + " so it cannot be resolved by name; use the id form");
        }
    }

    private static async Task<string> RunChildAsync(
        RestSession session,
        RunPlan plan,
        CliInvocation invocation,
        RunState state)
    {
        state.ChildStatus = await ChildRun.RunAsync(session, plan, invocation);
        return string.Empty;
    }

    private static async Task<string> GetAsync(RestSession session, CliArguments arguments, EntryReference reference)
    {
        Guid entryId = reference.Form == EntryReferenceForm.Id
            ? reference.EntryId
            : await NameResolution.ResolveEntryAsync(session, reference);
        byte[] body = await session.GetAsync(arguments.Totp
            ? RestRequest.TotpUri(session.Origin, entryId)
            : RestRequest.FieldUri(session.Origin, entryId, reference.Field!));
        string value = arguments.Totp
            ? RestBodies.TotpCode(body)
            : RestBodies.FieldValue(body);
        return arguments.Newline ? value + "\n" : value;
    }

    private static async Task<string> ListAsync(RestSession session, CliArguments arguments, bool table)
    {
        ResolvedContainers containers = await NameResolution.ResolveContainersAsync(
            session,
            arguments.Vault,
            arguments.Collection);
        BoundedBody<EntrySummaryBody> body = RestBodies.Parse(
            await session.GetAsync(RestRequest.EntriesUri(
                session.Origin,
                containers.VaultId,
                containers.CollectionId,
                arguments.Limit)),
            CliJsonContext.Default.BoundedBodyEntrySummaryBody);
        RequireComplete(arguments, body.Truncated, body.Limit);
        return ListingOutput.Entries(body, table);
    }

    private static async Task<string> SearchAsync(RestSession session, CliArguments arguments, bool table)
    {
        ResolvedContainers containers = await NameResolution.ResolveContainersAsync(
            session,
            arguments.Vault,
            arguments.Collection);
        BoundedBody<EntryHitBody> body = RestBodies.Parse(
            await session.GetAsync(RestRequest.SearchUri(
                session.Origin,
                arguments.Query!,
                containers.VaultId,
                containers.CollectionId,
                arguments.Limit)),
            CliJsonContext.Default.BoundedBodyEntryHitBody);
        RequireComplete(arguments, body.Truncated, body.Limit);
        return ListingOutput.Hits(body, table);
    }

    /// <summary>
    /// With <c>--complete</c>, a result the server cut off is a failure, 112,
    /// and nothing of it is written. The CLI never asks again for the rest.
    /// </summary>
    private static void RequireComplete(CliArguments arguments, bool truncated, int limit)
    {
        if (arguments.Complete && truncated)
        {
            throw new CliFailure(
                CliExitCode.Incomplete,
                $"the server cut the result off at the limit of {limit}, and --complete requires all of it;"
                    + " narrow the query or raise --limit");
        }
    }

    private static void Report(TextWriter stderr, string message)
    {
        try
        {
            stderr.Write(DiagnosticPrefix + message + "\n");
            stderr.Flush();
        }
        catch (IOException)
        {
            // Nowhere is left to say it; the exit code still does.
        }
    }

    /// <summary>
    /// What the run has done so far, for the diagnostic of a failure that
    /// ends it: whether the command writes, and the session whose write may
    /// be in doubt.
    /// </summary>
    private sealed class RunState
    {
        public bool Write { get; set; }

        public RestSession? Session { get; set; }

        /// <summary>The status <c>vault run</c> exits with, once its child has exited.</summary>
        public int? ChildStatus { get; set; }

        public bool WriteInDoubt => Session?.WriteInDoubt ?? false;

        public bool WriteApplied => Session?.WriteApplied ?? false;
    }
}
