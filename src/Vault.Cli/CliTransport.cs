using System.Net;

namespace Vault.Cli;

/// <summary>
/// How the CLI reaches Vault, as ADR 0015 "Transport" decides it for this
/// release: HTTPS validated against the platform's trust store, no proxy, no
/// redirect followed, no retry, and one stated timeout.
/// </summary>
/// <remarks>
/// Nothing here can weaken certificate validation. There is no option,
/// variable, or file for it, and the handler sets no validation callback, so
/// the platform's own chain building decides. An HTTPS proxy, the
/// literal-loopback plaintext exception, and a bounded retry on 429 arrive in
/// #509.
/// </remarks>
internal static class CliTransport
{
    /// <summary>
    /// The whole budget for one command's request, from connecting to the last
    /// byte of the response. Expiry is a transport failure, 102, unless a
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
    /// <c>vault-cli/MAJOR.MINOR.PATCH</c>. The server records it as it records
    /// every user agent, and it is an input to no decision on either side.
    /// </summary>
    public static string UserAgent { get; } = $"{UserAgentProduct}/{Version()}";

    /// <summary>
    /// The handler every request uses. The proxy settings in the environment,
    /// <c>HTTPS_PROXY</c> and <c>HTTP_PROXY</c> and <c>ALL_PROXY</c> in either
    /// case, are never read, because the handler is built without a proxy
    /// rather than with the platform default. No trace context is propagated,
    /// so the request carries no header beyond the ones the CLI writes and the
    /// ones HTTP itself needs.
    /// </summary>
    public static SocketsHttpHandler CreateHandler()
    {
        return new SocketsHttpHandler
        {
            UseProxy = false,
            Proxy = null,
            AllowAutoRedirect = false,
            UseCookies = false,
            Credentials = null,
            PreAuthenticate = false,
            AutomaticDecompression = DecompressionMethods.None,
            ActivityHeadersPropagator = null,
        };
    }

    private static string Version()
    {
        Version version = typeof(CliTransport).Assembly.GetName().Version
            ?? throw new InvalidOperationException("The CLI assembly carries no version.");
        return $"{version.Major}.{version.Minor}.{version.Build}";
    }
}
