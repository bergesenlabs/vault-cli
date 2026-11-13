using System.Net;

namespace Vault.Cli.Tests;

/// <summary>What one in-process <c>vault run</c> produced, and what its child reported.</summary>
internal sealed record RunOutcome(int ExitCode, string Stderr, ChildReport? Child);

/// <summary>
/// Drives <c>vault run</c> in process against a stub handler, starting the
/// real test child (<see cref="TestChild"/>) with the real launcher, so the
/// child's argument vector, environment, and exit status are a real
/// process's.
/// </summary>
/// <remarks>
/// <para>
/// The parent environment is this test host's own, with every credential
/// variable it may hold removed, and then <c>VAULT_URL</c>, a valid
/// <c>VAULT_AGENT_KEY</c>, the child's report path, and the test's own
/// variables. The CLI reads its credential and endpoint through the lookup,
/// which sees that environment without <c>VAULT_AGENT_KEY_FILE</c> and
/// <c>VAULT_AGENT_KEY_CREDENTIAL</c>, so a test can put those in the
/// environment the child would inherit without making the CLI's own
/// credential ambiguous.
/// </para>
/// <para>
/// Every run asserts what no path may break: nothing reaches the CLI's own
/// stdout, stderr is empty or one line, and neither the key nor any value
/// the test names appears on stderr.
/// </para>
/// </remarks>
internal sealed class RunHarness : IDisposable
{
    public const string Value = "s3cret-value-7f2c";

    private readonly string directory = System.IO.Directory.CreateTempSubdirectory("vault-cli-run-").FullName;

    public RunHarness()
    {
        Key = CliHarness.IssuedKey();
        ReportPath = Path.Combine(directory, "report");
    }

    public string Key { get; }

    public string ReportPath { get; }

    public string Folder => directory;

    /// <summary>The test child: the dotnet host, the test assembly, and the marker.</summary>
    public static string[] Child(params string[] arguments)
    {
        return [DotnetHost(), typeof(TestChild).Assembly.Location, TestChild.Marker, .. arguments];
    }

    public static string DotnetHost()
    {
        if (System.Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host && File.Exists(host))
        {
            return host;
        }

        string executable = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        if (System.Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } root
            && File.Exists(Path.Combine(root, executable)))
        {
            return Path.Combine(root, executable);
        }

        return Path.Combine(Path.GetDirectoryName(Environment.ProcessPath!)!, executable);
    }

    /// <summary>
    /// <c>vault run [options...] -- [command...]</c>, with the given variables
    /// added to the parent environment, or removed where the value is
    /// <see langword="null"/>.
    /// </summary>
    public async Task<RunOutcome> RunAsync(
        HttpMessageHandler handler,
        string[] options,
        string[] command,
        IReadOnlyDictionary<string, string?>? variables = null,
        CliInterrupt? interrupt = null,
        ChildLauncher? launcher = null,
        string? workingDirectory = null,
        params string[] secrets)
    {
        Dictionary<string, string> parent = ParentEnvironment(variables);
        using MemoryStream stdout = new();
        using StringWriter stderr = new();
        using CliInterrupt owned = new();
        int exitCode = await VaultCli.RunAsync(new CliInvocation(
            ["run", .. options, "--", .. command],
            name => name is CliCredential.KeyFileVariable or CliCredential.KeyCredentialVariable
                ? null
                : parent.GetValueOrDefault(name),
            stdout,
            stderr,
            interrupt ?? owned,
            _ => handler,
            CliTransport.Timeout,
            KeyFileSystem.Platform,
            CredentialStore.Platform,
            TimeProvider.System,
            ReadEnvironment: () => parent,
            Launcher: launcher,
            WorkingDirectory: workingDirectory));

        string text = stderr.ToString();
        Assert.Empty(stdout.ToArray());
        Assert.True(
            text.Length == 0 || (text.StartsWith("vault: ", StringComparison.Ordinal) && text.EndsWith('\n')
                && text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length == 1),
            "stderr is not empty or one line: " + text);
        foreach (string secret in new[] { Key, Value }.Concat(secrets))
        {
            Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        }

        return new RunOutcome(exitCode, text, ChildReport.Read(ReportPath));
    }

    /// <summary>The environment a run starts from, as <see cref="RunAsync"/> builds it.</summary>
    public Dictionary<string, string> ParentEnvironment(IReadOnlyDictionary<string, string?>? variables = null)
    {
        Dictionary<string, string> parent = new(ChildEnvironment.Current(), ChildEnvironment.PlatformNames);
        foreach (string credential in ChildEnvironment.CredentialVariables)
        {
            parent.Remove(credential);
        }

        parent[CliEndpoint.Variable] = CliHarness.Origin;
        parent[CliCredential.KeyVariable] = Key;
        parent[TestChild.ReportVariable] = ReportPath;
        foreach ((string name, string? value) in variables ?? new Dictionary<string, string?>())
        {
            if (value is null)
            {
                parent.Remove(name);
            }
            else
            {
                parent[name] = value;
            }
        }

        return parent;
    }

    /// <summary>A server that answers every field read with <paramref name="value"/>.</summary>
    public static StubHandler Serving(string value = Value)
    {
        return StubHandler.Answer(HttpStatusCode.OK, Json.Field(value));
    }

    public static string Reference(string field = "Password")
    {
        return $"{CliHarness.EntryId:D}/{field}";
    }

    public void Dispose()
    {
        try
        {
            System.IO.Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
            // A child still closing its report; the system cleans it up.
        }
    }
}
