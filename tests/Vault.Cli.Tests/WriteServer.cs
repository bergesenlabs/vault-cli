using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Vault.Cli.Tests;

/// <summary>
/// One request as <see cref="WriteServer"/> saw it, copied before the message
/// is disposed: the headers a write carries and the body it sent.
/// </summary>
internal sealed record SeenRequest(
    HttpMethod Method,
    string PathAndQuery,
    string? IfMatch,
    string? IdempotencyKey,
    string? ContentType,
    string? Body);

/// <summary>
/// A fake REST v1 server for the write commands. Each route is a method and a
/// path answered in turn by the answers it was given, the last one repeating,
/// so a test scripts a 412 followed by a success. A request no route names is
/// answered 500 with no body, so it fails the run as 110 rather than going
/// unnoticed.
/// </summary>
internal sealed class WriteServer : HttpMessageHandler
{
    public const string ProblemMediaType = "application/problem+json";

    private readonly List<Route> routes = [];

    private readonly List<SeenRequest> requests = [];

    public IReadOnlyList<SeenRequest> Requests
    {
        get
        {
            lock (requests)
            {
                return [.. requests];
            }
        }
    }

    public WriteServer On(
        HttpMethod method,
        string path,
        params Func<SeenRequest, CancellationToken, Task<HttpResponseMessage>>[] answers)
    {
        routes.Add(new Route(method, path, new Queue<Func<SeenRequest, CancellationToken, Task<HttpResponseMessage>>>(answers)));
        return this;
    }

    public WriteServer On(HttpMethod method, string path, params Func<HttpResponseMessage>[] answers)
    {
        return On(method, path, [.. answers.Select(answer =>
            (Func<SeenRequest, CancellationToken, Task<HttpResponseMessage>>)((_, _) => Task.FromResult(answer())))]);
    }

    public static Func<HttpResponseMessage> Json(HttpStatusCode status, string body)
    {
        return () =>
        {
            HttpResponseMessage response = new(status) { Content = new StringContent(body, Encoding.UTF8) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            return response;
        };
    }

    public static Func<HttpResponseMessage> Empty(HttpStatusCode status)
    {
        return () => new HttpResponseMessage(status);
    }

    public static Func<HttpResponseMessage> Problem(int status, string type, string title = "Refused")
    {
        return () =>
        {
            HttpResponseMessage response = new((HttpStatusCode)status)
            {
                Content = new StringContent(
                    $"{{\"type\":\"https://vault.invalid/problems/{type}\",\"title\":\"{title}\",\"status\":{status}}}",
                    Encoding.UTF8),
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue(ProblemMediaType);
            return response;
        };
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        SeenRequest seen = new(
            request.Method,
            request.RequestUri!.PathAndQuery,
            Header(request, "If-Match"),
            Header(request, "Idempotency-Key"),
            request.Content?.Headers.ContentType?.ToString(),
            request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken));
        lock (requests)
        {
            requests.Add(seen);
        }

        foreach (Route route in routes)
        {
            if (route.Method == request.Method
                && string.Equals(route.Path, request.RequestUri.AbsolutePath, StringComparison.Ordinal))
            {
                Func<SeenRequest, CancellationToken, Task<HttpResponseMessage>> answer;
                lock (route.Answers)
                {
                    answer = route.Answers.Count > 1 ? route.Answers.Dequeue() : route.Answers.Peek();
                }

                return await answer(seen, cancellationToken);
            }
        }

        return new HttpResponseMessage(HttpStatusCode.InternalServerError);
    }

    private static string? Header(HttpRequestMessage request, string name)
    {
        return request.Headers.TryGetValues(name, out IEnumerable<string>? values) ? string.Join(",", values) : null;
    }

    private sealed record Route(
        HttpMethod Method,
        string Path,
        Queue<Func<SeenRequest, CancellationToken, Task<HttpResponseMessage>>> Answers);
}

/// <summary>
/// A stdin that fails the test's run if anything reads it, for the paths
/// that must not touch stdin at all.
/// </summary>
internal sealed class UnreadableStdin : Stream
{
    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("stdin was read");

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        throw new InvalidOperationException("stdin was read");
    }

    public override void Flush()
    {
        // Nothing is buffered.
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
