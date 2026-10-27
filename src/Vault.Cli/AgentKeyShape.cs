namespace Vault.Cli;

/// <summary>
/// The exact shape of an agent key as the server issues it: <c>vlt_agent_</c>,
/// 11 base64url characters, a full stop, and 43 base64url characters, 65 in
/// all (ADR 0015, "Key-file preconditions").
/// </summary>
/// <remarks>
/// This is stricter than the server's own prefix parse, which accepts any
/// length up to 160, and that is the point: a truncated or padded key fails
/// here as a credential failure, before the network, instead of as a 401 that
/// reads like a revoked key. The CLI carries the shape itself rather than
/// referencing server code. A test holds it against tokens in the format the
/// server issues, from a reference copy of the generator that must change
/// when the server's format does.
/// </remarks>
internal static class AgentKeyShape
{
    public const string Marker = "vlt_agent_";

    public const int PrefixCharacters = 11;

    public const int SecretCharacters = 43;

    public const char PrefixSeparator = '.';

    public const int Length = 65;

    public static bool Matches(string candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (candidate.Length != Length
            || !candidate.StartsWith(Marker, StringComparison.Ordinal))
        {
            return false;
        }

        int separator = Marker.Length + PrefixCharacters;
        return candidate[separator] == PrefixSeparator
            && IsBase64Url(candidate.AsSpan(Marker.Length, PrefixCharacters))
            && IsBase64Url(candidate.AsSpan(separator + 1, SecretCharacters));
    }

    private static bool IsBase64Url(ReadOnlySpan<char> characters)
    {
        foreach (char character in characters)
        {
            if (!char.IsAsciiLetterOrDigit(character)
                && character is not '-' and not '_')
            {
                return false;
            }
        }

        return true;
    }
}
