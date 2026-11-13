using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Vault.Cli.Tests;

/// <summary>
/// A stub that answers by path, for the commands that make more than one
/// request in a run. A path no route names is answered 500 with no body, so
/// an unexpected request fails the run as 110 rather than going unnoticed.
/// </summary>
internal static class RouteStub
{
    public const string ProblemMediaType = "application/problem+json";

    public static StubHandler Serve(params (string Path, HttpStatusCode Status, string Body)[] routes)
    {
        return new StubHandler((request, _) =>
        {
            foreach ((string path, HttpStatusCode status, string body) in routes)
            {
                if (string.Equals(request.RequestUri!.AbsolutePath, path, StringComparison.Ordinal))
                {
                    HttpResponseMessage response = new(status)
                    {
                        Content = new StringContent(body, Encoding.UTF8),
                    };
                    response.Content.Headers.ContentType = new MediaTypeHeaderValue(
                        status == HttpStatusCode.OK ? "application/json" : ProblemMediaType);
                    return Task.FromResult(response);
                }
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        });
    }

    /// <summary>A problem document as REST v1 writes one.</summary>
    public static string Problem(int status, string type, string title, string detail, string extensions = "")
    {
        return $"{{\"type\":\"https://vault.invalid/problems/{type}\",\"title\":\"{title}\",\"status\":{status},"
            + $"\"detail\":\"{detail}\"{extensions}}}";
    }
}
