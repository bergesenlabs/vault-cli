using System.Text;

namespace Vault.Cli;

/// <summary>
/// Everything one run of the CLI reads from and writes to, so a test can
/// drive the whole path with a stub handler, an injected environment, and an
/// injected timeout, and <c>Program</c> can drive it with the real ones.
/// </summary>
internal sealed record CliInvocation(
    IReadOnlyList<string> Arguments,
    Func<string, string?> Environment,
    Stream Stdout,
    TextWriter Stderr,
    CliInterrupt Interrupt,
    Func<HttpMessageHandler> CreateHandler,
    TimeSpan Timeout);

/// <summary>
/// One run: parse, check, send, and either write the value or report why not.
/// </summary>
/// <remarks>
/// <para>
/// The checks run in a fixed order, and each failure stops the run before
/// any later step: the command line and the reference (100), the endpoint
/// (100, then 103 for <c>http://</c>), and the credential (101). The token is
/// read only once the endpoint it would go to is known to be HTTPS, and the
/// <c>Authorization</c> header is built only after all of them pass.
/// </para>
/// <para>
/// Every failure writes one line to stderr and nothing to stdout, and the
/// value is written only once the whole response has been read and parsed.
/// So no path leaves a partial value, and none exits 0 with an empty one.
/// </para>
/// </remarks>
internal static class VaultCli
{
    private const string DiagnosticPrefix = "vault: ";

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
        try
        {
            await GetAsync(invocation);
            return (int)CliExitCode.Success;
        }
#pragma warning disable CA1031 // An interrupt decides the code whatever failure it caused, and anything unanticipated is 117.
        catch (Exception) when (invocation.Interrupt.IsRaised)
        {
            // Raised before the value was written, so the run reports the
            // interrupt rather than whichever failure the cancellation, or a
            // read that broke as it landed, happened to produce.
            CliFailure interrupted = RestRequest.Interrupted();
            Report(invocation.Stderr, interrupted.Message);
            return (int)interrupted.Code;
        }
        catch (CliFailure failure)
        {
            Report(invocation.Stderr, failure.Message);
            return (int)failure.Code;
        }
        catch (Exception exception)
#pragma warning restore CA1031
        {
            Report(invocation.Stderr, $"internal error ({exception.GetType().Name})");
            return (int)CliExitCode.Internal;
        }
    }

    private static async Task GetAsync(CliInvocation invocation)
    {
        CliArguments arguments = CliArguments.Parse(invocation.Arguments);
        if (!EntryReference.TryParse(
                arguments.Reference,
                arguments.Totp,
                out EntryReference? reference,
                out string? error))
        {
            throw new CliFailure(CliExitCode.Usage, error);
        }

        if (reference.Form == EntryReferenceForm.Name)
        {
            throw new CliFailure(
                CliExitCode.Usage,
                arguments.Totp
                    ? "name references are not supported yet; with --totp, use the entry id alone"
                    : "name references are not supported yet; use <entry-id>/<field>");
        }

        Uri origin = CliEndpoint.Resolve(
            arguments.Url,
            invocation.Environment(CliEndpoint.Variable));
        string token = CliCredential.Read(invocation.Environment);
        Uri requestUri = arguments.Totp
            ? RestRequest.TotpUri(origin, reference.EntryId)
            : RestRequest.FieldUri(origin, reference.EntryId, reference.Field!);

        invocation.Interrupt.Token.ThrowIfCancellationRequested();
        byte[] body;
        using (HttpMessageHandler handler = invocation.CreateHandler())
        {
            body = await RestRequest.SendAsync(
                handler,
                requestUri,
                token,
                invocation.Interrupt,
                invocation.Timeout);
        }

        string value = arguments.Totp
            ? RestBodies.TotpCode(body)
            : RestBodies.FieldValue(body);
        byte[] output = StrictUtf8.GetBytes(arguments.Newline ? value + "\n" : value);

        if (invocation.Interrupt.IsRaised)
        {
            throw RestRequest.Interrupted();
        }

        await invocation.Stdout.WriteAsync(output, CancellationToken.None);
        await invocation.Stdout.FlushAsync(CancellationToken.None);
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
}
