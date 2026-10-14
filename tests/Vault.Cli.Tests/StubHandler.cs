using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Vault.Cli.Tests;

/// <summary>
/// One request as the stub saw it: everything the CLI put on the message,
/// copied before the message is disposed.
/// </summary>
internal sealed record RecordedRequest(
    HttpMethod Method,
    Uri Uri,
    string? Authorization,
    string[] HeaderNames,
    string? UserAgent);

/// <summary>
/// Stands in for the network. It records every request and answers each
/// with the response the test gave it, so a test can count attempts and read
/// exactly what the CLI sent.
/// </summary>
internal sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
    : HttpMessageHandler
{
    private readonly List<RecordedRequest> requests = [];

    public IReadOnlyList<RecordedRequest> Requests
    {
        get
        {
            lock (requests)
            {
                return [.. requests];
            }
        }
    }

    public static StubHandler Answer(
        HttpStatusCode status,
        string? body = null,
        string mediaType = "application/json",
        Action<HttpResponseMessage>? configure = null)
    {
        return new StubHandler((_, _) =>
        {
            HttpResponseMessage response = new(status);
            if (body is not null)
            {
                response.Content = new StringContent(body, Encoding.UTF8);
                response.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType)
                {
                    CharSet = "utf-8",
                };
            }

            configure?.Invoke(response);
            return Task.FromResult(response);
        });
    }

    /// <summary>
    /// Marks <paramref name="content"/> as JSON, as every success REST v1
    /// answers is; the CLI refuses an unmarked success body without reading it.
    /// </summary>
    public static HttpContent AsJson(HttpContent content)
    {
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    public static StubHandler Value(string value)
    {
        return Answer(HttpStatusCode.OK, Json.Field(value));
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        lock (requests)
        {
            requests.Add(new RecordedRequest(
                request.Method,
                request.RequestUri!,
                request.Headers.Authorization?.ToString(),
                [.. request.Headers.Select(header => header.Key)
                    .Concat(request.Content?.Headers.Select(header => header.Key) ?? [])
                    .Order(StringComparer.OrdinalIgnoreCase)],
                request.Headers.TryGetValues("User-Agent", out IEnumerable<string>? agents)
                    ? string.Join(" ", agents)
                    : null));
        }

        return await respond(request, cancellationToken);
    }
}

internal static class Json
{
    public static string Field(string value)
    {
        return "{\"value\":" + Quote(value) + "}";
    }

    public static string Quote(string value)
    {
        return System.Text.Json.JsonSerializer.Serialize(value, CliTestJsonContext.Default.String);
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(string))]
internal sealed partial class CliTestJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
