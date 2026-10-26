using System.Net;

namespace Vault.Cli;

/// <summary>
/// How the CLI reaches Vault, as ADR 0015 "Transport" decides it: HTTPS
/// validated against the platform's trust store, through the proxy
/// <see cref="CliProxy"/> chooses or none, no redirect followed, and one
/// stated timeout for each attempt.
/// </summary>
/// <remarks>
/// Nothing here can weaken certificate validation. There is no option,
/// variable, or file for it, and the handler sets no validation callback, so
/// the platform's own chain building decides, through a proxy's tunnel as
/// much as directly. There is no plaintext path of any kind: the
/// literal-loopback exception ADR 0015 once allowed was withdrawn on
/// 2026-10-26. The bounded retry on 429 is <see cref="RateLimitBudget"/>'s.
/// </remarks>
internal static class CliTransport
{
    /// <summary>
    /// The whole budget for one attempt at a request, from connecting to the
    /// last byte of the response. A wait a 429 asks for is not spent from it,
    /// but from <see cref="RateLimitBudget"/>. Expiry is a transport failure, 102, unless a
    /// refusal's status has already arrived, which then decides. Thirty
    /// seconds is long past what one read takes, and short enough that a CI
    /// step waiting on an unreachable host fails within its first minute.
    /// </summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The most of a response body the CLI reads. The largest value Vault
    /// stores is a 32,768-character note, which JSON escaping cannot take past
    /// a quarter of this, so a larger successful body is not a Vault response
    /// and is refused as one the CLI cannot parse, 110, without being held
    /// whole. A refusal's larger body is dropped instead, and the refusal is
    /// reported by its own status.
    /// </summary>
    public const int MaximumResponseBytes = 1024 * 1024;

    public const string UserAgentProduct = "vault-cli";

    /// <summary>
    /// Set on a request once a connection carrying it has reached the
    /// endpoint: after TLS with the endpoint, through the proxy's tunnel when
    /// there is one. It decides nothing about the request. It only decides
    /// which host a later failure is reported against, because the handler
    /// reports a <c>CONNECT</c> answered by something that is not an HTTP
    /// proxy with the same error as a malformed response from the endpoint.
    /// </summary>
    public static readonly HttpRequestOptionsKey<bool> ReachedEndpoint = new("vault-cli.reached-endpoint");

    /// <summary>
    /// <c>vault-cli/MAJOR.MINOR.PATCH</c>. The server records it as it records
    /// every user agent, and it is an input to no decision on either side.
    /// </summary>
    public static string UserAgent { get; } = $"{UserAgentProduct}/{Version()}";

    /// <summary>
    /// The handler every request uses, with <paramref name="proxy"/> or with
    /// none. The platform default proxy is never used, so no proxy variable
    /// but the ones <see cref="CliProxy"/> reads, and no system proxy, can
    /// reach a request. No trace context is propagated, so the request carries
    /// no header beyond the ones the CLI writes and the ones HTTP itself needs.
    /// </summary>
    public static SocketsHttpHandler CreateHandler(IWebProxy? proxy)
    {
        return new SocketsHttpHandler
        {
            UseProxy = proxy is not null,
            Proxy = proxy,
            DefaultProxyCredentials = null,
            AllowAutoRedirect = false,
            UseCookies = false,
            Credentials = null,
            PreAuthenticate = false,
            AutomaticDecompression = DecompressionMethods.None,
            ActivityHeadersPropagator = null,
            PlaintextStreamFilter = MarkReachedEndpoint,
            PooledConnectionLifetime = TimeSpan.Zero,
        };
    }

    /// <summary>
    /// The handler calls this for each new connection once its stream is
    /// usable: for the endpoint, after TLS, carrying the request that opened
    /// it. A proxy's connection carries the handler's own <c>CONNECT</c>
    /// request, a separate object, so marking it never reaches the CLI's
    /// request. The stream is returned unchanged.
    /// </summary>
    /// <remarks>
    /// A connection is never reused (<c>PooledConnectionLifetime</c> is zero),
    /// so every attempt, a retry after a 429 included, opens its own and is
    /// marked or not by what happened to it, never by an earlier attempt's
    /// tunnel. That also means the handler never resends a request on its
    /// own after a reused connection fails, which it otherwise would.
    /// </remarks>
    private static ValueTask<Stream> MarkReachedEndpoint(
        SocketsHttpPlaintextStreamFilterContext context,
        CancellationToken cancellationToken)
    {
        context.InitialRequestMessage.Options.Set(ReachedEndpoint, true);
        return ValueTask.FromResult(context.PlaintextStream);
    }

    private static string Version()
    {
        Version version = typeof(CliTransport).Assembly.GetName().Version
            ?? throw new InvalidOperationException("The CLI assembly carries no version.");
        return $"{version.Major}.{version.Minor}.{version.Build}";
    }
}
