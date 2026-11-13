using System.Security.Cryptography;
using System.Text;

namespace Vault.Cli;

/// <summary>
/// Reads the agent key from exactly one of its four sources:
/// <c>VAULT_AGENT_KEY</c>, a key file named by <c>VAULT_AGENT_KEY_FILE</c>
/// or by <c>--key-file</c>, or an entry in the operating system's credential
/// store named by <c>VAULT_AGENT_KEY_CREDENTIAL</c> or by
/// <c>--key-credential</c>.
/// </summary>
/// <remarks>
/// <para>
/// There is no option that takes a key, and there never will be: on Linux a
/// process's arguments are readable by every user on the host and are kept in
/// full by audit logs and many CI logs (ADR 0015, "Credential sources").
/// <c>--key-file</c> takes a path and <c>--key-credential</c> a store entry's
/// target name, never a value.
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

    public const string KeyCredentialVariable = "VAULT_AGENT_KEY_CREDENTIAL";

    /// <summary>
    /// <c>cmdkey</c> writes the value as UTF-16LE with no byte order mark and
    /// no terminator. Invalid bytes throw rather than becoming U+FFFD, so a
    /// blob that is not that text is refused as undecodable rather than as a
    /// key of the wrong shape.
    /// </summary>
    private static readonly UnicodeEncoding StoreEncoding =
        new(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);

    /// <summary>
    /// The key, or a credential failure (101). The message never carries the
    /// key, its length, any part of it, the path of a key file, or the target
    /// name of a store entry.
    /// </summary>
    public static string Read(
        Func<string, string?> environment,
        string? keyFileOption,
        string? keyCredentialOption,
        KeyFileSystem files,
        CredentialStore store)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(store);
        (string Name, string? Value)[] sources =
        [
            (KeyVariable, environment(KeyVariable)),
            (KeyFileVariable, environment(KeyFileVariable)),
            (CliArguments.KeyFileOption, keyFileOption),
            (KeyCredentialVariable, environment(KeyCredentialVariable)),
            (CliArguments.KeyCredentialOption, keyCredentialOption),
        ];
        (string Name, string? Value)[] set = [.. sources.Where(source => source.Value is not null)];

        (string name, string value) = set switch
        {
            [] => throw Failure(
                $"no credential: set {KeyVariable}, {KeyFileVariable}, or {KeyCredentialVariable},"
                    + $" or pass {CliArguments.KeyFileOption} or {CliArguments.KeyCredentialOption}"),
            [var only] => (only.Name, only.Value!),
            _ => throw Failure(
                $"more than one credential source is set ({string.Join(", ", set.Select(source => source.Name))});"
                    + " give exactly one"),
        };

        if (value.Length == 0)
        {
            throw Failure($"{name} is set but empty");
        }

        return name switch
        {
            KeyVariable => FromVariable(value),
            KeyCredentialVariable or CliArguments.KeyCredentialOption => FromStore(value, name, store),
            _ => KeyFile.Read(value, name, files),
        };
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

    /// <summary>
    /// Reads the generic credential <paramref name="target"/> names, decodes
    /// it as UTF-16LE, and holds it to the issued shape.
    /// </summary>
    /// <remarks>
    /// No diagnostic names the target, for the reason none names a key file's
    /// path or repeats an unknown option: a key pasted where the target
    /// belongs would otherwise land in a CI log. The source is named instead.
    /// The blob is cleared once the key has been taken from it, which, as for
    /// a key file, is hygiene and not a control.
    /// </remarks>
    private static string FromStore(string target, string source, CredentialStore store)
    {
        if (target.Contains('\0', StringComparison.Ordinal))
        {
            throw Failure($"{source} holds a NUL character, which no credential's target name can");
        }

        StoredCredential stored = store.ReadGeneric(target);
        switch (stored.Status)
        {
            case StoredCredentialStatus.Unsupported:
                throw Failure(
                    $"{source} names an entry in the credential store, and the credential-store source"
                        + " is supported on Windows in this release");
            case StoredCredentialStatus.Missing:
                throw Failure(
                    $"{source} names no generic credential in Windows Credential Manager;"
                        + " create it with cmdkey /generic:<target> /user:<label> /pass");
            case StoredCredentialStatus.Failed:
                throw Failure(
                    $"the generic credential named by {source} could not be read from Windows Credential Manager"
                        + $" (error {stored.Error})");
        }

        byte[] blob = stored.Blob!;
        try
        {
            if (blob.Length == 0)
            {
                throw Failure($"the generic credential named by {source} is empty");
            }

            if (Decode(blob) is not string key)
            {
                throw Failure(
                    $"the generic credential named by {source} is not UTF-16LE text, as cmdkey writes it");
            }

            if (!AgentKeyShape.Matches(key))
            {
                throw Failure(
                    $"the generic credential named by {source} does not hold an agent key: expected"
                        + $" {AgentKeyShape.Marker} and {AgentKeyShape.Length} characters in all,"
                        + " exactly as Vault issued it");
            }

            return key;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(blob);
        }
    }

    /// <summary>The blob as UTF-16LE text, or <see langword="null"/> when it is not.</summary>
    private static string? Decode(byte[] blob)
    {
        if (blob.Length % 2 != 0)
        {
            return null;
        }

        try
        {
            return StoreEncoding.GetString(blob);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private static CliFailure Failure(string message)
    {
        return new CliFailure(CliExitCode.Credential, message);
    }
}
