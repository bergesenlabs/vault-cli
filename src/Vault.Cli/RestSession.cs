namespace Vault.Cli;

/// <summary>
/// Everything one run needs to send its reads: the handler, the configured
/// origin, the token, and the interrupt, deadline, rate-limit budget, and
/// proxy every read of the run shares.
/// </summary>
/// <remarks>
/// A run that makes several reads, a listing after a container lookup or a
/// name resolution before a field read, sends each through here, so each one
/// keeps every rule <see cref="RestRequest.SendAsync"/> enforces, and the
/// budget for waiting out 429s spans the whole run rather than each read.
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

    public async Task<byte[]> GetAsync(Uri requestUri)
    {
        interrupt.Token.ThrowIfCancellationRequested();
        return await RestRequest.SendAsync(
            handler,
            requestUri,
            token,
            interrupt,
            timeout,
            budget,
            proxy is not null && !proxy.IsBypassed(requestUri) ? proxy.Name : null);
    }
}
