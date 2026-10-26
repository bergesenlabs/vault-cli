using System.Net;

namespace Vault.Cli;

/// <summary>
/// The one proxy the CLI uses, chosen by the CLI rather than by the platform
/// (ADR 0015, "Proxies"): <c>HTTPS_PROXY</c>, or <c>https_proxy</c> when that
/// is unset, with <c>NO_PROXY</c>, or <c>no_proxy</c> when that is unset,
/// naming the hosts reached directly.
/// </summary>
/// <remarks>
/// <para>
/// Every request the CLI makes is HTTPS, so a proxy is only ever a
/// <c>CONNECT</c> tunnel: TLS and certificate validation run end to end
/// between the CLI and Vault, and a proxy that answers the tunnel with its
/// own certificate fails validation like any other untrusted server.
/// <c>HTTP_PROXY</c>, <c>http_proxy</c>, <c>ALL_PROXY</c>, <c>all_proxy</c>,
/// and the Windows system proxy are never read.
/// </para>
/// <para>
/// A variable that is set and empty means no proxy, as it does for curl. A
/// value that is not a proxy URL is a usage error, 100, before any socket is
/// opened. No diagnostic repeats the value, because a proxy URL may carry a
/// user name and password, which are sent to the proxy only when it asks.
/// </para>
/// </remarks>
internal sealed class CliProxy : IWebProxy
{
    public const string Variable = "HTTPS_PROXY";

    public const string LowerVariable = "https_proxy";

    public const string BypassVariable = "NO_PROXY";

    public const string LowerBypassVariable = "no_proxy";

    private const string Everything = "*";

    private readonly Uri address;

    private readonly NoProxyEntry[] bypass;

    private CliProxy(string name, Uri address, ICredentials? credentials, NoProxyEntry[] bypass)
    {
        Name = name;
        this.address = address;
        Credentials = credentials;
        this.bypass = bypass;
    }

    public ICredentials? Credentials { get; set; }

    /// <summary>
    /// The variable the proxy was read from, which a diagnostic names in
    /// place of its value.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// The proxy the environment names, or <see langword="null"/> for none.
    /// </summary>
    public static CliProxy? FromEnvironment(Func<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        (string name, string? value) = Choose(environment, Variable, LowerVariable);
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        (Uri address, ICredentials? credentials) = Parse(value, name);
        (_, string? bypass) = Choose(environment, BypassVariable, LowerBypassVariable);
        return new CliProxy(name, address, credentials, NoProxyEntry.ParseList(bypass));
    }

    public Uri GetProxy(Uri destination)
    {
        return address;
    }

    public bool IsBypassed(Uri host)
    {
        ArgumentNullException.ThrowIfNull(host);
        return Array.Exists(bypass, entry => entry.Matches(host));
    }

    private static (string Name, string? Value) Choose(
        Func<string, string?> environment,
        string upper,
        string lower)
    {
        string? value = environment(upper);
        return value is not null ? (upper, value) : (lower, environment(lower));
    }

    /// <summary>
    /// <c>http://</c> or <c>https://</c> and a host, with an optional port,
    /// user information, and a trailing <c>/</c>; a bare <c>host:port</c> is
    /// read as <c>http://</c>, as curl reads it.
    /// </summary>
    private static (Uri Address, ICredentials? Credentials) Parse(string value, string name)
    {
        string text = value.Contains("://", StringComparison.Ordinal) ? value : "http://" + value;
        if (text.Any(character => char.IsWhiteSpace(character) || char.IsControl(character))
            || text.Contains('?', StringComparison.Ordinal)
            || text.Contains('#', StringComparison.Ordinal)
            || !Uri.TryCreate(text, UriKind.Absolute, out Uri? parsed)
            || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
            || parsed.HostNameType == UriHostNameType.Unknown
            || parsed.Host.Length == 0
            || parsed.AbsolutePath != "/")
        {
            throw new CliFailure(
                CliExitCode.Usage,
                $"{name} is not a proxy URL such as http://proxy.example.com:3128");
        }

        Uri address = new(
            parsed.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped) + "/",
            UriKind.Absolute);
        if (parsed.UserInfo.Length == 0)
        {
            return (address, null);
        }

        string[] parts = parsed.UserInfo.Split(':', 2);
        return (address, new NetworkCredential(
            Uri.UnescapeDataString(parts[0]),
            parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : string.Empty));
    }

    /// <summary>
    /// One <c>NO_PROXY</c> entry: <c>*</c> for every host; a host name, which
    /// also covers its subdomains, written with or without a leading
    /// <c>.</c> or <c>*.</c>; or an IP address, matched literally. Any of
    /// them may end in <c>:port</c>, and then matches only that port. A CIDR
    /// range is not read as one.
    /// </summary>
    private sealed record NoProxyEntry(string Host, int? Port)
    {
        public static NoProxyEntry[] ParseList(string? list)
        {
            if (string.IsNullOrEmpty(list))
            {
                return [];
            }

            return [.. list
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(Parse)];
        }

        public bool Matches(Uri destination)
        {
            if (Port is int port && port != destination.Port)
            {
                return false;
            }

            if (Host == Everything)
            {
                return true;
            }

            string host = Unbracket(destination.IdnHost).TrimEnd('.');
            return string.Equals(host, Host, StringComparison.OrdinalIgnoreCase)
                || host.EndsWith("." + Host, StringComparison.OrdinalIgnoreCase);
        }

        private static NoProxyEntry Parse(string entry)
        {
            if (entry == Everything)
            {
                return new NoProxyEntry(Everything, null);
            }

            string host = entry;
            int? port = null;
            int colon = entry.LastIndexOf(':');
            bool bracketed = entry.StartsWith('[');
            bool bareIPv6 = !bracketed && entry.Count(character => character == ':') > 1;
            if (colon > 0
                && !bareIPv6
                && (!bracketed || entry[colon - 1] == ']')
                && int.TryParse(entry.AsSpan(colon + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int parsed))
            {
                host = entry[..colon];
                port = parsed;
            }

            if (host.StartsWith("*.", StringComparison.Ordinal))
            {
                host = host[2..];
            }

            return new NoProxyEntry(Unbracket(host).TrimStart('.').TrimEnd('.'), port);
        }

        private static string Unbracket(string host)
        {
            return host.StartsWith('[') && host.EndsWith(']') ? host[1..^1] : host;
        }
    }
}
