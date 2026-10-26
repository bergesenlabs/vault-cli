namespace Vault.Cli;

/// <summary>
/// Reads the agent key from exactly one of its three sources:
/// <c>VAULT_AGENT_KEY</c>, a key file named by <c>VAULT_AGENT_KEY_FILE</c>,
/// or a key file named by <c>--key-file</c>.
/// </summary>
/// <remarks>
/// <para>
/// There is no option that takes a key, and there never will be: on Linux a
/// process's arguments are readable by every user on the host and are kept in
/// full by audit logs and many CI logs (ADR 0015, "Credential sources").
/// <c>--key-file</c> takes a path, never a value.
/// </para>
/// <para>
/// A source that is set is used even when it is empty, and more than one set
/// is refused. There is no precedence, because a stale variable left in a CI
/// environment would otherwise beat an intended key file, and a call with the
/// wrong key answers 404, which reads as an absent secret rather than a
/// mistake. Every failure is 101, before any socket is opened.
/// </para>
/// </remarks>
internal static class CliCredential
{
    public const string KeyVariable = "VAULT_AGENT_KEY";

    public const string KeyFileVariable = "VAULT_AGENT_KEY_FILE";

    /// <summary>
    /// The key, or a credential failure (101). The message never carries the
    /// key, its length, any part of it, or the path of a key file.
    /// </summary>
    public static string Read(
        Func<string, string?> environment,
        string? keyFileOption,
        KeyFileSystem files)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(files);
        (string Name, string? Value)[] sources =
        [
            (KeyVariable, environment(KeyVariable)),
            (KeyFileVariable, environment(KeyFileVariable)),
            (CliArguments.KeyFileOption, keyFileOption),
        ];
        (string Name, string? Value)[] set = [.. sources.Where(source => source.Value is not null)];

        (string name, string value) = set switch
        {
            [] => throw Failure(
                $"no credential: set {KeyVariable} or {KeyFileVariable}, or pass {CliArguments.KeyFileOption}"),
            [var only] => (only.Name, only.Value!),
            _ => throw Failure(
                $"more than one credential source is set ({string.Join(", ", set.Select(source => source.Name))});"
                    + " give exactly one"),
        };

        if (value.Length == 0)
        {
            throw Failure($"{name} is set but empty");
        }

        return name == KeyVariable
            ? FromVariable(value)
            : KeyFile.Read(value, name, files);
    }

    private static string FromVariable(string key)
    {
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
