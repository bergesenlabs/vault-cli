namespace Vault.Cli;

/// <summary>
/// Where the CLI sends its request: <c>VAULT_URL</c> or <c>--url</c>, exactly
/// one of them, naming the origin of a Vault server over HTTPS.
/// </summary>
/// <remarks>
/// The two sources follow the credential's rule (ADR 0015, "Transport"): both
/// set is refused rather than one silently winning, and a variable that is set
/// counts as set even when it is empty, because a CI system expands a missing
/// secret or variable to an empty string.
/// </remarks>
internal static class CliEndpoint
{
    public const string Variable = "VAULT_URL";

    public const string Option = "--url";

    /// <summary>
    /// Resolves the endpoint to its origin, with the path <c>/</c>.
    /// Usage errors are 100, and an <c>http://</c> endpoint is 103, before
    /// any socket is opened, a loopback address included: there is no
    /// plaintext exception (ADR 0015, note of 2026-10-26).
    /// </summary>
    public static Uri Resolve(string? option, string? variable)
    {
        string text = (option, variable) switch
        {
            (not null, not null) => throw Usage(
                $"both {Variable} and {Option} are set; give exactly one"),
            (null, null) => throw Usage(
                $"no endpoint: set {Variable} or pass {Option}"),
            _ => option ?? variable!,
        };

        Uri endpoint = Parse(text);
        if (endpoint.Scheme == Uri.UriSchemeHttp)
        {
            throw new CliFailure(
                CliExitCode.TransportPolicy,
                "the endpoint is http://, and vault sends an agent key only over https://");
        }

        return endpoint;
    }

    private static Uri Parse(string text)
    {
        const string Expected =
            "the endpoint is not a server origin such as https://vault.example.com";

        if (text.Length == 0
            || text.Any(character => char.IsWhiteSpace(character) || char.IsControl(character))
            || text.Contains('?', StringComparison.Ordinal)
            || text.Contains('#', StringComparison.Ordinal)
            || !Uri.TryCreate(text, UriKind.Absolute, out Uri? parsed)
            || (parsed.Scheme != Uri.UriSchemeHttps && parsed.Scheme != Uri.UriSchemeHttp)
            || parsed.HostNameType == UriHostNameType.Unknown
            || parsed.Host.Length == 0
            || parsed.UserInfo.Length != 0
            || parsed.AbsolutePath != "/")
        {
            throw Usage(Expected);
        }

        return new Uri(parsed.GetLeftPart(UriPartial.Authority) + "/", UriKind.Absolute);
    }

    private static CliFailure Usage(string message)
    {
        return new CliFailure(CliExitCode.Usage, message);
    }
}
