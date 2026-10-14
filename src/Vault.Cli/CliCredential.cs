namespace Vault.Cli;

/// <summary>
/// Reads the agent key, from <c>VAULT_AGENT_KEY</c> and nowhere else.
/// </summary>
/// <remarks>
/// <para>
/// There is no option that takes a key, and there never will be: on Linux a
/// process's arguments are readable by every user on the host and are kept in
/// full by audit logs and many CI logs (ADR 0015, "Credential sources").
/// </para>
/// <para>
/// A key file arrives in #509, together with the rule that exactly one source
/// may be set. Until then a set <c>VAULT_AGENT_KEY_FILE</c> is refused rather
/// than ignored, so a script written against this release cannot change
/// meaning when that source starts to be read.
/// </para>
/// </remarks>
internal static class CliCredential
{
    public const string KeyVariable = "VAULT_AGENT_KEY";

    public const string KeyFileVariable = "VAULT_AGENT_KEY_FILE";

    /// <summary>
    /// The key, or a credential failure (101). The message never carries the
    /// key, its length, or any part of it.
    /// </summary>
    public static string Read(Func<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        if (environment(KeyFileVariable) is not null)
        {
            throw Failure(
                $"{KeyFileVariable} is set, but key files are not supported yet; use {KeyVariable}");
        }

        string key = environment(KeyVariable) switch
        {
            null => throw Failure($"{KeyVariable} is not set"),
            "" => throw Failure($"{KeyVariable} is set but empty"),
            string value => value,
        };

        if (!AgentKeyShape.Matches(key))
        {
            throw Failure(
                $"{KeyVariable} does not hold an agent key: expected {AgentKeyShape.Marker}"
                    + $" and {AgentKeyShape.Length} characters in all, exactly as Vault issued it");
        }

        return key;
    }

    private static CliFailure Failure(string message)
    {
        return new CliFailure(CliExitCode.Credential, message);
    }
}
