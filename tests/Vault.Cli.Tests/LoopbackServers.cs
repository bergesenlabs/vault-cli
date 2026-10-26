using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Vault.Cli.Tests;

/// <summary>
/// A TCP listener on a loopback port that never accepts. Whether a client
/// connected is read from the kernel's accept queue, so a test can assert
/// that nothing connected without racing an accept loop.
/// </summary>
internal sealed class QuietListener : IDisposable
{
    private readonly TcpListener listener;

    /// <summary>
    /// A listener on <paramref name="address"/>, the IPv4 loopback address
    /// when none is given.
    /// </summary>
    public QuietListener(IPAddress? address = null)
    {
        listener = new TcpListener(address ?? IPAddress.Loopback, 0);
        listener.Start(16);
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public int Port { get; }

    /// <summary>
    /// Whether any client completed a TCP handshake with this port.
    /// </summary>
    public bool WasConnected => listener.Pending();

    /// <summary>
    /// A port that refuses connections: bound, then released.
    /// </summary>
    public static int ClosedPort()
    {
        TcpListener probe = new(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    public void Dispose()
    {
        listener.Stop();
    }
}

/// <summary>
/// What one connection to a <see cref="TlsServer"/> showed.
/// </summary>
internal sealed record ServedConnection(bool Handshaken, string? RequestHead, int ApplicationBytes, int Requests = 0);

/// <summary>
/// An HTTPS server on a loopback port, small enough to see exactly what
/// reached it: whether the TLS handshake completed, how many application
/// bytes arrived, and the request line and headers as written on the wire.
/// </summary>
internal sealed class TlsServer : IAsyncDisposable
{
    private static readonly byte[] EndOfHead = "\r\n\r\n"u8.ToArray();

    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly X509Certificate2 certificate;
    private readonly Func<string, string> respond;
    private readonly bool keepAlive;
    private readonly List<Task<ServedConnection>> connections = [];
    private readonly CancellationTokenSource stopping = new();
    private readonly Task accepting;

    /// <summary>
    /// A server answering each request head with <paramref name="respond"/>.
    /// It closes the connection after the first answer, unless
    /// <paramref name="keepAlive"/>, when it reads and answers further
    /// requests on the same connection until the client closes it.
    /// </summary>
    public TlsServer(X509Certificate2 certificate, Func<string, string> respond, bool keepAlive = false)
    {
        this.certificate = certificate;
        this.respond = respond;
        this.keepAlive = keepAlive;
        listener.Start(16);
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        accepting = AcceptAsync();
    }

    public int Port { get; }

    public string Origin => $"https://127.0.0.1:{Port}";

    /// <summary>
    /// A response with a JSON body, as the field endpoint writes one.
    /// </summary>
    public static string Json(string body, int status = 200, string extraHeaders = "", bool close = true)
    {
        return $"HTTP/1.1 {status} X\r\nContent-Type: application/json\r\n{extraHeaders}"
            + $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n{(close ? "Connection: close\r\n" : string.Empty)}\r\n{body}";
    }

    /// <summary>
    /// Every connection served so far, once each has finished.
    /// </summary>
    public async Task<ServedConnection[]> ConnectionsAsync()
    {
        Task<ServedConnection>[] served;
        lock (connections)
        {
            served = [.. connections];
        }

        return await Task.WhenAll(served).WaitAsync(TimeSpan.FromSeconds(20));
    }

    public async ValueTask DisposeAsync()
    {
        await stopping.CancelAsync();
        listener.Stop();
        try
        {
            await accepting;
        }
        catch (Exception exception) when (exception is ObjectDisposedException or SocketException or OperationCanceledException)
        {
            // The listener was stopped under the accept, which is how it ends.
        }

        stopping.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (!stopping.IsCancellationRequested)
        {
            TcpClient client = await listener.AcceptTcpClientAsync(stopping.Token);
            lock (connections)
            {
                connections.Add(ServeAsync(client));
            }
        }
    }

    private async Task<ServedConnection> ServeAsync(TcpClient client)
    {
        using (client)
        await using (SslStream tls = new(client.GetStream()))
        {
            using CancellationTokenSource limit = new(TimeSpan.FromSeconds(10));
            try
            {
                await tls.AuthenticateAsServerAsync(
                    new SslServerAuthenticationOptions { ServerCertificate = certificate },
                    limit.Token);
            }
            catch (Exception exception) when (exception is AuthenticationException or IOException or OperationCanceledException)
            {
                return new ServedConnection(false, null, 0);
            }

            string? first = null;
            int requests = 0;
            int bytes = 0;
            byte[] buffer = new byte[4096];
            while (true)
            {
                List<byte> received = [];
                try
                {
                    while (!EndsHead(received))
                    {
                        int read = await tls.ReadAsync(buffer, limit.Token);
                        if (read == 0)
                        {
                            break;
                        }

                        received.AddRange(buffer.AsSpan(0, read));
                    }
                }
                catch (Exception exception) when (exception is AuthenticationException or IOException or OperationCanceledException)
                {
                    return new ServedConnection(true, first, bytes + received.Count, requests);
                }

                if (!EndsHead(received))
                {
                    return new ServedConnection(true, first, bytes + received.Count, requests);
                }

                string head = Encoding.ASCII.GetString([.. received]);
                first ??= head;
                requests++;
                bytes += received.Count;
                await tls.WriteAsync(Encoding.UTF8.GetBytes(respond(head)), limit.Token);
                await tls.FlushAsync(limit.Token);
                if (!keepAlive)
                {
                    return new ServedConnection(true, first, bytes, requests);
                }
            }
        }
    }

    private static bool EndsHead(List<byte> received)
    {
        return received.Count >= EndOfHead.Length
            && received[^4] == '\r' && received[^3] == '\n'
            && received[^2] == '\r' && received[^1] == '\n';
    }
}

/// <summary>
/// Self-signed server certificates for <c>localhost</c> and <c>127.0.0.1</c>,
/// which no platform trusts unless told to.
/// </summary>
internal static class TestCertificates
{
    public static X509Certificate2 CreateServerCertificate()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest request = new("CN=localhost", key, HashAlgorithmName.SHA256);
        SubjectAlternativeNameBuilder names = new();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1")],
            false));

        using X509Certificate2 ephemeral = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-5),
            DateTimeOffset.UtcNow.AddHours(1));

        // SChannel cannot serve a certificate whose key is ephemeral, so the
        // pair is round-tripped through PKCS#12 to give it a real key.
        return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null);
    }

    /// <summary>
    /// The CLI's own handler, with the proxy the CLI chose, told to trust
    /// <paramref name="certificate"/> as a root. Everything else about the
    /// handler is the production one, proxy, redirect, and propagation
    /// settings included; only the trust anchor differs, and the CLI itself
    /// has no way to set one.
    /// </summary>
    public static SocketsHttpHandler TrustingHandler(X509Certificate2 certificate, IWebProxy? proxy = null)
    {
        SocketsHttpHandler handler = CliTransport.CreateHandler(proxy);
        X509ChainPolicy policy = new()
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck,
        };
        policy.CustomTrustStore.Add(certificate);
        handler.SslOptions.CertificateChainPolicy = policy;
        return handler;
    }

    public static string Pem(X509Certificate2 certificate)
    {
        return certificate.ExportCertificatePem() + "\n";
    }
}
