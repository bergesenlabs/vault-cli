using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vault.Cli.Tests;

/// <summary>
/// A loopback fake of the parts of GitHub's REST API that
/// <c>release.py publish</c> calls: a release by tag, the release list, create,
/// upload an asset, delete an asset, update a release, and the commit a tag
/// names. Plain HTTP, one request per connection, as urllib sends them.
/// </summary>
internal sealed class FakeReleasesApi : IDisposable
{
    public const string Repository = "bergesenlabs/vault-cli";

    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly Task serving;
    private readonly List<string> requests = [];
    private int nextId = 100;

    public FakeReleasesApi()
    {
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        serving = Task.Run(ServeAsync);
    }

    public int Port { get; }

    public string BaseUrl => string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{Port}");

    /// <summary>The commit <c>refs/tags/&lt;tag&gt;</c> names, by tag.</summary>
    public Dictionary<string, string> Tags { get; } = new(StringComparer.Ordinal);

    public List<JsonObject> Releases { get; } = [];

    /// <summary>A status to answer every upload with, instead of storing it.</summary>
    public HttpStatusCode? UploadFails { get; set; }

    /// <summary>The bodies of every create and update, in order.</summary>
    public List<JsonObject> Writes { get; } = [];

    public IReadOnlyList<string> Requests
    {
        get
        {
            lock (requests)
            {
                return [.. requests];
            }
        }
    }

    /// <summary>A release already there, published or draft, with assets.</summary>
    public JsonObject AddRelease(string tag, bool draft, params (string Name, byte[] Content, bool Digest)[] assets)
    {
        int id = nextId++;
        JsonObject release = new()
        {
            ["id"] = id,
            ["tag_name"] = tag,
            ["draft"] = draft,
            ["url"] = $"{BaseUrl}/repos/{Repository}/releases/{id}",
            ["upload_url"] = $"{BaseUrl}/uploads/repos/{Repository}/releases/{id}/assets{{?name,label}}",
            ["assets"] = new JsonArray(),
        };
        foreach ((string name, byte[] content, bool digest) in assets)
        {
            AddAsset(release, name, content, digest);
        }

        Releases.Add(release);
        return release;
    }

    public static IEnumerable<string> AssetNames(JsonObject release)
    {
        return release["assets"]!.AsArray().Select(asset => asset!["name"]!.GetValue<string>());
    }

    public void Dispose()
    {
        stop.Cancel();
        listener.Stop();
        try
        {
            serving.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // The listener was stopped under the accept.
        }

        stop.Dispose();
    }

    private static string Sha256(byte[] content)
    {
        return Convert.ToHexStringLower(SHA256.HashData(content));
    }

    private void AddAsset(JsonObject release, string name, byte[] content, bool digest)
    {
        int id = nextId++;
        JsonObject asset = new()
        {
            ["id"] = id,
            ["name"] = name,
            ["size"] = content.Length,
            ["url"] = $"{BaseUrl}/repos/{Repository}/releases/assets/{id}",
        };
        if (digest)
        {
            asset["digest"] = $"sha256:{Sha256(content)}";
        }

        release["assets"]!.AsArray().Add(asset);
    }

    private async Task ServeAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(stop.Token);
            }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }

            using (client)
            {
                await HandleAsync(client.GetStream());
            }
        }
    }

    private async Task HandleAsync(NetworkStream stream)
    {
        List<byte> head = [];
        while (head.Count < 4 || !(head[^4] == '\r' && head[^3] == '\n' && head[^2] == '\r' && head[^1] == '\n'))
        {
            int value = stream.ReadByte();
            if (value < 0)
            {
                return;
            }

            head.Add((byte)value);
        }

        string[] lines = Encoding.ASCII.GetString([.. head]).Split("\r\n");
        string[] requestLine = lines[0].Split(' ');
        string method = requestLine[0];
        string target = requestLine[1];
        int length = lines
            .Where(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            .Select(line => int.Parse(line["Content-Length:".Length..].Trim(), CultureInfo.InvariantCulture))
            .FirstOrDefault();
        byte[] body = new byte[length];
        await stream.ReadExactlyAsync(body);

        lock (requests)
        {
            requests.Add($"{method} {target}");
        }

        (int status, string contentType, byte[] payload) = Route(method, target, body);
        string reason = ((HttpStatusCode)status).ToString();
        byte[] response = Encoding.ASCII.GetBytes(string.Create(
            CultureInfo.InvariantCulture,
            $"HTTP/1.1 {status} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n"));
        await stream.WriteAsync(response);
        await stream.WriteAsync(payload);
    }

    private (int Status, string ContentType, byte[] Payload) Route(string method, string target, byte[] body)
    {
        string repository = $"/repos/{Repository}";
        string uploads = $"/uploads/repos/{Repository}/releases/";
        lock (Releases)
        {
            if (method == "GET" && target.StartsWith($"{repository}/commits/refs/tags/", StringComparison.Ordinal))
            {
                string tag = target[$"{repository}/commits/refs/tags/".Length..];
                return Tags.TryGetValue(tag, out string? commit)
                    ? (200, "application/vnd.github.sha", Encoding.ASCII.GetBytes(commit))
                    : (404, "application/json", "{}"u8.ToArray());
            }

            if (method == "GET" && target.StartsWith($"{repository}/releases/tags/", StringComparison.Ordinal))
            {
                string tag = Uri.UnescapeDataString(target[$"{repository}/releases/tags/".Length..]);
                JsonObject? release = Releases.FirstOrDefault(candidate =>
                    candidate["tag_name"]!.GetValue<string>() == tag && !candidate["draft"]!.GetValue<bool>());
                return release is null ? (404, "application/json", "{}"u8.ToArray()) : Json(200, release);
            }

            if (method == "GET" && target.StartsWith($"{repository}/releases?", StringComparison.Ordinal))
            {
                return Json(200, new JsonArray([.. Releases.Select(release => release.DeepClone())]));
            }

            if (method == "POST" && target == $"{repository}/releases")
            {
                JsonObject request = JsonNode.Parse(body)!.AsObject();
                Writes.Add(request);
                JsonObject created = AddRelease(request["tag_name"]!.GetValue<string>(), request["draft"]!.GetValue<bool>());
                return Json(201, created);
            }

            if (method == "POST" && target.StartsWith(uploads, StringComparison.Ordinal))
            {
                if (UploadFails is HttpStatusCode failure)
                {
                    return ((int)failure, "application/json", "{}"u8.ToArray());
                }

                string rest = target[uploads.Length..];
                int id = int.Parse(rest[..rest.IndexOf('/', StringComparison.Ordinal)], CultureInfo.InvariantCulture);
                string name = Uri.UnescapeDataString(rest[(rest.IndexOf("?name=", StringComparison.Ordinal) + "?name=".Length)..]);
                JsonObject release = Releases.Single(candidate => candidate["id"]!.GetValue<int>() == id);
                if (AssetNames(release).Contains(name, StringComparer.Ordinal))
                {
                    return (422, "application/json", "{\"message\":\"already_exists\"}"u8.ToArray());
                }

                AddAsset(release, name, body, digest: true);
                return Json(201, release["assets"]!.AsArray()[^1]!);
            }

            if (method == "DELETE" && target.StartsWith($"{repository}/releases/assets/", StringComparison.Ordinal))
            {
                int id = int.Parse(target[$"{repository}/releases/assets/".Length..], CultureInfo.InvariantCulture);
                foreach (JsonObject release in Releases)
                {
                    JsonArray assets = release["assets"]!.AsArray();
                    JsonNode? asset = assets.FirstOrDefault(candidate => candidate!["id"]!.GetValue<int>() == id);
                    if (asset is not null)
                    {
                        assets.Remove(asset);
                        return (204, "application/json", []);
                    }
                }

                return (404, "application/json", "{}"u8.ToArray());
            }

            if (method == "PATCH" && target.StartsWith($"{repository}/releases/", StringComparison.Ordinal))
            {
                int id = int.Parse(target[$"{repository}/releases/".Length..], CultureInfo.InvariantCulture);
                JsonObject request = JsonNode.Parse(body)!.AsObject();
                Writes.Add(request);
                JsonObject release = Releases.Single(candidate => candidate["id"]!.GetValue<int>() == id);
                release["draft"] = request["draft"]!.GetValue<bool>();
                return Json(200, release);
            }
        }

        return (404, "application/json", "{}"u8.ToArray());
    }

    private static (int, string, byte[]) Json(int status, JsonNode node)
    {
        return (status, "application/json", Encoding.UTF8.GetBytes(node.ToJsonString(JsonSerializerOptions.Default)));
    }
}
