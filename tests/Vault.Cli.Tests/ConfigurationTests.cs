namespace Vault.Cli.Tests;

/// <summary>
/// The command line, the endpoint, and the credential: everything decided
/// before a request, each refused with its own code and no request at all.
/// </summary>
public sealed class ConfigurationTests
{
    private const string Url = CliEndpoint.Option;

    public static TheoryData<string[]> MalformedCommandLines() =>
    [
        [],
        ["get"],
        ["fetch", "x/y"],
        ["GET", $"{CliHarness.EntryId:D}/Password"],
        ["lists"],
        ["vault", "get"],
        ["get", $"{CliHarness.EntryId:D}/Password", "extra"],
        ["get", $"{CliHarness.EntryId:D}/Password", "--key", "value"],
        ["get", $"{CliHarness.EntryId:D}/Password", "--token=value"],
        ["get", $"{CliHarness.EntryId:D}/Password", "-k"],
        ["get", $"{CliHarness.EntryId:D}/Password", "--totp", "--totp"],
        ["get", $"{CliHarness.EntryId:D}/Password", "--newline", "--newline"],
        ["get", $"{CliHarness.EntryId:D}/Password", "--newline=yes"],
        ["get", $"{CliHarness.EntryId:D}/Password", "--totp=true"],
        ["get", $"{CliHarness.EntryId:D}/Password", Url],
        ["get", $"{CliHarness.EntryId:D}/Password", Url, CliHarness.Origin, Url, CliHarness.Origin],
        ["get", $"{CliHarness.EntryId:D}/Password", $"{Url}={CliHarness.Origin}", Url, CliHarness.Origin],
        ["get", "--"],
    ];

    [Theory]
    [MemberData(nameof(MalformedCommandLines))]
    public async Task AMalformedCommandLineExits100WithNoRequest(string[] arguments)
    {
        string key = CliHarness.IssuedKey();
        StubHandler stub = StubHandler.Value("v");

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key, (CliEndpoint.Variable, null)),
            stub,
            arguments.Contains(Url) || arguments.Any(argument => argument.StartsWith(Url + "=", StringComparison.Ordinal))
                ? arguments
                : [.. arguments, Url, CliHarness.Origin]);

        Assert.Equal(100, run.ExitCode);
        Assert.Empty(stub.Requests);
        Assert.Contains("usage: vault ", run.Stderr, StringComparison.Ordinal);
    }

    /// <summary>
    /// Nothing typed on the command line is repeated into a diagnostic, not
    /// even a word that has the shape of a command or an option name. Vault's
    /// own passphrase generator joins lowercase words with hyphens, so a
    /// passphrase pasted where the command goes looks exactly like one, and
    /// stderr is what a CI log keeps.
    /// </summary>
    [Theory]
    [InlineData("abbey-able-about", "x")]
    [InlineData("get", "--abbey-able-about")]
    [InlineData("get", "--key=abbey-able-about")]
    [InlineData("abbey", "x")]
    [InlineData("get", "-abbey")]
    public async Task NoUnknownCommandOrOptionIsRepeated(string first, string second)
    {
        string key = CliHarness.IssuedKey();

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            StubHandler.Value("v"),
            first == "get" ? CliHarness.Get("Password", second) : [first, second]);

        Assert.Equal(100, run.ExitCode);
        Assert.DoesNotContain("abbey", run.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("--key=", run.Stderr, StringComparison.Ordinal);
        Assert.Equal(
            first == "get"
                ? $"vault: unknown option; {CliArguments.Usage}\n"
                : $"vault: unknown command; {CliArguments.Usage}\n",
            run.Stderr);
    }

    [Fact]
    public async Task TheKeyTypedAsACommandOrOptionIsNotRepeated()
    {
        string key = CliHarness.IssuedKey();

        CliRun asCommand = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            StubHandler.Value("v"),
            key,
            "x");
        CliRun asOption = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            StubHandler.Value("v"),
            CliHarness.Get("Password", $"--{key}"));

        Assert.Equal(100, asCommand.ExitCode);
        Assert.Equal(100, asOption.ExitCode);
    }

    [Theory]
    [InlineData("get", "REF", "--newline", "--totp")]
    [InlineData("--totp", "get", "REF", "--newline")]
    [InlineData("--newline", "--totp", "get", "--", "REF")]
    public async Task OptionsMayComeBeforeOrAfterTheCommand(params string[] arguments)
    {
        string key = CliHarness.IssuedKey();
        StubHandler stub = StubHandler.Answer(System.Net.HttpStatusCode.OK, "{\"code\":\"7\"}");
        string[] resolved = [.. arguments.Select(argument => argument == "REF" ? CliHarness.EntryId.ToString("D") : argument)];

        CliRun run = await CliHarness.RunAsync(CliHarness.Environment(key), stub, resolved);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("7\n"u8.ToArray(), run.Stdout);
    }

    [Fact]
    public async Task UrlTakesItsValueEitherWay()
    {
        string key = CliHarness.IssuedKey();
        StubHandler spaced = StubHandler.Value("v");
        StubHandler joined = StubHandler.Value("v");
        Dictionary<string, string?> environment = CliHarness.Environment(key, (CliEndpoint.Variable, null));

        await CliHarness.RunAsync(environment, spaced, [.. CliHarness.Get(), Url, "https://one.test"]);
        await CliHarness.RunAsync(environment, joined, [.. CliHarness.Get(), $"{Url}=https://two.test:8443"]);

        Assert.Equal("one.test", Assert.Single(spaced.Requests).Uri.Host);
        Assert.Equal(8443, Assert.Single(joined.Requests).Uri.Port);
    }

    [Fact]
    public async Task NeitherEndpointSourceExits100()
    {
        await AssertRefusedBeforeRequest(100, CliHarness.Environment(CliHarness.IssuedKey(), (CliEndpoint.Variable, null)));
    }

    [Fact]
    public async Task BothEndpointSourcesExit100EvenWhenTheyAgree()
    {
        await AssertRefusedBeforeRequest(
            100,
            CliHarness.Environment(CliHarness.IssuedKey()),
            Url,
            CliHarness.Origin);
    }

    /// <summary>
    /// A CI system expands a missing variable to an empty string, so an empty
    /// <c>VAULT_URL</c> is set, and with <c>--url</c> it is two sources.
    /// </summary>
    [Fact]
    public async Task AnEmptyEndpointVariableStillCountsAsSet()
    {
        await AssertRefusedBeforeRequest(
            100,
            CliHarness.Environment(CliHarness.IssuedKey(), (CliEndpoint.Variable, "")),
            Url,
            CliHarness.Origin);
        await AssertRefusedBeforeRequest(
            100,
            CliHarness.Environment(CliHarness.IssuedKey(), (CliEndpoint.Variable, "")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("vault.example.com")]
    [InlineData("https://")]
    [InlineData("https:/vault.example.com")]
    [InlineData("ftp://vault.example.com")]
    [InlineData("file:///etc/passwd")]
    [InlineData("/api/v1")]
    [InlineData("https://vault.example.com/api/v1")]
    [InlineData("https://vault.example.com/?x=1")]
    [InlineData("https://vault.example.com/#top")]
    [InlineData("https://vault.example.com?")]
    [InlineData("https://user:pass@vault.example.com")]
    [InlineData("https://vault.example.com:99999")]
    [InlineData(" https://vault.example.com")]
    [InlineData("https://vault.example.com\n")]
    [InlineData("https://vault example.com")]
    [InlineData("http://user@127.0.0.1")]
    public async Task AMalformedEndpointExits100(string endpoint)
    {
        await AssertRefusedBeforeRequest(
            100,
            CliHarness.Environment(CliHarness.IssuedKey(), (CliEndpoint.Variable, endpoint)));
        await AssertRefusedBeforeRequest(
            100,
            CliHarness.Environment(CliHarness.IssuedKey(), (CliEndpoint.Variable, null)),
            Url,
            endpoint);
    }

    [Theory]
    [InlineData("https://vault.example.com", "https://vault.example.com/")]
    [InlineData("https://vault.example.com/", "https://vault.example.com/")]
    [InlineData("HTTPS://Vault.Example.COM:443", "https://vault.example.com/")]
    [InlineData("https://vault.example.com:8443", "https://vault.example.com:8443/")]
    [InlineData("https://127.0.0.1:8443", "https://127.0.0.1:8443/")]
    [InlineData("https://[::1]:8443/", "https://[::1]:8443/")]
    public void AnOriginIsAccepted(string endpoint, string origin)
    {
        Assert.Equal(origin, CliEndpoint.Resolve(endpoint, null).AbsoluteUri);
        Assert.Equal(origin, CliEndpoint.Resolve(null, endpoint).AbsoluteUri);
    }

    [Theory]
    [InlineData("http://vault.example.com")]
    [InlineData("HTTP://vault.example.com")]
    [InlineData("http://localhost:8080")]
    [InlineData("http://127.0.0.1:8080")]
    [InlineData("http://[::1]:8080")]
    public async Task APlaintextEndpointExits103(string endpoint)
    {
        await AssertRefusedBeforeRequest(
            103,
            CliHarness.Environment(CliHarness.IssuedKey(), (CliEndpoint.Variable, endpoint)));
    }

    /// <summary>
    /// The endpoint is settled before the credential is read, so a plaintext
    /// endpoint is reported as such even when the key is also wrong.
    /// </summary>
    [Fact]
    public async Task TheEndpointIsCheckedBeforeTheCredential()
    {
        await AssertRefusedBeforeRequest(
            103,
            CliHarness.Environment(
                CliHarness.IssuedKey(),
                (CliEndpoint.Variable, "http://127.0.0.1"),
                (CliCredential.KeyVariable, null)));
        await AssertRefusedBeforeRequest(
            100,
            CliHarness.Environment(
                CliHarness.IssuedKey(),
                (CliEndpoint.Variable, null),
                (CliCredential.KeyFileVariable, "/run/secrets/key")));
    }

    public static TheoryData<string, string?, string?> CredentialFailures()
    {
        string issued = CliHarness.IssuedKey();
        return new()
        {
            { "unset", null, null },
            { "empty", "", null },
            { "64 characters", issued[..^1], null },
            { "66 characters", issued + "A", null },
            { "trailing newline", issued + "\n", null },
            { "leading space", " " + issued[1..], null },
            { "wrong marker", "vlt_agnt_" + issued[9..], null },
            { "no full stop", issued.Replace('.', 'A'), null },
            { "full stop moved", issued[..20] + "." + issued[20] + issued[22..], null },
            { "outside base64url", issued[..^1] + "+", null },
            { "padding", issued[..^1] + "=", null },
            { "key file set beside a valid key", issued, "/run/secrets/vault-key" },
            { "key file set empty", issued, "" },
            { "key file set and no key", null, "/run/secrets/vault-key" },
        };
    }

    [Theory]
    [MemberData(nameof(CredentialFailures))]
    public async Task ACredentialFailureExits101WithNoRequest(string name, string? key, string? keyFile)
    {
        _ = name;
        Dictionary<string, string?> environment = CliHarness.Environment(
            CliHarness.IssuedKey(),
            (CliCredential.KeyVariable, key),
            (CliCredential.KeyFileVariable, keyFile));
        if (keyFile is null)
        {
            environment.Remove(CliCredential.KeyFileVariable);
        }

        await AssertRefusedBeforeRequest(101, environment);
    }

    /// <summary>
    /// There is no plaintext exception: the flag ADR 0015 once named is an
    /// unknown option, and a literal loopback address is refused as any
    /// <c>http://</c> endpoint is, with or without it.
    /// </summary>
    [Theory]
    [InlineData("http://127.0.0.1:8080")]
    [InlineData("http://[::1]:8080")]
    [InlineData("https://127.0.0.1:8443")]
    public async Task ThereIsNoPlaintextLoopbackFlag(string endpoint)
    {
        await AssertRefusedBeforeRequest(
            100,
            CliHarness.Environment(CliHarness.IssuedKey(), (CliEndpoint.Variable, endpoint)),
            "--allow-loopback-http");
    }

    /// <summary>
    /// The CLI carries the issued shape itself. It accepts every token the
    /// reference copy of the server's generator issues, and refuses each with
    /// one character removed or one added, wherever the change falls, so the
    /// CLI's check cannot drift looser or tighter than that format without
    /// failing here.
    /// </summary>
    [Fact]
    public void TheShapeAcceptsIssuedTokensAndNothingOneCharacterAway()
    {
        for (int attempt = 0; attempt < 32; attempt++)
        {
            string token = IssuedTokenReference.Generate();

            Assert.True(AgentKeyShape.Matches(token), "An issued token was refused.");
            Assert.Equal(AgentKeyShape.Length, token.Length);
            Assert.True(IssuedTokenReference.TryGetPrefix(token, out string prefix));
            Assert.Equal(AgentKeyShape.Marker.Length + AgentKeyShape.PrefixCharacters, prefix.Length);

            int position = attempt * 2 % token.Length;
            Assert.False(AgentKeyShape.Matches(token.Remove(position, 1)));
            Assert.False(AgentKeyShape.Matches(token[..^1]));
            Assert.False(AgentKeyShape.Matches(token[1..]));
            Assert.False(AgentKeyShape.Matches(token.Insert(position, "A")));
            Assert.False(AgentKeyShape.Matches(token + "A"));
            Assert.False(AgentKeyShape.Matches("A" + token));
        }
    }

    [Fact]
    public async Task TheKeyIsSentOnlyAsTheBearerToken()
    {
        string key = CliHarness.IssuedKey();
        StubHandler stub = StubHandler.Value("v");

        await CliHarness.RunAsync(CliHarness.Environment(key), stub, CliHarness.Get());

        RecordedRequest request = Assert.Single(stub.Requests);
        Assert.Equal("Bearer " + key, request.Authorization);
        Assert.DoesNotContain(key, request.Uri.AbsoluteUri, StringComparison.Ordinal);
    }

    private static async Task AssertRefusedBeforeRequest(
        int expected,
        Dictionary<string, string?> environment,
        params string[] extra)
    {
        int created = 0;
        StubHandler stub = StubHandler.Value("v");

        CliRun run = await CliHarness.RunAsync(
            environment,
            _ =>
            {
                created++;
                return stub;
            },
            null,
            null,
            [.. CliHarness.Get(), .. extra]);

        Assert.Equal(expected, run.ExitCode);
        Assert.Empty(stub.Requests);
        Assert.Equal(0, created);
    }
}
