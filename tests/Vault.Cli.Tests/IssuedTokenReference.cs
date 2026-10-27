using System.Security.Cryptography;

namespace Vault.Cli.Tests;

/// <summary>
/// The agent key format the Vault server issues, copied from
/// <c>Vault.Core.AgentKeys.AgentTokenGenerator</c> in nicholasbergesen/vault
/// when the CLI moved to this repository.
/// </summary>
/// <remarks>
/// While the two lived together the shape test asked the server's own
/// generator for tokens, so the CLI's check could not drift from it. A copy
/// cannot do that: if the server changes its format, this file has to change
/// with it, and the shape test only proves the CLI agrees with this copy.
/// The format is <c>vlt_agent_</c>, eight random bytes and thirty-two random
/// bytes, each base64url without padding, joined by a dot.
/// </remarks>
internal static class IssuedTokenReference
{
    public const string PrefixMarker = "vlt_agent";

    private const int PrefixBytes = 8;
    private const int SecretBytes = 32;

    public static string Generate()
    {
        byte[] prefixBytes = RandomNumberGenerator.GetBytes(PrefixBytes);
        byte[] secretBytes = RandomNumberGenerator.GetBytes(SecretBytes);
        string prefix = $"{PrefixMarker}_{Base64Url(prefixBytes)}";
        return $"{prefix}.{Base64Url(secretBytes)}";
    }

    public static bool TryGetPrefix(string? rawToken, out string prefix)
    {
        prefix = string.Empty;
        if (string.IsNullOrWhiteSpace(rawToken) || rawToken.Length > 160)
        {
            return false;
        }

        string marker = $"{PrefixMarker}_";
        if (!rawToken.StartsWith(marker, StringComparison.Ordinal))
        {
            return false;
        }

        int separator = rawToken.IndexOf('.', marker.Length);
        if (separator <= marker.Length || separator == rawToken.Length - 1)
        {
            return false;
        }

        prefix = rawToken[..separator];
        return true;
    }

    private static string Base64Url(ReadOnlySpan<byte> value)
    {
        return Convert.ToBase64String(value)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }
}
