using System.Diagnostics;
using System.Net;
using System.Security.Cryptography.X509Certificates;

namespace Vault.Cli.Tests;

/// <summary>
/// The transport against real loopback sockets, plain and TLS, with the
/// CLI's own handler. What these assert is what reaches the wire, which a
/// stub handler cannot see: a stub replaces the layer that adds the headers,
/// opens the sockets, and validates the certificate.
/// </summary>
public sealed class TransportTests
{
    /// <summary>
    /// The request as written on the wire: the field in one escaped segment,
    /// and no header but the host, the token, and the user agent, with an
    /// activity current that would otherwise put trace context on it.
    /// </summary>
    [Fact]
    public async Task TheWireCarriesOneEscapedSegmentAndOnlyTheCliHeaders()
    {
        using X509Certificate2 certificate = TestCertificates.CreateServerCertificate();
        await using TlsServer server = new(certificate, _ => TlsServer.Json("{\"value\":\"wire\"}"));
        string key = CliHarness.IssuedKey();
        using ActivityListener listener = ListenToEverything();
        using ActivitySource source = new("Vault.Cli.Tests");
        using Activity? activity = source.StartActivity("cli");
        Assert.NotNull(Activity.Current);

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key, (CliEndpoint.Variable, server.Origin)),
            proxy => TestCertificates.TrustingHandler(certificate, proxy),
            null,
            null,
            CliHarness.Get("API key/prod 100% été"));

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("wire"u8.ToArray(), run.Stdout);
        string head = Assert.Single(await server.ConnectionsAsync()).RequestHead!;
        string[] lines = head.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(
            $"GET /api/v1/entries/{CliHarness.EntryId:D}/fields/API%20key%2Fprod%20100%25%20%C3%A9t%C3%A9 HTTP/1.1",
            lines[0]);
        Assert.Equal(
            ["authorization", "host", "user-agent"],
            lines[1..].Select(line => line[..line.IndexOf(':', StringComparison.Ordinal)].ToLowerInvariant()).Order(StringComparer.Ordinal));
        Assert.Contains($"Authorization: Bearer {key}", lines);
        Assert.Contains($"User-Agent: {CliTransport.UserAgent}", lines);
    }

    /// <summary>
    /// The padded segment for a field named <c>.</c> or <c>..</c> reaches
    /// the wire as the CLI built it, with no dot-segment removal on the
    /// client's side, which would send the request to another resource.
    /// </summary>
    [Theory]
    [InlineData(".", "%20.")]
    [InlineData("..", "%20..")]
    public async Task ADotFieldTravelsPaddedOnTheWire(string field, string segment)
    {
        using X509Certificate2 certificate = TestCertificates.CreateServerCertificate();
        await using TlsServer server = new(certificate, _ => TlsServer.Json("{\"value\":\"dot\"}"));

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(CliHarness.IssuedKey(), (CliEndpoint.Variable, server.Origin)),
            proxy => TestCertificates.TrustingHandler(certificate, proxy),
            null,
            null,
            CliHarness.Get(field));

        Assert.Equal(0, run.ExitCode);
        string head = Assert.Single(await server.ConnectionsAsync()).RequestHead!;
        Assert.StartsWith(
            $"GET /api/v1/entries/{CliHarness.EntryId:D}/fields/{segment} HTTP/1.1\r\n",
            head,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// The CLI's retry after a 429 opens a new connection though the endpoint
    /// kept the first one open: each connection carries one request.
    /// </summary>
    [Fact]
    public async Task ARetryOpensANewConnectionEvenWhenTheEndpointKeepsItOpen()
    {
        int answered = 0;
        using X509Certificate2 certificate = TestCertificates.CreateServerCertificate();
        await using TlsServer server = new(
            certificate,
            _ => Interlocked.Increment(ref answered) == 1
                ? TlsServer.Json("{}", 429, "Retry-After: 0\r\n", close: false)
                : TlsServer.Json("{\"value\":\"second\"}", close: false),
            keepAlive: true);

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(CliHarness.IssuedKey(), (CliEndpoint.Variable, server.Origin)),
            proxy => TestCertificates.TrustingHandler(certificate, proxy),
            null,
            null,
            CliHarness.Get());

        Assert.True(run.ExitCode == 0, run.Stderr);
        ServedConnection[] connections = await server.ConnectionsAsync();
        Assert.Equal(2, connections.Length);
        Assert.All(connections, connection => Assert.Equal(1, connection.Requests));
    }

    /// <summary>
    /// The control for the test above: the keep-alive server does keep a
    /// connection open, so the two connections there are the CLI's doing and
    /// not the server's. A handler that allows reuse sends two requests to it
    /// on one connection.
    /// </summary>
    [Fact]
    public async Task TheKeepAliveServerKeepsAConnectionForAHandlerThatReuses()
    {
        using X509Certificate2 certificate = TestCertificates.CreateServerCertificate();
        await using TlsServer server = new(
            certificate,
            _ => TlsServer.Json("{\"value\":\"v\"}", close: false),
            keepAlive: true);
        SocketsHttpHandler handler = TestCertificates.TrustingHandler(certificate);
        handler.PooledConnectionLifetime = Timeout.InfiniteTimeSpan;

        using (HttpClient client = new(handler))
        {
            using HttpResponseMessage first = await client.GetAsync(new Uri($"{server.Origin}/one"));
            await first.Content.ReadAsByteArrayAsync();
            using HttpResponseMessage second = await client.GetAsync(new Uri($"{server.Origin}/two"));
            await second.Content.ReadAsByteArrayAsync();
        }

        ServedConnection connection = Assert.Single(await server.ConnectionsAsync());
        Assert.Equal(2, connection.Requests);
    }

    /// <summary>
    /// The handler resends a request on a new connection by itself when one
    /// closes before any byte of a response, and docs/cli.md says so: an
    /// endpoint that reads every request and closes sees more than one and
    /// at most four, each carrying the key to the configured origin, which is
    /// the only server there is. Fewer than two would mean the resend the
    /// page describes did not happen.
    /// </summary>
    [Fact]
    public async Task TheHandlersOwnResendsAreBoundedAndGoToTheOrigin()
    {
        using X509Certificate2 certificate = TestCertificates.CreateServerCertificate();
        await using TlsServer server = new(certificate, _ => string.Empty);
        string key = CliHarness.IssuedKey();

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key, (CliEndpoint.Variable, server.Origin)),
            proxy => TestCertificates.TrustingHandler(certificate, proxy),
            null,
            null,
            CliHarness.Get());

        Assert.Equal("vault: the connection to the endpoint failed\n", run.Stderr);
        Assert.Equal(102, run.ExitCode);
        ServedConnection[] connections = await server.ConnectionsAsync();
        Assert.InRange(connections.Length, 2, 4);
        Assert.All(connections, connection => Assert.Contains($"Authorization: Bearer {key}", connection.RequestHead, StringComparison.Ordinal));
    }

    /// <summary>
    /// The control for the test above: the same server, the same activity,
    /// and a handler with the default propagator does put trace context on
    /// the wire, so its absence there is the CLI's doing and not a blind spot.
    /// </summary>
    [Fact]
    public async Task TheWireObservationCanSeeTraceContext()
    {
        using X509Certificate2 certificate = TestCertificates.CreateServerCertificate();
        await using TlsServer server = new(certificate, _ => TlsServer.Json("{\"value\":\"wire\"}"));
        using ActivityListener listener = ListenToEverything();
        using ActivitySource source = new("Vault.Cli.Tests");
        using Activity? activity = source.StartActivity("control");
        SocketsHttpHandler handler = TestCertificates.TrustingHandler(certificate);
        handler.ActivityHeadersPropagator = DistributedContextPropagator.CreateDefaultPropagator();

        using HttpClient client = new(handler);
        using HttpResponseMessage response = await client.GetAsync(new Uri($"{server.Origin}/"));

        string head = Assert.Single(await server.ConnectionsAsync()).RequestHead!;
        Assert.Contains("traceparent:", head, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Every plaintext loopback form, the IPv6 address included on a
    /// listener bound to it, is refused before a connection. There is no
    /// flag that changes this. A host with no IPv6 loopback, such as a
    /// container on Docker's default network, cannot bind the listener; the
    /// refusal is still asserted there, against a port nothing listens on,
    /// and only the observation that nothing connected is lost.
    /// </summary>
    [Theory]
    [InlineData("http://127.0.0.1:{0}", false)]
    [InlineData("http://localhost:{0}", false)]
    [InlineData("http://[::1]:{0}", true)]
    public async Task APlaintextEndpointIsRefusedBeforeAnyConnection(string template, bool ipv6)
    {
        using QuietListener? listener = Listen(ipv6 ? IPAddress.IPv6Loopback : IPAddress.Loopback);
        int port = listener?.Port ?? QuietListener.ClosedPort();
        string key = CliHarness.IssuedKey();

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key, (CliEndpoint.Variable, string.Format(System.Globalization.CultureInfo.InvariantCulture, template, port))),
            CliTransport.CreateHandler,
            null,
            null,
            CliHarness.Get());

        Assert.Equal(103, run.ExitCode);
        Assert.False(listener?.WasConnected ?? false, "The CLI connected to a plaintext endpoint.");
    }

    /// <summary>
    /// A listener on <paramref name="address"/>, or <see langword="null"/>
    /// on a host that cannot bind it.
    /// </summary>
    private static QuietListener? Listen(IPAddress address)
    {
        try
        {
            return new QuietListener(address);
        }
        catch (System.Net.Sockets.SocketException)
        {
            return null;
        }
    }

    /// <summary>
    /// A certificate the platform does not trust ends the handshake on the
    /// client's side, before the request is written, so the server reads no
    /// application byte and the token was never sent.
    /// </summary>
    [Fact]
    public async Task AnUntrustedCertificateExits102BeforeTheTokenIsSent()
    {
        using X509Certificate2 certificate = TestCertificates.CreateServerCertificate();
        await using TlsServer server = new(certificate, _ => TlsServer.Json("{\"value\":\"must not\"}"));
        string key = CliHarness.IssuedKey();

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key, (CliEndpoint.Variable, server.Origin)),
            CliTransport.CreateHandler,
            null,
            null,
            CliHarness.Get());

        Assert.Equal(102, run.ExitCode);
        Assert.Contains("certificate", run.Stderr, StringComparison.Ordinal);
        ServedConnection connection = Assert.Single(await server.ConnectionsAsync());
        Assert.Null(connection.RequestHead);
        Assert.Equal(0, connection.ApplicationBytes);
    }

    /// <summary>
    /// The control for the test above: the same server and certificate, with
    /// the certificate trusted, does receive the request, so "no application
    /// bytes" is the refusal and not a server that cannot read.
    /// </summary>
    [Fact]
    public async Task ATrustedCertificateReachesTheSameServer()
    {
        using X509Certificate2 certificate = TestCertificates.CreateServerCertificate();
        await using TlsServer server = new(certificate, _ => TlsServer.Json("{\"value\":\"ok\"}"));
        string key = CliHarness.IssuedKey();

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key, (CliEndpoint.Variable, server.Origin)),
            proxy => TestCertificates.TrustingHandler(certificate, proxy),
            null,
            null,
            CliHarness.Get());

        Assert.Equal(0, run.ExitCode);
        ServedConnection connection = Assert.Single(await server.ConnectionsAsync());
        Assert.NotNull(connection.RequestHead);
        Assert.True(connection.ApplicationBytes > 0);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task ARedirectExits103AfterOneRequestAndTheTargetSeesNothing(int status)
    {
        using X509Certificate2 certificate = TestCertificates.CreateServerCertificate();
        using QuietListener target = new();
        string location = $"https://127.0.0.1:{target.Port}/api/v1/entries/{CliHarness.EntryId:D}/fields/Password";
        await using TlsServer server = new(
            certificate,
            _ => TlsServer.Json("{}", status, $"Location: {location}\r\n"));
        string key = CliHarness.IssuedKey();

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key, (CliEndpoint.Variable, server.Origin)),
            proxy => TestCertificates.TrustingHandler(certificate, proxy),
            null,
            null,
            CliHarness.Get());

        Assert.Equal(103, run.ExitCode);
        Assert.NotNull(Assert.Single(await server.ConnectionsAsync()).RequestHead);
        Assert.False(target.WasConnected, "The redirect target was contacted.");
        Assert.DoesNotContain(target.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), run.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARefusedConnectionExits102()
    {
        await AssertTransportFailure($"https://127.0.0.1:{QuietListener.ClosedPort()}", "could not connect");
    }

    [Fact]
    public async Task AnUnresolvableHostExits102()
    {
        await AssertTransportFailure("https://vault-cli-238.invalid", "could not be resolved");
    }

    /// <summary>
    /// Something that answers on the port but does not speak TLS fails the
    /// handshake, which is a transport failure and not a server's answer.
    /// </summary>
    [Fact]
    public async Task AHandshakeFailureExits102()
    {
        using System.Net.Sockets.TcpListener plain = new(IPAddress.Loopback, 0);
        plain.Start();
        int port = ((IPEndPoint)plain.LocalEndpoint).Port;
        Task answering = Task.Run(async () =>
        {
            using System.Net.Sockets.TcpClient client = await plain.AcceptTcpClientAsync();
            await client.GetStream().WriteAsync("HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\n\r\n"u8.ToArray());
        });

        await AssertTransportFailure($"https://127.0.0.1:{port}", "TLS handshake");
        await answering.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>
    /// A server that accepts the connection and never answers costs the
    /// injected budget and no more, and is a transport failure.
    /// </summary>
    [Fact]
    public async Task ATimeoutExits102WithinTheBudget()
    {
        using QuietListener silent = new();
        string key = CliHarness.IssuedKey();
        Stopwatch elapsed = Stopwatch.StartNew();

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key, (CliEndpoint.Variable, $"https://127.0.0.1:{silent.Port}")),
            CliTransport.CreateHandler,
            TimeSpan.FromMilliseconds(500),
            null,
            CliHarness.Get());

        Assert.Equal(102, run.ExitCode);
        Assert.Contains("no complete answer within", run.Stderr, StringComparison.Ordinal);
        Assert.True(silent.WasConnected, "The timeout fired before the CLI connected.");
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(10), $"The 500ms budget took {elapsed.Elapsed}.");
    }

    [Fact]
    public void TheHandlerUsesNoProxyAndFollowsNoRedirect()
    {
        using SocketsHttpHandler handler = CliTransport.CreateHandler(null);

        Assert.False(handler.UseProxy);
        Assert.Null(handler.Proxy);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.Null(handler.ActivityHeadersPropagator);
        Assert.Null(handler.SslOptions.RemoteCertificateValidationCallback);
        Assert.Null(handler.SslOptions.CertificateChainPolicy);
        Assert.NotNull(handler.PlaintextStreamFilter);
        Assert.Equal(TimeSpan.Zero, handler.PooledConnectionLifetime);
        Assert.Equal(TimeSpan.FromSeconds(30), CliTransport.Timeout);
    }

    private static async Task AssertTransportFailure(string endpoint, string expected)
    {
        string key = CliHarness.IssuedKey();

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key, (CliEndpoint.Variable, endpoint)),
            CliTransport.CreateHandler,
            TimeSpan.FromSeconds(15),
            null,
            CliHarness.Get());

        Assert.Equal(102, run.ExitCode);
        Assert.NotEqual(104, run.ExitCode);
        Assert.NotEqual(105, run.ExitCode);
        Assert.Contains(expected, run.Stderr, StringComparison.Ordinal);
    }

    private static ActivityListener ListenToEverything()
    {
        ActivityListener listener = new()
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }
}
