using System.Net.Http.Headers;

namespace Vault.Cli;

/// <summary>
/// Sends one read to REST v1 and returns the body of a <c>200</c>, or throws
/// the <see cref="CliFailure"/> its status, its transport, or its body maps
/// to (ADR 0015, "Exit codes").
/// </summary>
/// <remarks>
/// <para>
/// Exactly one request is sent, whatever comes back. A redirect is not
/// followed, so the <c>Authorization</c> header never reaches an origin other
/// than the configured one, and a 429 is reported at once; the bounded retry
/// arrives in #509.
/// </para>
/// <para>
/// The body is read in full, up to <see cref="CliTransport.MaximumResponseBytes"/>,
/// before anything is parsed, and the caller writes the value only after
/// parsing succeeds. So a connection that drops part way through leaves
/// nothing on stdout.
/// </para>
/// </remarks>
internal static class RestRequest
{
    private const string BearerScheme = "Bearer";

    private const int ReadChunkBytes = 16 * 1024;

    public static Uri FieldUri(Uri origin, Guid entryId, string fieldName)
    {
        return Under(origin, $"api/v1/entries/{entryId:D}/fields/{Uri.EscapeDataString(fieldName)}");
    }

    public static Uri TotpUri(Uri origin, Guid entryId)
    {
        return Under(origin, $"api/v1/entries/{entryId:D}/totp");
    }

    /// <summary>
    /// The exit code a status maps to, by the status alone, whatever the
    /// endpoint documents. 200 is the only success a read accepts.
    /// </summary>
    public static CliExitCode ForStatus(int status)
    {
        return status switch
        {
            200 => CliExitCode.Success,
            >= 300 and < 400 => CliExitCode.TransportPolicy,
            401 => CliExitCode.Authentication,
            403 => CliExitCode.Forbidden,
            404 => CliExitCode.Absent,
            409 or 412 or 428 => CliExitCode.Conflict,
            429 => CliExitCode.RateLimited,
            >= 400 and < 500 => CliExitCode.RequestRefused,
            _ => CliExitCode.ServerOrProtocol,
        };
    }

    public static async Task<byte[]> SendAsync(
        HttpMessageHandler handler,
        Uri requestUri,
        string token,
        CliInterrupt interrupt,
        TimeSpan timeout)
    {
        using CancellationTokenSource deadline = new(timeout);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(
            interrupt.Token,
            deadline.Token);
        using HttpMessageInvoker invoker = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(HttpMethod.Get, requestUri);
        request.Headers.Authorization = new AuthenticationHeaderValue(BearerScheme, token);
        request.Headers.TryAddWithoutValidation("User-Agent", CliTransport.UserAgent);

        try
        {
            using HttpResponseMessage response = await invoker.SendAsync(request, linked.Token);
            int status = (int)response.StatusCode;
            CliExitCode code = ForStatus(status);
            if (code != CliExitCode.Success)
            {
                throw await RefusalAsync(response, status, code, token, linked.Token);
            }

            // Every read REST v1 answers with 200 is JSON. Anything else, a
            // captive portal's page or a site that is not Vault, is refused
            // before its body is read, so it cannot hold the CLI for the
            // budget and then be reported as a network failure.
            return IsJson(response.Content.Headers.ContentType)
                ? await ReadBodyAsync(response, linked.Token)
                : throw new CliFailure(
                    CliExitCode.ServerOrProtocol,
                    "the server answered with something other than JSON; is the endpoint a Vault server?");
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            throw new CliFailure(
                CliExitCode.Transport,
                $"no complete answer within {timeout.TotalSeconds:0} seconds");
        }
        catch (HttpRequestException exception)
        {
            throw Transport(exception.HttpRequestError);
        }
        catch (HttpIOException exception)
        {
            throw Transport(exception.HttpRequestError);
        }
        catch (IOException)
        {
            throw Transport(HttpRequestError.Unknown);
        }
    }

    public static CliFailure Interrupted()
    {
        return new CliFailure(
            CliExitCode.Interrupted,
            "interrupted before the value was written");
    }

    private static bool IsJson(MediaTypeHeaderValue? contentType)
    {
        return string.Equals(contentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase);
    }

    private static Uri Under(Uri origin, string relative)
    {
        return new Uri(origin.AbsoluteUri + relative, UriKind.Absolute);
    }

    private static CliFailure Transport(HttpRequestError error)
    {
        return error switch
        {
            HttpRequestError.InvalidResponse
                or HttpRequestError.HttpProtocolError
                or HttpRequestError.ConfigurationLimitExceeded => new CliFailure(
                    CliExitCode.ServerOrProtocol,
                    "the server's response was not valid HTTP"),
            HttpRequestError.NameResolutionError => new CliFailure(
                CliExitCode.Transport,
                "the endpoint's host name could not be resolved"),
            HttpRequestError.SecureConnectionError => new CliFailure(
                CliExitCode.Transport,
                "the TLS handshake failed, or the server's certificate is not trusted"),
            HttpRequestError.ConnectionError => new CliFailure(
                CliExitCode.Transport,
                "could not connect to the endpoint"),
            _ => new CliFailure(
                CliExitCode.Transport,
                "the connection to the endpoint failed"),
        };
    }

    private static async Task<CliFailure> RefusalAsync(
        HttpResponseMessage response,
        int status,
        CliExitCode code,
        string token,
        CancellationToken cancellationToken)
    {
        switch (code)
        {
            case CliExitCode.Authentication:
                return new CliFailure(code, ProblemReport.Unauthorized);

            case CliExitCode.TransportPolicy:
                return new CliFailure(
                    code,
                    $"the server answered with a redirect (HTTP {status}), and vault follows none");
        }

        ProblemBody? problem = null;
        try
        {
            if (ProblemReport.IsProblem(response.Content.Headers.ContentType))
            {
                problem = ProblemReport.Parse(await ReadBodyAsync(response, cancellationToken));
            }
        }
        catch (Exception exception) when (exception
            is CliFailure or IOException or HttpRequestException or OperationCanceledException)
        {
            // The status is the answer. A body that cannot be read, or runs
            // past the bound or the deadline, only costs the detail. An
            // interrupt that cancelled the read is still reported as one,
            // because VaultCli maps every failure under an interrupt to 115.
        }

        return new CliFailure(code, ProblemReport.Describe(status, code, problem, token));
    }

    private static async Task<byte[]> ReadBodyAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength > CliTransport.MaximumResponseBytes)
        {
            throw TooLarge();
        }

        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using MemoryStream body = new();
        byte[] chunk = new byte[ReadChunkBytes];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (body.Length + read > CliTransport.MaximumResponseBytes)
            {
                throw TooLarge();
            }

            body.Write(chunk, 0, read);
        }

        return body.ToArray();
    }

    private static CliFailure TooLarge()
    {
        return new CliFailure(
            CliExitCode.ServerOrProtocol,
            "the server's response is larger than any Vault response");
    }
}
