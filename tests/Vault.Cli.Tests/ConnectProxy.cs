using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Vault.Cli.Tests;

/// <summary>
/// A forward proxy on a loopback port that records the head of every request
/// it is sent. Given no certificate it is an honest proxy: it answers a
/// <c>CONNECT</c> by opening the tunnel to the host and port named and
/// relaying bytes both ways, so TLS runs end to end through it. Given a
/// certificate it is an intercepting one: it answers the <c>CONNECT</c> and
/// then presents that certificate itself, as a TLS-terminating proxy does.
/// Told to refuse, it answers every <c>CONNECT</c> with 403. Given Basic
/// credentials, it answers a <c>CONNECT</c> without them with 407. Given
/// raw bytes, it answers with them and closes, as a port that is not an
/// HTTP proxy at all would, on every connection from the numbered one on.
/// </summary>
internal sealed class ConnectProxy : IAsyncDisposable
{
    private static readonly byte[] Established = "HTTP/1.1 200 Connection established\r\n\r\n"u8.ToArray();

    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly X509Certificate2? interceptWith;
    private readonly bool refuse;
    private readonly string? requireBasic;
    private readonly byte[]? answerWith;
    private readonly int answerFromConnection;
    private int served;
    private readonly List<string> heads = [];
    private readonly List<Task> connections = [];
    private readonly CancellationTokenSource stopping = new();
    private readonly Task accepting;

    public ConnectProxy(
        X509Certificate2? interceptWith = null,
        bool refuse = false,
        string? requireBasic = null,
        byte[]? answerWith = null,
        int answerFromConnection = 1)
    {
        this.interceptWith = interceptWith;
        this.refuse = refuse;
        this.requireBasic = requireBasic;
        this.answerWith = answerWith;
        this.answerFromConnection = answerFromConnection;
        listener.Start(16);
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        accepting = AcceptAsync();
    }

    public int Port { get; }

    public string Address => $"http://127.0.0.1:{Port}";

    /// <summary>
    /// How many application bytes an intercepted client sent the proxy over
    /// TLS. On Windows the client validates the certificate only after the
    /// handshake, so the handshake can complete on the proxy's side; what
    /// shows the request was never sent is that no byte follows it.
    /// </summary>
    public int InterceptedApplicationBytes { get; private set; }

    /// <summary>The head of every request the proxy was sent, once each connection has finished.</summary>
    public async Task<string[]> HeadsAsync()
    {
        Task[] running;
        lock (connections)
        {
            running = [.. connections];
        }

        await Task.WhenAll(running).WaitAsync(TimeSpan.FromSeconds(20));
        lock (heads)
        {
            return [.. heads];
        }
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

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            using CancellationTokenSource limit = new(TimeSpan.FromSeconds(15));
            NetworkStream stream = client.GetStream();
            string? head = await ReadHeadAsync(stream, limit.Token);
            if (head is null)
            {
                return;
            }

            lock (heads)
            {
                heads.Add(head);
            }

            if (answerWith is not null && Interlocked.Increment(ref served) >= answerFromConnection)
            {
                await stream.WriteAsync(answerWith, limit.Token);
                return;
            }

            string[] requestLine = head[..head.IndexOf("\r\n", StringComparison.Ordinal)].Split(' ');
            if (requestLine[0] != "CONNECT" || refuse)
            {
                await stream.WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), limit.Token);
                return;
            }

            if (requireBasic is not null
                && !head.Contains($"\r\nProxy-Authorization: Basic {requireBasic}\r\n", StringComparison.OrdinalIgnoreCase))
            {
                await stream.WriteAsync(
                    "HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"test\"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(),
                    limit.Token);
                return;
            }

            await stream.WriteAsync(Established, limit.Token);
            if (interceptWith is not null)
            {
                await InterceptAsync(stream, limit.Token);
                return;
            }

            int colon = requestLine[1].LastIndexOf(':');
            using TcpClient upstream = new();
            await upstream.ConnectAsync(
                requestLine[1][..colon].Trim('[', ']'),
                int.Parse(requestLine[1][(colon + 1)..], System.Globalization.CultureInfo.InvariantCulture),
                limit.Token);
            NetworkStream origin = upstream.GetStream();
            Task toOrigin = Relay(stream, origin, limit.Token);
            Task toClient = Relay(origin, stream, limit.Token);
            await Task.WhenAny(toOrigin, toClient);
        }
    }

    private async Task InterceptAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        await using SslStream tls = new(stream, leaveInnerStreamOpen: true);
        try
        {
            await tls.AuthenticateAsServerAsync(
                new SslServerAuthenticationOptions { ServerCertificate = interceptWith },
                cancellationToken);
            byte[] buffer = new byte[4096];
            int read;
            while ((read = await tls.ReadAsync(buffer, cancellationToken)) > 0)
            {
                InterceptedApplicationBytes += read;
            }
        }
        catch (Exception exception) when (exception is AuthenticationException or IOException or OperationCanceledException)
        {
            // The client refused the proxy's certificate, which is the point.
        }
    }

    private static async Task Relay(Stream from, Stream to, CancellationToken cancellationToken)
    {
        try
        {
            await from.CopyToAsync(to, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // Either side closing ends the tunnel.
        }
    }

    private static async Task<string?> ReadHeadAsync(Stream stream, CancellationToken cancellationToken)
    {
        List<byte> received = [];
        byte[] one = new byte[1];
        try
        {
            while (received.Count < 4
                || received[^4] != '\r' || received[^3] != '\n' || received[^2] != '\r' || received[^1] != '\n')
            {
                if (await stream.ReadAsync(one, cancellationToken) == 0)
                {
                    return null;
                }

                received.Add(one[0]);
            }
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException)
        {
            return null;
        }

        return Encoding.ASCII.GetString([.. received]);
    }
}
