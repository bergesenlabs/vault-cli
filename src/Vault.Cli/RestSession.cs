namespace Vault.Cli;

/// <summary>
/// Everything one run needs to send its requests: the handler, the configured
/// origin, the token, and the interrupt, deadline, rate-limit budget, and
/// proxy every request of the run shares.
/// </summary>
/// <remarks>
/// A run that makes several requests, a listing after a container lookup, a
/// name resolution before a field read, or the read a write is built from,
/// sends each through here, so each one keeps every rule
/// <see cref="RestRequest.SendAsync(HttpMessageHandler, RestCall, string, CliInterrupt, TimeSpan, RateLimitBudget, string?)"/>
/// enforces, and the budget for waiting out 429s spans the whole run rather
/// than each request.
/// </remarks>
internal sealed class RestSession(
    HttpMessageHandler handler,
    Uri origin,
    string token,
    CliInterrupt interrupt,
    TimeSpan timeout,
    RateLimitBudget budget,
    CliProxy? proxy)
{
    public Uri Origin => origin;

    /// <summary>
    /// Whether a write was handed to the transport and no answer has settled
    /// what became of it: the connection failed, the deadline passed, the run
    /// was interrupted, or the server failed or answered in a way the CLI
    /// cannot read. A success settles it as applied, and any refusal by
    /// status as not applied. While it holds, the run's diagnostic says the
    /// write may have been applied, so a script checks before it retries.
    /// </summary>
    public bool WriteInDoubt { get; private set; }

    /// <summary>
    /// Whether a write in this run was answered with its success status, so
    /// the server applied it, whatever fails after that.
    /// </summary>
    public bool WriteApplied { get; private set; }

    public Task<byte[]> GetAsync(Uri requestUri)
    {
        return SendAsync(RestCall.Get(requestUri));
    }

    public async Task<byte[]> SendAsync(RestCall call)
    {
        ArgumentNullException.ThrowIfNull(call);
        interrupt.Token.ThrowIfCancellationRequested();
        bool write = call.Method != HttpMethod.Get;
        WriteInDoubt |= write;
        try
        {
            byte[] body = await RestRequest.SendAsync(
                handler,
                write ? call with { Answered = Applied } : call,
                token,
                interrupt,
                timeout,
                budget,
                proxy is not null && !proxy.IsBypassed(call.Uri) ? proxy.Name : null);
            return body;
        }
        catch (CliFailure failure) when (write && !interrupt.IsRaised && IsRefusal(failure.Code))
        {
            WriteInDoubt = false;
            throw;
        }
    }

    private void Applied()
    {
        WriteInDoubt = false;
        WriteApplied = true;
    }

    /// <summary>
    /// Whether a failure is the server refusing the request by its status,
    /// which REST v1 answers before it changes anything. A transport failure,
    /// a 5xx, a response the CLI cannot read, and an internal error are not.
    /// </summary>
    private static bool IsRefusal(CliExitCode code)
    {
        return code is not (CliExitCode.Transport
            or CliExitCode.ServerOrProtocol
            or CliExitCode.Internal
            or CliExitCode.Interrupted);
    }
}
