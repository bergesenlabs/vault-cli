using System.Net;
using System.Text;

namespace Vault.Cli.Tests;

/// <summary>
/// What one in-process run of the CLI produced.
/// </summary>
internal sealed record CliRun(int ExitCode, byte[] Stdout, string Stderr)
{
    public string StdoutText => Encoding.UTF8.GetString(Stdout);
}

/// <summary>
/// Drives <see cref="VaultCli.RunAsync"/> the way <c>Program</c> does, with
/// the environment, the handler, and the timeout injected, and, where a test
/// gives them, the key-file system, the credential store, and the clock.
/// </summary>
/// <remarks>
/// Every run asserts the two properties no path may break, whatever the test
/// is about: a failure writes nothing to stdout and exactly one line to
/// stderr, and the token never reaches either stream.
/// </remarks>
internal static class CliHarness
{
    public const string Origin = "https://vault.test";

    public static readonly Guid EntryId = Guid.Parse("3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c");

    public static string IssuedKey()
    {
        return IssuedTokenReference.Generate();
    }

    /// <summary>
    /// An environment holding a valid key and endpoint, with the given
    /// variables replaced; a <see langword="null"/> value unsets one.
    /// </summary>
    public static Dictionary<string, string?> Environment(
        string key,
        params (string Name, string? Value)[] overrides)
    {
        Dictionary<string, string?> environment = new(StringComparer.Ordinal)
        {
            [CliCredential.KeyVariable] = key,
            [CliEndpoint.Variable] = Origin,
        };
        foreach ((string name, string? value) in overrides)
        {
            environment[name] = value;
        }

        return environment;
    }

    public static Task<CliRun> RunAsync(
        IReadOnlyDictionary<string, string?> environment,
        HttpMessageHandler handler,
        params string[] arguments)
    {
        return RunAsync(environment, _ => handler, null, null, arguments);
    }

    public static Task<CliRun> RunAsync(
        IReadOnlyDictionary<string, string?> environment,
        Func<IWebProxy?, HttpMessageHandler> createHandler,
        TimeSpan? timeout,
        CliInterrupt? interrupt,
        params string[] arguments)
    {
        return RunAsync(environment, createHandler, timeout, interrupt, null, null, arguments);
    }

    /// <summary>
    /// A run whose stdout is, or is not, a terminal, for the choice between a
    /// listing's table and its JSON.
    /// </summary>
    public static Task<CliRun> RunAsync(
        IReadOnlyDictionary<string, string?> environment,
        HttpMessageHandler handler,
        bool stdoutIsTerminal,
        params string[] arguments)
    {
        return RunAsync(environment, _ => handler, null, null, null, null, arguments, stdoutIsTerminal);
    }

    public static async Task<CliRun> RunAsync(
        IReadOnlyDictionary<string, string?> environment,
        Func<IWebProxy?, HttpMessageHandler> createHandler,
        TimeSpan? timeout,
        CliInterrupt? interrupt,
        KeyFileSystem? keyFiles,
        TimeProvider? time,
        string[] arguments,
        bool stdoutIsTerminal = false,
        CredentialStore? credentials = null,
        IReadOnlyList<string>? secrets = null,
        Stream? stdin = null,
        bool stdinIsTerminal = false,
        Func<Stream>? openStdin = null)
    {
        using MemoryStream stdout = new();
        using StringWriter stderr = new();
        using CliInterrupt owned = new();
        CliInterrupt used = interrupt ?? owned;
        int exitCode = await VaultCli.RunAsync(new CliInvocation(
            arguments,
            name => environment.TryGetValue(name, out string? value) ? value : null,
            stdout,
            stderr,
            used,
            createHandler,
            timeout ?? CliTransport.Timeout,
            keyFiles ?? KeyFileSystem.Platform,
            credentials ?? CredentialStore.Platform,
            time ?? TimeProvider.System,
            stdoutIsTerminal,
            openStdin ?? (stdin is null ? null : () => stdin),
            stdinIsTerminal));

        CliRun run = new(exitCode, stdout.ToArray(), stderr.ToString());
        AssertContract(run, environment, secrets ?? []);
        return run;
    }

    /// <summary>
    /// A run whose stdout is <paramref name="stdout"/>, for a test about the
    /// write itself. Stderr is still one line that never holds the token.
    /// </summary>
    public static async Task<(int ExitCode, string Stderr)> RunWithStdoutAsync(
        IReadOnlyDictionary<string, string?> environment,
        HttpMessageHandler handler,
        Stream stdout,
        CliInterrupt interrupt,
        params string[] arguments)
    {
        using StringWriter stderr = new();
        int exitCode = await VaultCli.RunAsync(new CliInvocation(
            arguments,
            name => environment.TryGetValue(name, out string? value) ? value : null,
            stdout,
            stderr,
            interrupt,
            _ => handler,
            CliTransport.Timeout,
            KeyFileSystem.Platform,
            CredentialStore.Platform,
            TimeProvider.System));

        string text = stderr.ToString();
        Assert.Single(text.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.DoesNotContain(environment[CliCredential.KeyVariable]!, text, StringComparison.Ordinal);
        return (exitCode, text);
    }

    /// <summary>
    /// The arguments for <c>vault get</c> on the id form of
    /// <see cref="EntryId"/> and <paramref name="field"/>.
    /// </summary>
    public static string[] Get(string field = "Password", params string[] options)
    {
        return ["get", $"{EntryId:D}/{EntryReference.Escape(field)}", .. options];
    }

    private static void AssertContract(
        CliRun run,
        IReadOnlyDictionary<string, string?> environment,
        IReadOnlyList<string> secrets)
    {
        if (run.ExitCode != 0)
        {
            Assert.Empty(run.Stdout);
            Assert.StartsWith("vault: ", run.Stderr, StringComparison.Ordinal);
            Assert.EndsWith("\n", run.Stderr, StringComparison.Ordinal);
            Assert.Single(run.Stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        }
        else
        {
            Assert.Empty(run.Stderr);
            Assert.NotEmpty(run.Stdout);
        }

        if (environment.TryGetValue(CliCredential.KeyVariable, out string? key)
            && !string.IsNullOrEmpty(key))
        {
            Assert.DoesNotContain(key, run.Stderr, StringComparison.Ordinal);
            Assert.DoesNotContain(key, run.StdoutText, StringComparison.Ordinal);
        }

        // A key that reached the CLI some other way, such as from a
        // credential store, is held out of both streams too, whole and by
        // either end, so a diagnostic that quotes part of it fails here.
        foreach (string secret in secrets)
        {
            foreach (string part in new[] { secret, secret[..20], secret[^20..] })
            {
                Assert.DoesNotContain(part, run.Stderr, StringComparison.Ordinal);
                Assert.DoesNotContain(part, run.StdoutText, StringComparison.Ordinal);
            }
        }
    }
}
