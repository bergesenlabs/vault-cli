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

    private const string EndpointReachProperty = "vault-cli.endpoint-reach";

    /// <summary>
    /// <c>MAJOR.MINOR.PATCH</c> of the assembly, which the release workflow
    /// stamps from the tag it builds, so <c>vault --version</c> and the user
    /// agent both name the release.
    /// </summary>
    public static string ReleaseVersion { get; } = Version();

    /// <summary>
    /// <c>vault-cli/MAJOR.MINOR.PATCH</c>. The server records it as it records
    /// every user agent, and it is an input to no decision on either side.
    /// </summary>
    public static string UserAgent { get; } = $"{UserAgentProduct}/{ReleaseVersion}";

    /// <summary>
    /// The handler every request uses, with <paramref name="proxy"/> or with
    /// none. The platform default proxy is never used, so no proxy variable
    /// but the ones <see cref="CliProxy"/> reads, and no system proxy, can
    /// reach a request. No trace context is propagated, so the request carries
    /// no header beyond the ones the CLI writes and the ones HTTP itself needs.
    /// </summary>
    public static SocketsHttpHandler CreateHandler(IWebProxy? proxy)
    {
        EndpointReach reach = new();
        SocketsHttpHandler handler = new()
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
            PlaintextStreamFilter = (context, _) =>
            {
                reach.Opened(context.InitialRequestMessage.Method == HttpMethod.Connect);
                return ValueTask.FromResult(context.PlaintextStream);
            },
            PooledConnectionLifetime = TimeSpan.Zero,
        };
        handler.Properties[EndpointReachProperty] = reach;
        return handler;
    }

    /// <summary>
    /// What the handler's newest connection reached, or <see langword="null"/>
    /// for a handler this class did not build.
    /// </summary>
    public static EndpointReach? ReachOf(HttpMessageHandler handler)
    {
        return handler is SocketsHttpHandler sockets
            && sockets.Properties.TryGetValue(EndpointReachProperty, out object? value)
            ? value as EndpointReach
            : null;
    }

    private static string Version()
    {
        Version version = typeof(CliTransport).Assembly.GetName().Version
            ?? throw new InvalidOperationException("The CLI assembly carries no version.");
        return $"{version.Major}.{version.Minor}.{version.Build}";
    }
}

/// <summary>
/// Whether the handler's newest connection reached the endpoint. It decides
/// nothing about a request; it decides only which host a failure is
/// reported against, because the handler reports a <c>CONNECT</c> answered by
/// something that is not an HTTP proxy with the same error as a malformed
/// response from the endpoint.
/// </summary>
/// <remarks>
/// <para>
/// The handler's stream filter runs for every new connection once its stream
/// is usable. For the endpoint that is after TLS, and the connection carries
/// the CLI's request, which marks the endpoint reached. For a proxy it is as
/// the tunnel's connection opens, and the connection carries the handler's
/// own <c>CONNECT</c>, which marks a new tunnel starting and clears the mark.
/// </para>
/// <para>
/// It is kept per connection, not per request, because the handler resends a
/// request on a new connection by itself when one closes before any response
/// byte, a few times within one attempt, and resends a <c>CONNECT</c> the
/// proxy closed unanswered as well. Each new tunnel clears the mark, so a
/// resend is judged by its own connection and never by an earlier one's. Connections are not reused, and the CLI has one
/// request in flight per handler, so the newest connection is the one the
/// failing request was on.
/// </para>
/// </remarks>
internal sealed class EndpointReach
{
    private volatile bool reached;

    public bool Reached => reached;

    /// <summary>Forgets earlier connections, at the start of an attempt.</summary>
    public void Reset()
    {
        reached = false;
    }

    public void Opened(bool tunnel)
    {
        reached = !tunnel;
    }
}
