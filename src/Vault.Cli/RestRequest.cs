using System.Net.Http.Headers;

namespace Vault.Cli;

/// <summary>
/// One request to REST v1: its method and target, the one success status it
/// accepts, and for a write its JSON body and the precondition or
/// idempotency header that write needs.
/// </summary>
/// <remarks>
/// The body is sent as it is, never logged or repeated, and only to the
/// target, which is always under the configured origin.
/// <see cref="Answered"/> is called as soon as the success status arrives,
/// before the body is read, because from that moment the server has acted on
/// the request whatever happens to the rest of the response.
/// </remarks>
internal sealed record RestCall(
    HttpMethod Method,
    Uri Uri,
    int Success,
    byte[]? Body = null,
    string? IfMatch = null,
    string? IdempotencyKey = null,
    Action? Answered = null,
    IReadOnlyList<string>? Redact = null)
{
    public static RestCall Get(Uri uri)
    {
        return new RestCall(HttpMethod.Get, uri, 200);
    }
}

/// <summary>
/// Sends one request to REST v1 and returns the body of its one documented
/// success, or throws the <see cref="CliFailure"/> its status, its transport,
/// or its body maps to (ADR 0015, "Exit codes").
/// </summary>
/// <remarks>
/// <para>
/// The CLI sends the request again only after a 429 that
/// <see cref="RateLimitBudget"/> admits. Underneath, the handler itself
/// resends it on a new connection, a few times within one attempt, when a
/// connection closes before any byte of a response; that goes to the same
/// origin by the same route. A redirect is not followed, so the
/// <c>Authorization</c> header never reaches an origin other than the
/// configured one.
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

    private const string DotSegmentPadding = "%20";

    private const string JsonMediaType = "application/json";

    private const string IfMatchHeader = "If-Match";

    private const string IdempotencyHeader = "Idempotency-Key";

    private const int NoContent = 204;

    /// <summary>
    /// The field endpoint for one field name, sent as one escaped segment. A
    /// name that is exactly <c>.</c> or <c>..</c> cannot travel bare, because
    /// the host removes dot segments, escaped or not, before routing. It is
    /// sent with one leading space instead, which the server's match ignores
    /// as it ignores the whitespace around any name (<c>docs/rest-api-v1.md</c>,
    /// "A field name in the path").
    /// </summary>
    public static Uri FieldUri(Uri origin, Guid entryId, string fieldName)
    {
        string segment = fieldName is "." or ".."
            ? DotSegmentPadding + fieldName
            : Uri.EscapeDataString(fieldName);
        return Under(origin, $"api/v1/entries/{entryId:D}/fields/{segment}");
    }

    public static Uri TotpUri(Uri origin, Guid entryId)
    {
        return Under(origin, $"api/v1/entries/{entryId:D}/totp");
    }

    public static Uri VaultsUri(Uri origin)
    {
        return Under(origin, "api/v1/vaults");
    }

    /// <summary>
    /// The redacted read of one entry. It never carries <c>reveal</c>, so the
    /// server reads no sensitive value for it and records no disclosure.
    /// </summary>
    public static Uri EntryUri(Uri origin, Guid entryId)
    {
        return Under(origin, $"api/v1/entries/{entryId:D}");
    }

    /// <summary>
    /// The entry listing. A parameter left <see langword="null"/> is left
    /// out, so a listing without a vault reaches the server, which refuses it.
    /// </summary>
    public static Uri EntriesUri(Uri origin, Guid? vaultId, Guid? collectionId, int? limit)
    {
        return Under(origin, "api/v1/entries" + Query(null, vaultId, collectionId, limit));
    }

    /// <summary>
    /// The search, with the query as an escaped query parameter, never part
    /// of the path.
    /// </summary>
    public static Uri SearchUri(Uri origin, string query, Guid? vaultId, Guid? collectionId, int? limit)
    {
        return Under(origin, "api/v1/entries/search" + Query(query, vaultId, collectionId, limit));
    }

    /// <summary>
    /// The entry collection, which a create is posted to.
    /// </summary>
    public static Uri CreateUri(Uri origin)
    {
        return Under(origin, "api/v1/entries");
    }

    /// <summary>
    /// The exit code a status maps to for a read, by the status alone,
    /// whatever the endpoint documents. 200 is the only success a read
    /// accepts.
    /// </summary>
    public static CliExitCode ForStatus(int status)
    {
        return ForStatus(status, 200);
    }

    /// <summary>
    /// The exit code a status maps to, by the status alone, whatever the
    /// endpoint documents. <paramref name="success"/> is the one success
    /// status the request accepts: 200 for a read or an update, 201 for a
    /// create, and 204 for a delete. Any other success status is 110.
    /// </summary>
    public static CliExitCode ForStatus(int status, int success)
    {
        return status switch
        {
            _ when status == success => CliExitCode.Success,
            >= 300 and < 400 => CliExitCode.TransportPolicy,
            401 => CliExitCode.Authentication,
            403 => CliExitCode.Forbidden,
            404 => CliExitCode.Absent,
            409 or 428 => CliExitCode.Conflict,
            412 => CliExitCode.VersionConflict,
            429 => CliExitCode.RateLimited,
            >= 400 and < 500 => CliExitCode.RequestRefused,
            _ => CliExitCode.ServerOrProtocol,
        };
    }

    /// <summary>
    /// Sends the read and returns the body of its <c>200</c>.
    /// <paramref name="proxyVariable"/> names the variable of the proxy the
    /// request goes through, or is <see langword="null"/> when it goes
    /// direct, so that a failure to reach the proxy is reported as one rather
    /// than as a failure to reach the endpoint.
    /// </summary>
    public static Task<byte[]> SendAsync(
        HttpMessageHandler handler,
        Uri requestUri,
        string token,
        CliInterrupt interrupt,
        TimeSpan timeout,
        RateLimitBudget budget,
        string? proxyVariable)
    {
        return SendAsync(handler, RestCall.Get(requestUri), token, interrupt, timeout, budget, proxyVariable);
    }

    /// <summary>
    /// Sends <paramref name="call"/> and returns the body of its success,
    /// which is empty for a <c>204</c>. A 429 the budget admits is the only
    /// answer that sends it again, and a 429 means the server did not act on
    /// it, so a write is never resent after the server has acted on it.
    /// </summary>
    public static async Task<byte[]> SendAsync(
        HttpMessageHandler handler,
        RestCall call,
        string token,
        CliInterrupt interrupt,
        TimeSpan timeout,
        RateLimitBudget budget,
        string? proxyVariable)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(budget);
        for (int attempt = 1; ; attempt++)
        {
            Attempt answer = await AttemptAsync(handler, call, token, interrupt, timeout, proxyVariable);
            if (answer.Body is not null)
            {
                return answer.Body;
            }

            if (!budget.TryAdmit(attempt, answer.RetryAfter, out TimeSpan delay, out string reason))
            {
                throw new CliFailure(answer.RateLimited!.Code, $"{answer.RateLimited.Message}; {reason}");
            }

            await budget.WaitAsync(delay, interrupt.Token);
        }
    }

    public static CliFailure Interrupted()
    {
        return new CliFailure(
            CliExitCode.Interrupted,
            "interrupted before the value was written");
    }

    /// <summary>
    /// One attempt, with its own deadline: the body of a 200, or a 429 with
    /// the refusal it would be reported as and the wait it asked for. Every
    /// other outcome throws the failure it maps to.
    /// </summary>
    private static async Task<Attempt> AttemptAsync(
        HttpMessageHandler handler,
        RestCall call,
        string token,
        CliInterrupt interrupt,
        TimeSpan timeout,
        string? proxyVariable)
    {
        using CancellationTokenSource deadline = new(timeout);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(
            interrupt.Token,
            deadline.Token);
        using HttpMessageInvoker invoker = new(handler, disposeHandler: false);
        using HttpRequestMessage request = new(call.Method, call.Uri);
        request.Headers.Authorization = new AuthenticationHeaderValue(BearerScheme, token);
        request.Headers.TryAddWithoutValidation("User-Agent", CliTransport.UserAgent);
        if (call.IfMatch is not null)
        {
            request.Headers.TryAddWithoutValidation(IfMatchHeader, call.IfMatch);
        }

        if (call.IdempotencyKey is not null)
        {
            request.Headers.TryAddWithoutValidation(IdempotencyHeader, call.IdempotencyKey);
        }

        if (call.Body is not null)
        {
            request.Content = new ByteArrayContent(call.Body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue(JsonMediaType);
        }

        EndpointReach? reach = CliTransport.ReachOf(handler);
        reach?.Reset();
        bool responded = false;

        try
        {
            using HttpResponseMessage response = await invoker.SendAsync(request, linked.Token);
            responded = true;
            int status = (int)response.StatusCode;
            CliExitCode code = ForStatus(status, call.Success);
            if (code == CliExitCode.RateLimited)
            {
                RetryConditionHeaderValue? retryAfter = response.Headers.RetryAfter;
                return new Attempt(
                    null,
                    await RefusalAsync(response, status, code, token, call, linked.Token),
                    retryAfter);
            }

            if (code != CliExitCode.Success)
            {
                throw await RefusalAsync(response, status, code, token, call, linked.Token);
            }

            call.Answered?.Invoke();

            // A delete's 204 has no body, and none is read.
            if (status == NoContent)
            {
                return new Attempt([], null, null);
            }

            // Every other success REST v1 answers is JSON. Anything else, a
            // captive portal's page or a site that is not Vault, is refused
            // before its body is read, so it cannot hold the CLI for the
            // budget and then be reported as a network failure.
            return IsJson(response.Content.Headers.ContentType)
                ? new Attempt(await ReadBodyAsync(response, linked.Token), null, null)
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
            throw Transport(exception.HttpRequestError, proxyVariable, BeforeEndpoint());
        }
        catch (HttpIOException exception)
        {
            throw Transport(exception.HttpRequestError, proxyVariable, BeforeEndpoint());
        }
        catch (IOException)
        {
            throw Transport(HttpRequestError.Unknown, proxyVariable, BeforeEndpoint());
        }

        // Whether the failure came before anything reached the endpoint
        // through the proxy: no response arrived, and the newest connection,
        // the one the request failed on, did not get past its tunnel. An
        // earlier connection, in this attempt or another, proves nothing
        // about that one.
        bool BeforeEndpoint()
        {
            return proxyVariable is not null
                && !responded
                && !(reach?.Reached ?? false);
        }
    }

    private static bool IsJson(MediaTypeHeaderValue? contentType)
    {
        return string.Equals(contentType?.MediaType, JsonMediaType, StringComparison.OrdinalIgnoreCase);
    }

    private static Uri Under(Uri origin, string relative)
    {
        return new Uri(origin.AbsoluteUri + relative, UriKind.Absolute);
    }

    private static string Query(string? query, Guid? vaultId, Guid? collectionId, int? limit)
    {
        List<string> parameters = [];
        if (query is not null)
        {
            parameters.Add("query=" + Uri.EscapeDataString(query));
        }

        if (vaultId is Guid vault)
        {
            parameters.Add($"vaultId={vault:D}");
        }

        if (collectionId is Guid collection)
        {
            parameters.Add($"collectionId={collection:D}");
        }

        if (limit is int bound)
        {
            parameters.Add("limit=" + bound.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        return parameters.Count == 0 ? string.Empty : "?" + string.Join('&', parameters);
    }

    /// <summary>
    /// The failure a transport error maps to. Through a <c>CONNECT</c>
    /// tunnel, a connection or name-resolution failure is the proxy's,
    /// because the proxy resolves and reaches the endpoint itself and reports
    /// its own failure to as a refused tunnel. So those name the proxy, by
    /// its variable and never its value, which may carry a password.
    /// </summary>
    /// <remarks>
    /// A reply that is not valid HTTP is the server's, 110, once the endpoint
    /// has been reached, directly or through the proxy's tunnel. Before that,
    /// through a proxy, it can only be the proxy's: the handler reports a
    /// <c>CONNECT</c> answered by something that is not an HTTP proxy, such
    /// as a TLS port or an SSH banner, exactly as it reports a malformed
    /// response from the endpoint. So it is 102 and names the proxy, and so is
    /// a reply that ends early at that point, which is how a short non-HTTP
    /// answer ends on some platforms. <paramref name="beforeEndpoint"/> says
    /// which side of that line the failure fell.
    /// </remarks>
    private static CliFailure Transport(HttpRequestError error, string? proxyVariable, bool beforeEndpoint)
    {
        bool malformed = error is HttpRequestError.InvalidResponse
            or HttpRequestError.HttpProtocolError
            or HttpRequestError.ConfigurationLimitExceeded;
        if (malformed && !beforeEndpoint)
        {
            return new CliFailure(
                CliExitCode.ServerOrProtocol,
                "the server's response was not valid HTTP");
        }

        string proxy = $"the proxy {proxyVariable} names";
        return new CliFailure(CliExitCode.Transport, (error, proxyVariable) switch
        {
            _ when beforeEndpoint && (malformed || error == HttpRequestError.ResponseEnded) =>
                $"no complete HTTP response came back through {proxy}; check that it names an HTTP proxy,"
                    + " not a TLS or other port",
            (HttpRequestError.NameResolutionError, null) => "the endpoint's host name could not be resolved",
            (HttpRequestError.NameResolutionError, _) => $"the host name of {proxy} could not be resolved",
            (HttpRequestError.SecureConnectionError, null) => "the TLS handshake failed, or the server's certificate is not trusted",
            (HttpRequestError.SecureConnectionError, _) =>
                $"the TLS handshake through {proxy} failed: the endpoint's certificate, or one the proxy"
                    + " presented in its place, is not trusted, or the proxy's own TLS failed",
            (HttpRequestError.ProxyTunnelError, _) => $"{proxy} did not open a tunnel to the endpoint",
            (HttpRequestError.ConnectionError, null) => "could not connect to the endpoint",
            (HttpRequestError.ConnectionError, _) => $"could not connect to {proxy}",
            (_, null) => "the connection to the endpoint failed",
            _ => $"the connection to the endpoint through {proxy} failed",
        });
    }

    private static async Task<CliFailure> RefusalAsync(
        HttpResponseMessage response,
        int status,
        CliExitCode code,
        string token,
        RestCall call,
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

        RefusedRequest request = call.IfMatch is not null
            ? RefusedRequest.ConditionalWrite
            : call.Method == HttpMethod.Get ? RefusedRequest.Read : RefusedRequest.Write;
        return new CliFailure(code, ProblemReport.Describe(status, code, problem, token, call.Redact, request));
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

    /// <summary>
    /// What one attempt produced: a body, or a 429's refusal and the wait it
    /// asked for.
    /// </summary>
    private sealed record Attempt(byte[]? Body, CliFailure? RateLimited, RetryConditionHeaderValue? RetryAfter);
}
