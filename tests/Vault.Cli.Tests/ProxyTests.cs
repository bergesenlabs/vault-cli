using System.Net;
using System.Security.Cryptography.X509Certificates;

namespace Vault.Cli.Tests;

/// <summary>
/// The HTTPS proxy rules, on the wire: a recording <c>CONNECT</c> proxy on a
/// loopback port, the CLI's own handler, and a TLS origin whose certificate
/// the test trusts. What the proxy records and what the origin serves are
/// observed from the sockets, not from a stub that replaces the handler.
/// </summary>
/// <remarks>
/// These pass the proxy variables to the CLI through its injected
/// environment. That the runtime itself reads none of them from the real
/// process environment is <see cref="ProcessTests"/>'s to show.
/// </remarks>
public sealed class ProxyTests
{
    [Theory]
    [InlineData(CliProxy.Variable)]
    [InlineData(CliProxy.LowerVariable)]
    public async Task AnHttpsProxyCarriesTheRequestThroughATunnel(string variable)
    {
        using X509Certificate2 certificate = TestCertificates.CreateServerCertificate();
        await using TlsServer origin = new(certificate, _ => TlsServer.Json("{\"value\":\"tunnelled\"}"));
        await using ConnectProxy proxy = new();

        CliRun run = await Run(certificate, origin, (variable, proxy.Address));

        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Equal("tunnelled"u8.ToArray(), run.Stdout);
        string head = Assert.Single(await proxy.HeadsAsync());
        Assert.StartsWith($"CONNECT 127.0.0.1:{origin.Port} HTTP/1.1\r\n", head, StringComparison.Ordinal);
        Assert.DoesNotContain("Authorization", head, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(Assert.Single(await origin.ConnectionsAsync()).RequestHead);
    }

    /// <summary>
    /// The uppercase variable is the one honoured when both are set; the
    /// lowercase one is read only when the uppercase one is unset.
    /// </summary>
    [Fact]
    public async Task TheUppercaseVariableWinsWhenBothAreSet()
    {
        using X509Certificate2 certificate = TestCertificates.CreateServerCertificate();
        await using TlsServer origin = new(certificate, _ => TlsServer.Json("{\"value\":\"v\"}"));
        await using ConnectProxy upper = new();
        await using ConnectProxy lower = new();

        CliRun run = await Run(
            certificate,
            origin,
            (CliProxy.Variable, upper.Address),
            (CliProxy.LowerVariable, lower.Address));

        Assert.Equal(0, run.ExitCode);
        Assert.Single(await upper.HeadsAsync());
        Assert.Empty(await lower.HeadsAsync());
    }

    public static TheoryData<string, string> Bypassing()
    {
        return new()
        {
            { CliProxy.BypassVariable, "127.0.0.1" },
            { CliProxy.BypassVariable, "*" },
            { CliProxy.BypassVariable, "example.com, 127.0.0.1" },
            { CliProxy.LowerBypassVariable, "127.0.0.1" },
            { CliProxy.BypassVariable, "127.0.0.1:PORT" },
        };
    }

    [Theory]
    [MemberData(nameof(Bypassing))]
    public async Task AHostInNoProxyGoesDirect(string variable, string list)
    {
        using X509Certificate2 certificate = TestCertificates.CreateServerCertificate();
        await using TlsServer origin = new(certificate, _ => TlsServer.Json("{\"value\":\"direct\"}"));
        await using ConnectProxy proxy = new();

        CliRun run = await Run(
            certificate,
            origin,
            (CliProxy.Variable, proxy.Address),
            (variable, list.Replace("PORT", origin.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)));

        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Equal("direct"u8.ToArray(), run.Stdout);
        Assert.Empty(await proxy.HeadsAsync());
    }

    /// <summary>
    /// The control for the test above: an entry for another host, or for the
    /// right host on another port, leaves the request on the proxy.
    /// </summary>
    [Theory]
    [InlineData("example.com")]
    [InlineData("127.0.0.2")]
    [InlineData("127.0.0.1:1")]
    public async Task ANoProxyEntryForAnotherHostLeavesTheProxyInUse(string list)
    {
        using X509Certificate2 certificate = TestCertificates.CreateServerCertificate();
        await using TlsServer origin = new(certificate, _ => TlsServer.Json("{\"value\":\"v\"}"));
        await using ConnectProxy proxy = new();

        CliRun run = await Run(
            certificate,
            origin,
            (CliProxy.Variable, proxy.Address),
            (CliProxy.BypassVariable, list));

        Assert.Equal(0, run.ExitCode);
        Assert.Single(await proxy.HeadsAsync());
    }

    /// <summary>
    /// Every variable but the two HTTPS ones is ignored, so a request with
    /// only these set goes straight to the origin.
    /// </summary>
    [Theory]
    [InlineData("HTTP_PROXY")]
    [InlineData("http_proxy")]
    [InlineData("ALL_PROXY")]
    [InlineData("all_proxy")]
    public async Task NoOtherProxyVariableIsHonoured(string variable)
    {
        using X509Certificate2 certificate = TestCertificates.CreateServerCertificate();
        await using TlsServer origin = new(certificate, _ => TlsServer.Json("{\"value\":\"direct\"}"));
        await using ConnectProxy proxy = new();

        CliRun run = await Run(certificate, origin, (variable, proxy.Address));

        Assert.Equal(0, run.ExitCode);
        Assert.Empty(await proxy.HeadsAsync());
        Assert.Single(await origin.ConnectionsAsync());
    }

    /// <summary>
    /// A proxy that answers the tunnel and then presents its own certificate
    /// is a server the CLI does not trust: 102, and the token never sent.
    /// </summary>
    [Fact]
    public async Task AProxyThatTerminatesTlsExits102()
    {
        using X509Certificate2 certificate = TestCertificates.CreateServerCertificate();
        using X509Certificate2 interceptor = TestCertificates.CreateServerCertificate();
        await using TlsServer origin = new(certificate, _ => TlsServer.Json("{\"value\":\"must not\"}"));
        await using ConnectProxy proxy = new(interceptWith: interceptor);

        CliRun run = await Run(certificate, origin, (CliProxy.Variable, proxy.Address));

        Assert.Equal(
            $"vault: the TLS handshake through the proxy {CliProxy.Variable} names failed: the endpoint's"
                + " certificate, or one the proxy presented in its place, is not trusted, or the proxy's own TLS failed\n",
            run.Stderr);
        Assert.Equal(102, run.ExitCode);
        Assert.Single(await proxy.HeadsAsync());
        Assert.Equal(0, proxy.InterceptedApplicationBytes);
        Assert.Empty(await origin.ConnectionsAsync());
    }

    [Fact]
    public async Task AProxyThatRefusesTheTunnelExits102()
    {
        using X509Certificate2 certificate = TestCertificates.CreateServerCertificate();
        await using TlsServer origin = new(certificate, _ => TlsServer.Json("{\"value\":\"must not\"}"));
        await using ConnectProxy proxy = new(refuse: true);

        CliRun run = await Run(certificate, origin, (CliProxy.Variable, proxy.Address));

        Assert.Equal(102, run.ExitCode);
        Assert.Equal(
            $"vault: the proxy {CliProxy.Variable} names did not open a tunnel to the endpoint\n",
            run.Stderr);
        Assert.Single(await proxy.HeadsAsync());
        Assert.Empty(await origin.ConnectionsAsync());
    }

    /// <summary>
    /// A proxy that cannot be reached is named as the failure, by its
    /// variable, and not reported as the endpoint being unreachable: through
    /// a tunnel the proxy is the only host the CLI connects to.
    /// </summary>
    [Fact]
    public async Task AnUnreachableProxyIsNamedRatherThanTheEndpoint()
    {
        using X509Certificate2 certificate = TestCertificates.CreateServerCertificate();
        await using TlsServer origin = new(certificate, _ => TlsServer.Json("{\"value\":\"must not\"}"));
        string closed = $"http://127.0.0.1:{QuietListener.ClosedPort()}";

        CliRun run = await Run(certificate, origin, (CliProxy.Variable, closed));

        Assert.Equal($"vault: could not connect to the proxy {CliProxy.Variable} names\n", run.Stderr);
        Assert.Equal(102, run.ExitCode);
        Assert.Empty(await origin.ConnectionsAsync());
    }

    [Fact]
    public async Task AnUnresolvableProxyIsNamedRatherThanTheEndpoint()
    {
        using X509Certificate2 certificate = TestCertificates.CreateServerCertificate();
        await using TlsServer origin = new(certificate, _ => TlsServer.Json("{\"value\":\"must not\"}"));

        CliRun run = await Run(
            certificate,
            origin,
            (CliProxy.LowerVariable, "http://proxy.vault-cli-509.invalid:3128"));

        Assert.Equal(
            $"vault: the host name of the proxy {CliProxy.LowerVariable} names could not be resolved\n",
            run.Stderr);
        Assert.Equal(102, run.ExitCode);
    }

    /// <summary>
    /// A proxy variable that names something other than an HTTP proxy, a
    /// TLS port or an SSH server, answers the <c>CONNECT</c> with bytes that
    /// are not HTTP, read as an invalid response or as one that ended early
    /// depending on its length and the platform. Either is the proxy's
    /// failure, 102, named as such, and not the server's 110.
    /// </summary>
    [Theory]
    [InlineData("tls alert", "15030100020246")]
    [InlineData("ssh banner", "5353482D322E302D4F70656E5353480D0A")]
    [InlineData("socks reply", "05FF")]
    [InlineData("an invalid status line", "485454502F312E3120626F67757320737461747573206C696E650D0A0D0A")]
    public async Task AProxyThatIsNotAnHttpProxyIsNamedAs102(string name, string hex)
    {
        _ = name;
        using X509Certificate2 certificate = TestCertificates.CreateServerCertificate();
        await using TlsServer origin = new(certificate, _ => TlsServer.Json("{\"value\":\"must not\"}"));
        await using ConnectProxy proxy = new(answerWith: Convert.FromHexString(hex));

        CliRun run = await Run(certificate, origin, (CliProxy.Variable, proxy.Address));

        Assert.Equal(
            $"vault: no complete HTTP response came back through the proxy {CliProxy.Variable} names;"
                + " check that it names an HTTP proxy, not a TLS or other port\n",
            run.Stderr);
        Assert.Equal(102, run.ExitCode);
        Assert.Empty(await origin.ConnectionsAsync());
    }

    /// <summary>
    /// The control for the test above: the same bytes from the endpoint
    /// itself, reached direct over a TLS connection it trusts, never mention
    /// a proxy. Each is the server's malformed response, 110, or an early
    /// end, 102, depending on its length and the platform.
    /// </summary>
    [Theory]
    [InlineData("tls alert", "15030100020246", false)]
    [InlineData("ssh banner", "5353482D322E302D4F70656E5353480D0A", true)]
    [InlineData("socks reply", "05FF", false)]
    [InlineData("an invalid status line", "485454502F312E3120626F67757320737461747573206C696E650D0A0D0A", true)]
    public async Task TheSameBytesFromTheEndpointDirectAreTheEndpoints(string name, string hex, bool completeLine)
    {
        _ = name;
        using X509Certificate2 certificate = TestCertificates.CreateServerCertificate();
        string bytes = System.Text.Encoding.Latin1.GetString(Convert.FromHexString(hex));
        await using TlsServer origin = new(certificate, _ => bytes);

        CliRun run = await Run(certificate, origin);

        // A complete line the status parser rejects is always the server's
        // malformed response. A short reply may end before a line does, as
        // it does on Windows, and is then an early end; either way, direct,
        // nothing mentions a proxy.
        bool malformed = run.Stderr == "vault: the server's response was not valid HTTP\n";
        Assert.True(
            malformed || (!completeLine && run.Stderr == "vault: the connection to the endpoint failed\n"),
            run.Stderr);
        Assert.Equal(malformed ? 110 : 102, run.ExitCode);
        Assert.NotNull(Assert.Single(await origin.ConnectionsAsync()).RequestHead);
    }

    /// <summary>
    /// Once the tunnel has reached the endpoint, the endpoint's own reply is
    /// judged as it would be direct: one that is not HTTP is the server's
    /// 110, not the proxy's 102, though it came through a proxy.
    /// </summary>
    [Fact]
    public async Task ABadReplyFromTheEndpointThroughAWorkingTunnelIsTheServers()
    {
        using X509Certificate2 certificate = TestCertificates.CreateServerCertificate();
        await using TlsServer origin = new(certificate, _ => "SSH-2.0-OpenSSH\r\n");
        await using ConnectProxy proxy = new();

        CliRun run = await Run(certificate, origin, (CliProxy.Variable, proxy.Address));

        Assert.Equal("vault: the server's response was not valid HTTP\n", run.Stderr);
        Assert.Equal(110, run.ExitCode);
        Assert.Single(await proxy.HeadsAsync());
        Assert.NotNull(Assert.Single(await origin.ConnectionsAsync()).RequestHead);
    }

    /// <summary>
    /// An attempt is judged by its own connection. The endpoint answers the
    /// first through the tunnel with a 429 and closes; the retry's new
    /// <c>CONNECT</c> is answered with an SSH banner. That is the proxy's
    /// failure, 102, though the endpoint had answered the attempt before.
    /// </summary>
    [Fact]
    public async Task AProxyFailureOnARetrysNewConnectionIsTheProxys()
    {
        using X509Certificate2 certificate = TestCertificates.CreateServerCertificate();
        await using TlsServer origin = new(
            certificate,
            _ => TlsServer.Json("{}", 429, "Retry-After: 0\r\n"));
        await using ConnectProxy proxy = new(
            answerWith: Convert.FromHexString("5353482D322E302D4F70656E5353480D0A"),
            answerFromConnection: 2);

        CliRun run = await Run(certificate, origin, (CliProxy.Variable, proxy.Address));

        Assert.Equal(
            $"vault: no complete HTTP response came back through the proxy {CliProxy.Variable} names;"
                + " check that it names an HTTP proxy, not a TLS or other port\n",
            run.Stderr);
        Assert.Equal(102, run.ExitCode);
        Assert.Equal(2, (await proxy.HeadsAsync()).Length);
        Assert.NotNull(Assert.Single(await origin.ConnectionsAsync()).RequestHead);
    }

    /// <summary>
    /// The handler resends a request by itself, on a new connection, when one
    /// closes before any byte of a response. Through a proxy each resend opens
    /// a new tunnel. Here the first tunnel reaches the endpoint, which reads
    /// the request and closes, and the resend's <c>CONNECT</c> is answered
    /// with an SSH banner: the proxy's 102, judged by the resend's own
    /// connection and not by the first one's.
    /// </summary>
    [Fact]
    public async Task AHandlerResendIsJudgedByItsOwnConnection()
    {
        using X509Certificate2 certificate = TestCertificates.CreateServerCertificate();
        await using TlsServer origin = new(certificate, _ => string.Empty);
        await using ConnectProxy proxy = new(
            answerWith: Convert.FromHexString("5353482D322E302D4F70656E5353480D0A"),
            answerFromConnection: 2);

        CliRun run = await Run(certificate, origin, (CliProxy.Variable, proxy.Address));

        Assert.Equal(
            $"vault: no complete HTTP response came back through the proxy {CliProxy.Variable} names;"
                + " check that it names an HTTP proxy, not a TLS or other port\n",
            run.Stderr);
        Assert.Equal(102, run.ExitCode);
        Assert.Equal(2, (await proxy.HeadsAsync()).Length);
        Assert.Single(await origin.ConnectionsAsync());
    }

    /// <summary>
    /// A proxy that closes every <c>CONNECT</c> without answering sees the
    /// handler resend it, and resend the request around it, as docs/cli.md
    /// says: more than one and at most 16 in one attempt, and the run ends as
    /// the proxy's failure, 102.
    /// </summary>
    [Fact]
    public async Task AProxyThatClosesEveryConnectSeesABoundedNumber()
    {
        using X509Certificate2 certificate = TestCertificates.CreateServerCertificate();
        await using TlsServer origin = new(certificate, _ => TlsServer.Json("{\"value\":\"must not\"}"));
        await using ConnectProxy proxy = new(answerWith: []);

        CliRun run = await Run(certificate, origin, (CliProxy.Variable, proxy.Address));

        Assert.Equal(102, run.ExitCode);
        Assert.Contains($"the proxy {CliProxy.Variable} names", run.Stderr, StringComparison.Ordinal);
        string[] heads = await proxy.HeadsAsync();
        Assert.InRange(heads.Length, 2, 16);
        Assert.All(heads, head => Assert.StartsWith($"CONNECT 127.0.0.1:{origin.Port} ", head, StringComparison.Ordinal));
        Assert.Empty(await origin.ConnectionsAsync());
    }

    /// <summary>
    /// Connections are never reused, even by an endpoint that keeps them
    /// open. A 429 the endpoint answers on a kept-alive connection is
    /// followed, through a working tunnel, by a reply that is not HTTP on the
    /// retry: that retry opened its own tunnel and reached the endpoint, so
    /// the reply is the server's 110. Reusing the first connection would have
    /// left the retry unmarked and blamed the proxy.
    /// </summary>
    [Fact]
    public async Task ARetryThroughAWorkingTunnelOpensItsOwnConnection()
    {
        int answered = 0;
        using X509Certificate2 certificate = TestCertificates.CreateServerCertificate();
        await using TlsServer origin = new(
            certificate,
            _ => Interlocked.Increment(ref answered) == 1
                ? TlsServer.Json("{}", 429, "Retry-After: 0\r\n", close: false)
                : "SSH-2.0-OpenSSH\r\n",
            keepAlive: true);
        await using ConnectProxy proxy = new();

        CliRun run = await Run(certificate, origin, (CliProxy.Variable, proxy.Address));

        Assert.Equal("vault: the server's response was not valid HTTP\n", run.Stderr);
        Assert.Equal(110, run.ExitCode);
        Assert.Equal(2, (await proxy.HeadsAsync()).Length);
        Assert.All(await origin.ConnectionsAsync(), connection => Assert.Equal(1, connection.Requests));
        Assert.Equal(2, (await origin.ConnectionsAsync()).Length);
    }

    /// <summary>
    /// A 200 whose body is cut short through a working tunnel is the
    /// connection's failure, 102, named as the endpoint's through the proxy,
    /// and not advice to check that the proxy is an HTTP proxy: one already
    /// answered end to end.
    /// </summary>
    [Fact]
    public async Task ABodyCutShortThroughAWorkingTunnelIsNotBlamedOnTheProxySetting()
    {
        using X509Certificate2 certificate = TestCertificates.CreateServerCertificate();
        await using TlsServer origin = new(
            certificate,
            _ => "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 100\r\nConnection: close\r\n\r\n{\"va");
        await using ConnectProxy proxy = new();

        CliRun run = await Run(certificate, origin, (CliProxy.Variable, proxy.Address));

        Assert.Equal(
            $"vault: the connection to the endpoint through the proxy {CliProxy.Variable} names failed\n",
            run.Stderr);
        Assert.Equal(102, run.ExitCode);
        Assert.Single(await proxy.HeadsAsync());
    }

    /// <summary>
    /// The control for the two tests above: an endpoint the bypass list
    /// sends direct keeps the endpoint's own message, though the proxy named
    /// is just as unreachable.
    /// </summary>
    [Fact]
    public async Task ABypassedEndpointKeepsTheEndpointsOwnMessage()
    {
        int closedOrigin = QuietListener.ClosedPort();

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(
                CliHarness.IssuedKey(),
                (CliEndpoint.Variable, $"https://127.0.0.1:{closedOrigin}"),
                (CliProxy.Variable, $"http://127.0.0.1:{QuietListener.ClosedPort()}"),
                (CliProxy.BypassVariable, "127.0.0.1")),
            CliTransport.CreateHandler,
            TimeSpan.FromSeconds(15),
            null,
            CliHarness.Get());

        Assert.Equal("vault: could not connect to the endpoint\n", run.Stderr);
        Assert.Equal(102, run.ExitCode);
    }

    /// <summary>
    /// The user name and password in the proxy URL are sent to the proxy
    /// only once it asks with 407, never on the first <c>CONNECT</c>, and
    /// then as Basic credentials it accepts.
    /// </summary>
    [Fact]
    public async Task ProxyCredentialsAreSentOnlyWhenTheProxyAsks()
    {
        using X509Certificate2 certificate = TestCertificates.CreateServerCertificate();
        await using TlsServer origin = new(certificate, _ => TlsServer.Json("{\"value\":\"authenticated\"}"));
        string basic = Convert.ToBase64String("build bot:p@ss"u8.ToArray());
        await using ConnectProxy proxy = new(requireBasic: basic);

        CliRun run = await Run(
            certificate,
            origin,
            (CliProxy.Variable, $"http://build%20bot:p%40ss@127.0.0.1:{proxy.Port}"));

        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Equal("authenticated"u8.ToArray(), run.Stdout);
        string[] heads = await proxy.HeadsAsync();
        Assert.Equal(2, heads.Length);
        Assert.DoesNotContain("Proxy-Authorization", heads[0], StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"Proxy-Authorization: Basic {basic}", heads[1], StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The control for the test above: without credentials the same proxy's
    /// 407 is a tunnel it did not open, 102.
    /// </summary>
    [Fact]
    public async Task AProxyThatAsksForCredentialsNobodyGaveExits102()
    {
        using X509Certificate2 certificate = TestCertificates.CreateServerCertificate();
        await using TlsServer origin = new(certificate, _ => TlsServer.Json("{\"value\":\"must not\"}"));
        await using ConnectProxy proxy = new(requireBasic: Convert.ToBase64String("u:p"u8.ToArray()));

        CliRun run = await Run(certificate, origin, (CliProxy.Variable, proxy.Address));

        Assert.Equal(102, run.ExitCode);
        Assert.Single(await proxy.HeadsAsync());
        Assert.Empty(await origin.ConnectionsAsync());
    }

    /// <summary>
    /// A proxy's user name and password are never repeated: not when the
    /// proxy cannot be reached, and not when the value is not a proxy URL.
    /// </summary>
    [Theory]
    [InlineData("http://proxy-user:pr0xy-pa55@127.0.0.1:PORT", 102)]
    [InlineData("socks5://proxy-user:pr0xy-pa55@127.0.0.1:1080", 100)]
    [InlineData("http://proxy-user:pr0xy-pa55@127.0.0.1:1080/path", 100)]
    [InlineData("http://proxy-user:pr0xy-pa55@127.0.0.1:1080?x=1", 100)]
    [InlineData("http://proxy-user:pr0xy pa55@127.0.0.1:1080", 100)]
    public async Task NoDiagnosticRepeatsTheProxyValue(string value, int expected)
    {
        int created = 0;
        StubHandler stub = StubHandler.Value("v");
        string proxy = value.Replace(
            "PORT",
            QuietListener.ClosedPort().ToString(System.Globalization.CultureInfo.InvariantCulture),
            StringComparison.Ordinal);

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(
                CliHarness.IssuedKey(),
                (CliEndpoint.Variable, "https://127.0.0.1:9"),
                (CliProxy.Variable, proxy)),
            handlerProxy =>
            {
                created++;
                return CliTransport.CreateHandler(handlerProxy);
            },
            TimeSpan.FromSeconds(15),
            null,
            CliHarness.Get());

        Assert.Equal(expected, run.ExitCode);
        Assert.DoesNotContain("proxy-user", run.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("pr0xy", run.Stderr, StringComparison.Ordinal);
        Assert.Equal(expected == 100 ? 0 : 1, created);
        Assert.Empty(stub.Requests);
    }

    /// <summary>
    /// A malformed proxy is refused before the credential is read, as a
    /// plaintext endpoint is: the token is read only once the route to the
    /// endpoint is settled.
    /// </summary>
    [Fact]
    public async Task AMalformedProxyIsRefusedBeforeTheCredential()
    {
        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(
                CliHarness.IssuedKey(),
                (CliCredential.KeyVariable, string.Empty),
                (CliProxy.LowerVariable, "ftp://proxy.example.com")),
            StubHandler.Value("v"),
            CliHarness.Get());

        Assert.Equal(100, run.ExitCode);
        Assert.Equal(
            $"vault: {CliProxy.LowerVariable} is not a proxy URL such as http://proxy.example.com:3128\n",
            run.Stderr);
    }

    [Theory]
    [InlineData("proxy.example.com:3128", "http://proxy.example.com:3128/")]
    [InlineData("http://proxy.example.com:3128", "http://proxy.example.com:3128/")]
    [InlineData("http://proxy.example.com:3128/", "http://proxy.example.com:3128/")]
    [InlineData("https://proxy.example.com", "https://proxy.example.com/")]
    [InlineData("HTTP://Proxy.Example.COM", "http://proxy.example.com/")]
    [InlineData("http://[::1]:3128", "http://[::1]:3128/")]
    [InlineData("http://user:p%40ss@proxy.example.com:3128", "http://proxy.example.com:3128/")]
    public void AProxyUrlIsReadToItsAuthority(string value, string expected)
    {
        CliProxy proxy = CliProxy.FromEnvironment(Variables((CliProxy.Variable, value)))!;

        Assert.Equal(expected, proxy.GetProxy(new Uri("https://vault.example.com/")).AbsoluteUri);
    }

    [Fact]
    public void UserInformationBecomesTheProxyCredential()
    {
        CliProxy proxy = CliProxy.FromEnvironment(
            Variables((CliProxy.Variable, "http://build%20bot:p%40ss:word@proxy.example.com:3128")))!;
        NetworkCredential credential = proxy.Credentials!.GetCredential(new Uri("http://proxy.example.com:3128/"), "Basic")!;

        Assert.Equal("build bot", credential.UserName);
        Assert.Equal("p@ss:word", credential.Password);
        Assert.Null(CliProxy.FromEnvironment(Variables((CliProxy.Variable, "http://proxy.example.com")))!.Credentials);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("", "http://lower.example.com")]
    public void NoProxyIsChosenWhenTheHttpsVariableIsUnsetOrEmpty(string? upper, string? lower)
    {
        Dictionary<string, string?> environment = new(StringComparer.Ordinal)
        {
            [CliProxy.Variable] = upper,
            [CliProxy.LowerVariable] = lower,
            ["HTTP_PROXY"] = "http://http.example.com",
            ["ALL_PROXY"] = "http://all.example.com",
        };
        if (upper is null)
        {
            environment.Remove(CliProxy.Variable);
        }

        if (lower is null)
        {
            environment.Remove(CliProxy.LowerVariable);
        }

        Assert.Null(CliProxy.FromEnvironment(name => environment.TryGetValue(name, out string? value) ? value : null));
    }

    [Theory]
    [InlineData("vault.example.com", "https://vault.example.com/", true)]
    [InlineData("VAULT.EXAMPLE.COM", "https://vault.example.com/", true)]
    [InlineData("example.com", "https://vault.example.com/", true)]
    [InlineData(".example.com", "https://vault.example.com/", true)]
    [InlineData("*.example.com", "https://vault.example.com/", true)]
    [InlineData(".example.com", "https://example.com/", true)]
    [InlineData("example.com", "https://notexample.com/", false)]
    [InlineData("vault.example.com", "https://example.com/", false)]
    [InlineData("example.com:8443", "https://vault.example.com:8443/", true)]
    [InlineData("example.com:8443", "https://vault.example.com/", false)]
    [InlineData("10.0.0.1", "https://10.0.0.1/", true)]
    [InlineData("10.0.0.0/8", "https://10.0.0.1/", false)]
    [InlineData("::1", "https://[::1]/", true)]
    [InlineData("[::1]", "https://[::1]/", true)]
    [InlineData("[::1]:8443", "https://[::1]:8443/", true)]
    [InlineData("[::1]:8443", "https://[::1]/", false)]
    [InlineData(" , example.org ,, ", "https://example.org/", true)]
    [InlineData("*", "https://anything.test/", true)]
    [InlineData("", "https://vault.example.com/", false)]
    public void NoProxyEntriesMatchTheirHostsAndOnlyThose(string list, string destination, bool bypassed)
    {
        CliProxy proxy = CliProxy.FromEnvironment(Variables(
            (CliProxy.Variable, "http://proxy.example.com:3128"),
            (CliProxy.BypassVariable, list)))!;

        Assert.Equal(bypassed, proxy.IsBypassed(new Uri(destination)));
    }

    [Fact]
    public void TheUppercaseBypassListWinsWhenBothAreSet()
    {
        CliProxy proxy = CliProxy.FromEnvironment(Variables(
            (CliProxy.Variable, "http://proxy.example.com:3128"),
            (CliProxy.BypassVariable, "a.example.com"),
            (CliProxy.LowerBypassVariable, "b.example.com")))!;

        Assert.True(proxy.IsBypassed(new Uri("https://a.example.com/")));
        Assert.False(proxy.IsBypassed(new Uri("https://b.example.com/")));
    }

    [Fact]
    public void TheHandlerUsesExactlyTheProxyItIsGiven()
    {
        CliProxy proxy = CliProxy.FromEnvironment(Variables((CliProxy.Variable, "http://proxy.example.com:3128")))!;

        using SocketsHttpHandler with = CliTransport.CreateHandler(proxy);
        using SocketsHttpHandler without = CliTransport.CreateHandler(null);

        Assert.True(with.UseProxy);
        Assert.Same(proxy, with.Proxy);
        Assert.Null(with.DefaultProxyCredentials);
        Assert.False(without.UseProxy);
        Assert.Null(without.Proxy);
    }

    private static Task<CliRun> Run(
        X509Certificate2 certificate,
        TlsServer origin,
        params (string Name, string? Value)[] variables)
    {
        return CliHarness.RunAsync(
            CliHarness.Environment(
                CliHarness.IssuedKey(),
                [(CliEndpoint.Variable, origin.Origin), .. variables]),
            proxy => TestCertificates.TrustingHandler(certificate, proxy),
            TimeSpan.FromSeconds(15),
            null,
            CliHarness.Get());
    }

    private static Func<string, string?> Variables(params (string Name, string Value)[] variables)
    {
        Dictionary<string, string> set = variables.ToDictionary(pair => pair.Name, pair => pair.Value, StringComparer.Ordinal);
        return name => set.TryGetValue(name, out string? value) ? value : null;
    }
}
