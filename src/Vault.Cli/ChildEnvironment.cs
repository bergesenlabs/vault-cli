using System.Collections;

namespace Vault.Cli;

/// <summary>
/// The environment <c>vault run</c> gives its child, built in the fixed order
/// ADR 0015 sets under "Environment-variable injection": start from the
/// parent's environment, remove the CLI's own credential variables, refuse a
/// name that collides with what is left, and only then place the resolved
/// values.
/// </summary>
/// <remarks>
/// <para>
/// The first three steps run before any request, so a run that cannot
/// proceed never asks for a disclosure. The parent's own environment is read
/// and never changed: the child's block is a copy.
/// </para>
/// <para>
/// On Windows a variable's name is not case-sensitive, so <c>Path</c> and
/// <c>PATH</c> are one variable and <c>vault_agent_key</c> is the credential
/// variable. Every comparison here follows the platform's rule.
/// </para>
/// </remarks>
internal static class ChildEnvironment
{
    /// <summary>
    /// The credential variables, removed from what the child inherits with
    /// no option to keep them (ADR 0015, and its note of 2026-11-13 for the
    /// credential store's).
    /// </summary>
    public static readonly IReadOnlyList<string> CredentialVariables =
    [
        CliCredential.KeyVariable,
        CliCredential.KeyFileVariable,
        CliCredential.KeyCredentialVariable,
    ];

    /// <summary>
    /// The name comparison of the platform this process runs on.
    /// </summary>
    public static StringComparer PlatformNames { get; } =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>This process's environment, as a snapshot.</summary>
    public static IReadOnlyDictionary<string, string> Current()
    {
        Dictionary<string, string> snapshot = new(PlatformNames);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string name && entry.Value is string value)
            {
                snapshot[name] = value;
            }
        }

        return snapshot;
    }

    /// <summary>
    /// Steps one to three: the parent's environment without the credential
    /// variables, after refusing with 100 a name given twice and a name that
    /// the reduced set already holds. A <c>--secret</c> named like a
    /// credential variable is therefore neither a collision nor stripped:
    /// it is how a child is given a key of its own.
    /// </summary>
    public static Dictionary<string, string> Inherited(
        IReadOnlyDictionary<string, string> parent,
        IReadOnlyList<RunSecret> secrets,
        StringComparer names)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(names);

        Dictionary<string, RunSecret> seen = new(names);
        foreach (RunSecret secret in secrets)
        {
            if (seen.TryGetValue(secret.Name, out RunSecret? earlier))
            {
                throw new CliFailure(
                    CliExitCode.Usage,
                    $"{CliArguments.SecretOption} {secret.Position} names the same variable as"
                        + $" {CliArguments.SecretOption} {earlier.Position}"
                        + (ReferenceEquals(names, StringComparer.OrdinalIgnoreCase)
                            ? ", and names differing only in case are one variable here"
                            : string.Empty));
            }

            seen.Add(secret.Name, secret);
        }

        Dictionary<string, string> inherited = new(names);
        foreach ((string name, string value) in parent)
        {
            inherited[name] = value;
        }

        foreach (string credential in CredentialVariables)
        {
            inherited.Remove(credential);
        }

        foreach (RunSecret secret in secrets)
        {
            if (inherited.ContainsKey(secret.Name))
            {
                throw new CliFailure(
                    CliExitCode.Usage,
                    $"{CliArguments.SecretOption} {secret.Position} names a variable the environment already has,"
                        + " and vault run never replaces one; unset it first or choose another name");
            }
        }

        return inherited;
    }

    /// <summary>
    /// Step four: the resolved values placed under their names, last.
    /// </summary>
    public static void Place(
        Dictionary<string, string> inherited,
        IReadOnlyList<RunSecret> secrets,
        IReadOnlyList<string> values)
    {
        ArgumentNullException.ThrowIfNull(inherited);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(values);
        if (secrets.Count != values.Count)
        {
            throw new CliFailure("a value was not resolved for every name");
        }

        for (int index = 0; index < secrets.Count; index++)
        {
            inherited.Add(secrets[index].Name, values[index]);
        }
    }
}
