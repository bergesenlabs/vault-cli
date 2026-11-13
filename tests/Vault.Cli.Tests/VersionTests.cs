namespace Vault.Cli.Tests;

/// <summary>
/// <c>vault --version</c>: the release a binary is, read from the assembly
/// version the release workflow stamps from its tag.
/// </summary>
public sealed class VersionTests
{
    private static readonly Dictionary<string, string?> NoConfiguration = new(StringComparer.Ordinal);

    /// <summary>
    /// Alone, it prints <c>vault MAJOR.MINOR.PATCH</c> and exits 0 with no
    /// key and no endpoint configured, and never builds a handler, so it
    /// sends nothing anywhere.
    /// </summary>
    [Fact]
    public async Task VersionAlonePrintsTheReleaseWithoutConfigurationOrARequest()
    {
        Version version = typeof(VaultCli).Assembly.GetName().Version!;

        CliRun run = await CliHarness.RunAsync(NoConfiguration, NoHandler, null, null, "--version");

        Assert.Equal(0, run.ExitCode);
        Assert.Equal($"vault {version.Major}.{version.Minor}.{version.Build}\n", run.StdoutText);
        Assert.Matches(@"^vault \d+\.\d+\.\d+\n\z", run.StdoutText);
    }

    /// <summary>
    /// The version it prints is the one the user agent carries, so a request
    /// the server records names the same release <c>--version</c> does.
    /// </summary>
    [Fact]
    public async Task TheVersionIsTheOneTheUserAgentCarries()
    {
        CliRun run = await CliHarness.RunAsync(NoConfiguration, NoHandler, null, null, "--version");

        Assert.Equal($"{CliTransport.UserAgentProduct}/{run.StdoutText["vault ".Length..^1]}", CliTransport.UserAgent);
    }

    /// <summary>
    /// Anywhere but alone it is not a version request: beside a command, after
    /// one, repeated, or in another case, it is an unknown option or argument,
    /// 100, with nothing on stdout and no request.
    /// </summary>
    [Theory]
    [InlineData("--version", "vaults")]
    [InlineData("vaults", "--version")]
    [InlineData("--version", "--version")]
    [InlineData("--VERSION")]
    [InlineData("-version")]
    [InlineData("version")]
    public async Task VersionBesideAnythingElseIsAUsageError(params string[] arguments)
    {
        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(CliHarness.IssuedKey()),
            NoHandler,
            null,
            null,
            arguments);

        Assert.Equal(100, run.ExitCode);
    }

    private static HttpMessageHandler NoHandler(System.Net.IWebProxy? proxy)
    {
        throw new InvalidOperationException("--version must not build a handler.");
    }
}
