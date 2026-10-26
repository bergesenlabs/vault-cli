using System.Net;
using System.Text;

namespace Vault.Cli;

/// <summary>
/// Everything one run of the CLI reads from and writes to, so a test can
/// drive the whole path with a stub handler, an injected environment, file
/// system, clock, and timeout, and <c>Program</c> can drive it with the real
/// ones. <see cref="CreateHandler"/> is given the proxy the environment chose,
/// or <see langword="null"/> for none.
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
    TimeProvider Time);

/// <summary>
/// One run: parse, check, send, and either write the value or report why not.
/// </summary>
/// <remarks>
/// <para>
/// The checks run in a fixed order, and each failure stops the run before
/// any later step: the command line and the reference (100), the endpoint
/// (100, then 103 for <c>http://</c>), the proxy (100), and the credential
/// (101). The token is read only once the endpoint it would go to is known to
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
        byte[] output;
        try
        {
            output = await PrepareAsync(invocation);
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
            return Fail(invocation, RestRequest.Interrupted());
        }
        catch (CliFailure failure)
        {
            return Fail(invocation, failure);
        }
        catch (Exception exception)
        {
            return Fail(invocation, Unanticipated(exception));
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
                "stdout failed while the value was being written, and part of it may have reached stdout"));
        }
        catch (Exception exception)
#pragma warning restore CA1031
        {
            return Fail(invocation, Unanticipated(exception));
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
    /// Everything before the write: the bytes to put on stdout, or the
    /// failure that stops the run with nothing written.
    /// </summary>
    private static async Task<byte[]> PrepareAsync(CliInvocation invocation)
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
        CliProxy? proxy = CliProxy.FromEnvironment(invocation.Environment);
        string token = CliCredential.Read(invocation.Environment, arguments.KeyFile, invocation.KeyFiles);
        Uri requestUri = arguments.Totp
            ? RestRequest.TotpUri(origin, reference.EntryId)
            : RestRequest.FieldUri(origin, reference.EntryId, reference.Field!);

        invocation.Interrupt.Token.ThrowIfCancellationRequested();
        byte[] body;
        using (HttpMessageHandler handler = invocation.CreateHandler(proxy))
        {
            body = await RestRequest.SendAsync(
                handler,
                requestUri,
                token,
                invocation.Interrupt,
                invocation.Timeout,
                new RateLimitBudget(invocation.Time),
                proxy is not null && !proxy.IsBypassed(requestUri) ? proxy.Name : null);
        }

        string value = arguments.Totp
            ? RestBodies.TotpCode(body)
            : RestBodies.FieldValue(body);
        return StrictUtf8.GetBytes(arguments.Newline ? value + "\n" : value);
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
