using System.Net;
using System.Text;

namespace Vault.Cli.Tests;

/// <summary>
/// <c>vault get</c> against a stub: what reaches stdout, what the request
/// carries, and how every status maps to an exit code.
/// </summary>
public sealed class GetCommandTests
{
    [Theory]
    [InlineData("correct horse battery staple")]
    [InlineData("ends with a newline\n")]
    [InlineData("two\r\nlines")]
    [InlineData("café ☃ \U0001F511")]
    public async Task TheValueIsWrittenExactlyWithNoTrailingNewline(string value)
    {
        string key = CliHarness.IssuedKey();
        StubHandler stub = StubHandler.Value(value);

        CliRun run = await CliHarness.RunAsync(CliHarness.Environment(key), stub, CliHarness.Get());

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(Encoding.UTF8.GetBytes(value), run.Stdout);
        Assert.Empty(run.Stderr);
        Assert.Single(stub.Requests);
    }

    [Theory]
    [InlineData("s3cret")]
    [InlineData("ends with a newline\n")]
    public async Task NewlineAppendsExactlyOneLineFeed(string value)
    {
        string key = CliHarness.IssuedKey();

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            StubHandler.Value(value),
            CliHarness.Get("Password", "--newline"));

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(Encoding.UTF8.GetBytes(value + "\n"), run.Stdout);
    }

    [Fact]
    public async Task TheRequestIsOneGetOfTheFieldWithTheBearerToken()
    {
        string key = CliHarness.IssuedKey();
        StubHandler stub = StubHandler.Value("v");

        await CliHarness.RunAsync(CliHarness.Environment(key), stub, CliHarness.Get("Username"));

        RecordedRequest request = Assert.Single(stub.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(
            $"{CliHarness.Origin}/api/v1/entries/{CliHarness.EntryId:D}/fields/Username",
            request.Uri.AbsoluteUri);
        Assert.Equal($"Bearer {key}", request.Authorization);
        Assert.DoesNotContain("reveal", request.Uri.Query, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The field is one path segment however it is spelled. A space, a
    /// slash, a percent sign, and a non-ASCII letter each arrive escaped, so
    /// the slash cannot split the segment and the percent sign cannot be read
    /// as the start of an escape the CLI did not write.
    /// </summary>
    [Fact]
    public async Task AFieldNameIsSentAsOnePercentEncodedSegment()
    {
        string key = CliHarness.IssuedKey();
        StubHandler stub = StubHandler.Value("v");

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            stub,
            CliHarness.Get("API key/prod 100% été"));

        Assert.Equal(0, run.ExitCode);
        Uri uri = Assert.Single(stub.Requests).Uri;
        Assert.Equal(
            $"/api/v1/entries/{CliHarness.EntryId:D}/fields/API%20key%2Fprod%20100%25%20%C3%A9t%C3%A9",
            uri.AbsolutePath);
        Assert.Equal(7, uri.Segments.Length);
        Assert.Equal(
            "API key/prod 100% été",
            Uri.UnescapeDataString(uri.Segments[^1]));
    }

    [Fact]
    public async Task TotpCallsTheTotpEndpointAndWritesTheCodeOnly()
    {
        string key = CliHarness.IssuedKey();
        StubHandler stub = StubHandler.Answer(
            HttpStatusCode.OK,
            "{\"code\":\"492039\",\"expiresAtUtc\":\"2026-10-14T10:00:30+00:00\",\"periodSeconds\":30}");

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            stub,
            "get",
            CliHarness.EntryId.ToString("D"),
            "--totp");

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("492039"u8.ToArray(), run.Stdout);
        Assert.Equal(
            $"/api/v1/entries/{CliHarness.EntryId:D}/totp",
            Assert.Single(stub.Requests).Uri.AbsolutePath);
    }

    [Fact]
    public async Task TotpHonoursNewline()
    {
        string key = CliHarness.IssuedKey();

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            StubHandler.Answer(HttpStatusCode.OK, "{\"code\":\"012345\"}"),
            "--newline",
            "get",
            "--totp",
            CliHarness.EntryId.ToString("D"));

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("012345\n"u8.ToArray(), run.Stdout);
    }

    /// <summary>
    /// The user agent names the CLI and its version, and nothing else names
    /// the client: the request carries exactly the bearer token and the user
    /// agent.
    /// </summary>
    [Fact]
    public async Task EveryRequestCarriesTheUserAgentAndNoOtherClientHeader()
    {
        string key = CliHarness.IssuedKey();
        StubHandler field = StubHandler.Value("v");
        StubHandler totp = StubHandler.Answer(HttpStatusCode.OK, "{\"code\":\"1\"}");
        StubHandler refused = StubHandler.Answer(HttpStatusCode.NotFound);
        Version version = typeof(VaultCli).Assembly.GetName().Version!;

        await CliHarness.RunAsync(CliHarness.Environment(key), field, CliHarness.Get());
        await CliHarness.RunAsync(
            CliHarness.Environment(key),
            totp,
            "get",
            CliHarness.EntryId.ToString("D"),
            "--totp");
        await CliHarness.RunAsync(CliHarness.Environment(key), refused, CliHarness.Get());

        RecordedRequest[] requests =
            [Assert.Single(field.Requests), Assert.Single(totp.Requests), Assert.Single(refused.Requests)];
        Assert.All(requests, request =>
        {
            Assert.Equal($"vault-cli/{version.Major}.{version.Minor}.{version.Build}", request.UserAgent);
            Assert.Matches(@"^vault-cli/\d+\.\d+\.\d+$", request.UserAgent);
            Assert.Equal(["Authorization", "User-Agent"], request.HeaderNames);
        });
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, 111)]
    [InlineData(HttpStatusCode.Unauthorized, 104)]
    [InlineData(HttpStatusCode.Forbidden, 105)]
    [InlineData(HttpStatusCode.NotFound, 106)]
    [InlineData(HttpStatusCode.MethodNotAllowed, 111)]
    [InlineData(HttpStatusCode.Conflict, 108)]
    [InlineData(HttpStatusCode.PreconditionFailed, 118)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, 111)]
    [InlineData((HttpStatusCode)418, 111)]
    [InlineData(HttpStatusCode.PreconditionRequired, 108)]
    [InlineData(HttpStatusCode.TooManyRequests, 109)]
    [InlineData(HttpStatusCode.InternalServerError, 110)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 110)]
    [InlineData((HttpStatusCode)599, 110)]
    [InlineData(HttpStatusCode.Created, 110)]
    [InlineData(HttpStatusCode.Accepted, 110)]
    [InlineData(HttpStatusCode.NoContent, 110)]
    [InlineData(HttpStatusCode.MovedPermanently, 103)]
    [InlineData(HttpStatusCode.NotModified, 103)]
    [InlineData(HttpStatusCode.TemporaryRedirect, 103)]
    public async Task EachStatusMapsToItsExitCodeAfterExactlyOneAttempt(
        HttpStatusCode status,
        int expected)
    {
        string key = CliHarness.IssuedKey();
        StubHandler stub = StubHandler.Answer(
            status,
            "{\"type\":\"https://vault.invalid/problems/x\",\"title\":\"T\"}",
            "application/problem+json",
            response => response.Headers.Location = new Uri("https://elsewhere.test/"));

        CliRun run = await CliHarness.RunAsync(CliHarness.Environment(key), stub, CliHarness.Get());

        Assert.Equal(expected, run.ExitCode);
        Assert.Empty(run.Stdout);
        Assert.Single(stub.Requests);
        Assert.Contains($"HTTP {(int)status}", run.Stderr, StringComparison.Ordinal);
    }

    /// <summary>
    /// 409, 412, and 428 are mapped by the status alone, so a read answered
    /// with one exits 108 or 118 although Vault answers them only to writes,
    /// and its line claims no write and no earlier read.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.Conflict, 108)]
    [InlineData(HttpStatusCode.PreconditionFailed, 118)]
    [InlineData(HttpStatusCode.PreconditionRequired, 108)]
    public async Task AReadAnsweredWithAWriteOnlyStatusSaysNothingAboutAWrite(HttpStatusCode status, int expected)
    {
        StubHandler stub = StubHandler.Answer(status, "{}", "application/problem+json");

        CliRun run = await CliHarness.RunAsync(CliHarness.Environment(CliHarness.IssuedKey()), stub, CliHarness.Get());

        Assert.Equal(expected, run.ExitCode);
        Assert.Single(stub.Requests);
        Assert.Contains("precondition", run.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("write", run.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("after it was read", run.Stderr, StringComparison.Ordinal);
    }

    /// <summary>
    /// A field named <c>.</c> or <c>..</c> is asked for by that name, and
    /// travels padded with one leading space, because the bare segment would
    /// be removed by the server's host before routing. A name that merely
    /// contains dots travels as it is.
    /// </summary>
    [Theory]
    [InlineData(".", "/fields/%20.")]
    [InlineData("..", "/fields/%20..")]
    [InlineData("...", "/fields/...")]
    [InlineData(". ", "/fields/.%20")]
    [InlineData("a.b", "/fields/a.b")]
    [InlineData("./x", "/fields/.%2Fx")]
    public async Task ADotFieldIsReadByItsName(string field, string expectedPath)
    {
        StubHandler stub = StubHandler.Value("dotted");

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(CliHarness.IssuedKey()),
            stub,
            CliHarness.Get(field));

        Assert.Equal(0, run.ExitCode);
        Assert.EndsWith(expectedPath, Assert.Single(stub.Requests).Uri.AbsoluteUri, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"value\":null}")]
    [InlineData("{\"value\":5}")]
    [InlineData("{\"Value\":\"wrong case\"}")]
    [InlineData("{\"value\":\"a\",\"value\":\"b\"}")]
    [InlineData("{\"value\":\"a\"} trailing")]
    [InlineData("{\"value\":\"a\"")]
    public async Task ASuccessBodyTheCliCannotParseIs110(string body)
    {
        string key = CliHarness.IssuedKey();
        StubHandler stub = StubHandler.Answer(HttpStatusCode.OK, body);

        CliRun run = await CliHarness.RunAsync(CliHarness.Environment(key), stub, CliHarness.Get());

        Assert.Equal(110, run.ExitCode);
        Assert.Single(stub.Requests);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"code\":\"\"}")]
    [InlineData("{\"code\":null}")]
    [InlineData("{\"value\":\"123456\"}")]
    public async Task ATotpBodyWithoutACodeIs110(string body)
    {
        string key = CliHarness.IssuedKey();

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            StubHandler.Answer(HttpStatusCode.OK, body),
            "get",
            CliHarness.EntryId.ToString("D"),
            "--totp");

        Assert.Equal(110, run.ExitCode);
    }

    /// <summary>
    /// The server stores a blank optional field as an empty value and returns
    /// it. A script capturing the output cannot tell an empty string from a
    /// value, so the CLI reports it as absent rather than exiting 0.
    /// </summary>
    [Fact]
    public async Task AFieldThatHoldsNoValueIsAbsentNotAnEmptySuccess()
    {
        string key = CliHarness.IssuedKey();

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            StubHandler.Answer(HttpStatusCode.OK, "{\"value\":\"\"}"),
            CliHarness.Get("Notes"));

        Assert.Equal(106, run.ExitCode);
        Assert.Contains("holds no value", run.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AWhitespaceValueIsAValue()
    {
        string key = CliHarness.IssuedKey();

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            StubHandler.Value(" "),
            CliHarness.Get());

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(" "u8.ToArray(), run.Stdout);
    }

    /// <summary>
    /// A lone surrogate is refused by the JSON reader, as a body the CLI
    /// cannot parse, before any value exists to encode.
    /// </summary>
    [Fact]
    public async Task AValueThatIsNotValidUnicodeIsNotWritten()
    {
        string key = CliHarness.IssuedKey();

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            StubHandler.Answer(HttpStatusCode.OK, "{\"value\":\"a\\ud800b\"}"),
            CliHarness.Get());

        Assert.Equal(110, run.ExitCode);
        Assert.Equal("vault: the server's response could not be read as Vault's\n", run.Stderr);
    }

    /// <summary>
    /// A declared length past the bound is refused before a byte of the body
    /// is read.
    /// </summary>
    [Fact]
    public async Task ADeclaredOversizedBodyIs110WithoutBeingRead()
    {
        string key = CliHarness.IssuedKey();
        EndlessStream body = new();
        StubHandler stub = new((_, _) =>
        {
            HttpResponseMessage response = new(HttpStatusCode.OK) { Content = StubHandler.AsJson(new StreamContent(body)) };
            response.Content.Headers.ContentLength = CliTransport.MaximumResponseBytes + 1;
            return Task.FromResult(response);
        });

        CliRun run = await CliHarness.RunAsync(CliHarness.Environment(key), stub, CliHarness.Get());

        Assert.Equal(110, run.ExitCode);
        Assert.Contains("larger than any Vault response", run.Stderr, StringComparison.Ordinal);
        Assert.Equal(0, body.BytesRead);
    }

    /// <summary>
    /// A body that declares no length and never ends is cut off within one
    /// read of the bound. Were the bound checked only once the stream ended,
    /// the read would run on until the budget expired, and this would exit
    /// 102 having read far past the bound.
    /// </summary>
    [Fact]
    public async Task AStreamedOversizedBodyIsCutOffAtTheBound()
    {
        string key = CliHarness.IssuedKey();
        EndlessStream body = new();
        StubHandler stub = new((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = StubHandler.AsJson(new StreamContent(body)),
        }));

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            _ => stub,
            TimeSpan.FromSeconds(5),
            null,
            CliHarness.Get());

        Assert.Equal(110, run.ExitCode);
        Assert.Contains("larger than any Vault response", run.Stderr, StringComparison.Ordinal);
        Assert.InRange(
            body.BytesRead,
            CliTransport.MaximumResponseBytes,
            CliTransport.MaximumResponseBytes + (64 * 1024));
    }

    public static TheoryData<string> UnreadableRefusalBodies() =>
        ["declared oversized", "streamed oversized", "fails part way", "never finishes"];

    /// <summary>
    /// The status is the answer to a refusal, and its body only adds detail.
    /// A refusal whose body is oversized, breaks, or never finishes is still
    /// reported by its own code, never as 110, which never takes a 4xx, and
    /// never as 102.
    /// </summary>
    [Theory]
    [MemberData(nameof(UnreadableRefusalBodies))]
    public async Task ARefusalWhoseBodyCannotBeReadKeepsItsStatusCode(string kind)
    {
        string key = CliHarness.IssuedKey();
        StubHandler stub = new((_, _) =>
        {
            Stream body = kind switch
            {
                "fails part way" => new FailingStream("{\"title\":\"Not"u8.ToArray()),
                "never finishes" => new StalledStream(null),
                _ => new EndlessStream(),
            };
            HttpResponseMessage response = new(HttpStatusCode.NotFound) { Content = new StreamContent(body) };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/problem+json");
            if (kind == "declared oversized")
            {
                response.Content.Headers.ContentLength = CliTransport.MaximumResponseBytes + 1;
            }

            return Task.FromResult(response);
        });

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            _ => stub,
            TimeSpan.FromMilliseconds(500),
            null,
            CliHarness.Get());

        Assert.Equal(106, run.ExitCode);
        Assert.Equal(
            "vault: not found, or outside what the agent key can reach (HTTP 404)\n",
            run.Stderr);
    }

    /// <summary>
    /// A refusal that is not a problem document is reported by its status
    /// without its body being read, so an error page that trickles in, or
    /// never finishes, does not hold the CLI for the budget.
    /// </summary>
    [Fact]
    public async Task ARefusalThatIsNotAProblemDocumentIsNotRead()
    {
        string key = CliHarness.IssuedKey();
        StubHandler stub = new((_, _) =>
        {
            HttpResponseMessage response = new(HttpStatusCode.BadGateway) { Content = new StreamContent(new StalledStream(null)) };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/html");
            return Task.FromResult(response);
        });
        System.Diagnostics.Stopwatch elapsed = System.Diagnostics.Stopwatch.StartNew();

        CliRun run = await CliHarness.RunAsync(CliHarness.Environment(key), stub, CliHarness.Get());

        Assert.Equal(110, run.ExitCode);
        Assert.Equal(
            "vault: the server failed or answered in a way vault does not expect (HTTP 502)\n",
            run.Stderr);
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(10), $"The refusal took {elapsed.Elapsed}.");
    }

    public static TheoryData<HttpStatusCode, string> InterruptedReads() => new()
    {
        { HttpStatusCode.OK, "breaks" },
        { HttpStatusCode.OK, "crosses the bound" },
        { HttpStatusCode.NotFound, "breaks" },
        { HttpStatusCode.NotFound, "crosses the bound" },
    };

    /// <summary>
    /// An interrupt that lands as a body read fails, or as it crosses the
    /// bound, is reported as the interrupt. The read's own failure would
    /// otherwise decide, as 102 or 110, and a 404 would stop being 106 or 115.
    /// </summary>
    [Theory]
    [MemberData(nameof(InterruptedReads))]
    public async Task AnInterruptDecidesWhateverTheReadDidAsItLanded(HttpStatusCode status, string read)
    {
        string key = CliHarness.IssuedKey();
        using CliInterrupt interrupt = new();
        StubHandler stub = new((_, _) =>
        {
            HttpResponseMessage response = new(status)
            {
                Content = new StreamContent(new InterruptingStream(interrupt, read == "breaks")),
            };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(
                status == HttpStatusCode.OK ? "application/json" : "application/problem+json");
            return Task.FromResult(response);
        });

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            _ => stub,
            null,
            interrupt,
            CliHarness.Get());

        Assert.True(interrupt.IsRaised);
        Assert.Equal(115, run.ExitCode);
    }

    [Fact]
    public async Task AnInterruptWhileARefusalBodyIsReadExits115()
    {
        string key = CliHarness.IssuedKey();
        using CliInterrupt interrupt = new();
        StubHandler stub = new((_, _) =>
        {
            HttpResponseMessage response = new(HttpStatusCode.NotFound)
            {
                Content = new StreamContent(new StalledStream(interrupt)),
            };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/problem+json");
            return Task.FromResult(response);
        });

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            _ => stub,
            null,
            interrupt,
            CliHarness.Get());

        Assert.True(interrupt.IsRaised, "The refusal's body was never read.");
        Assert.Equal(115, run.ExitCode);
    }

    /// <summary>
    /// The server answers every authentication failure with an empty 401, and
    /// the CLI reads nothing from one, so a 401 that does carry a body or
    /// extra headers is reported byte for byte as the plain one is.
    /// </summary>
    [Fact]
    public async Task EveryUnauthorizedResponseIsReportedIdentically()
    {
        string key = CliHarness.IssuedKey();
        StubHandler[] answers =
        [
            StubHandler.Answer(
                HttpStatusCode.Unauthorized,
                configure: response => response.Headers.WwwAuthenticate.ParseAdd("Bearer")),
            StubHandler.Answer(
                HttpStatusCode.Unauthorized,
                "{\"type\":\"https://vault.invalid/problems/revoked\",\"title\":\"Key revoked\",\"detail\":\"Revoked on Tuesday\"}",
                "application/problem+json"),
            StubHandler.Answer(
                HttpStatusCode.Unauthorized,
                "expired",
                "text/plain",
                response => response.Headers.WwwAuthenticate.ParseAdd(
                    "Bearer error=\"invalid_token\", error_description=\"The token expired\"")),
        ];

        List<CliRun> runs = [];
        foreach (StubHandler answer in answers)
        {
            runs.Add(await CliHarness.RunAsync(CliHarness.Environment(key), answer, CliHarness.Get()));
        }

        Assert.All(runs, run => Assert.Equal(104, run.ExitCode));
        Assert.Single(runs.Select(run => run.Stderr).Distinct(StringComparer.Ordinal));
        Assert.DoesNotContain("revoked", runs[1].Stderr, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("expired", runs[2].Stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AProblemDocumentIsReportedByTypeTitleAndDetailAlone()
    {
        string key = CliHarness.IssuedKey();
        const string Problem =
            """
            {
              "type": "https://vault.invalid/problems/not-found",
              "title": "Not found",
              "status": 404,
              "detail": "No such vault, collection, entry, or field.",
              "instance": "/api/v1/entries/x/fields/INSTANCE-MARKER",
              "traceId": "00-TRACE-MARKER-01",
              "extra": { "nested": "NESTED-MARKER", "list": ["LIST-MARKER"] }
            }
            """;

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            StubHandler.Answer(HttpStatusCode.NotFound, Problem, "application/problem+json"),
            CliHarness.Get());

        Assert.Equal(106, run.ExitCode);
        Assert.Equal(
            "vault: not found, or outside what the agent key can reach (HTTP 404): Not found:"
                + " No such vault, collection, entry, or field."
                + " (https://vault.invalid/problems/not-found)\n",
            run.Stderr);
        Assert.DoesNotContain("MARKER", run.Stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("application/json", "{\"title\":\"Not a problem\"}")]
    [InlineData("text/html", "<h1>Gateway</h1>")]
    [InlineData("application/problem+json", "not json")]
    [InlineData("application/problem+json", "{\"title\":7}")]
    [InlineData("application/problem+json", "[\"title\"]")]
    public async Task ABodyThatIsNotAProblemDocumentIsReportedByStatusAlone(
        string mediaType,
        string body)
    {
        string key = CliHarness.IssuedKey();

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            StubHandler.Answer(HttpStatusCode.BadGateway, body, mediaType),
            CliHarness.Get());

        Assert.Equal(110, run.ExitCode);
        Assert.Equal(
            "vault: the server failed or answered in a way vault does not expect (HTTP 502)\n",
            run.Stderr);
    }

    /// <summary>
    /// Problem text is server text on a terminal. A line break cannot split
    /// the one diagnostic line, an escape sequence cannot reach the terminal,
    /// and a member cannot run on without bound.
    /// </summary>
    [Fact]
    public async Task ProblemTextCannotBreakTheLineOrDriveTheTerminal()
    {
        string key = CliHarness.IssuedKey();
        string title = "Line one\nLine two\u001b[31m red ‮ reversed " + new string('t', 500);
        string body = "{\"title\":" + Json.Quote(title) + ",\"detail\":\"d\\r\\ne\"}";

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            StubHandler.Answer(HttpStatusCode.BadRequest, body, "application/problem+json"),
            CliHarness.Get());

        Assert.Equal(111, run.ExitCode);
        Assert.DoesNotContain('\u001b', run.Stderr);
        Assert.DoesNotContain('‮', run.Stderr);
        Assert.DoesNotContain('\r', run.Stderr);
        Assert.Contains("Line one?Line two?[31m red ? reversed", run.Stderr, StringComparison.Ordinal);
        Assert.Contains(": d??e", run.Stderr, StringComparison.Ordinal);
        Assert.True(run.Stderr.Length < 400, $"The diagnostic ran to {run.Stderr.Length} characters.");
    }

    /// <summary>
    /// A server that echoes the bearer token into a problem document still
    /// cannot put it in a CI log through the CLI.
    /// </summary>
    [Fact]
    public async Task AProblemThatEchoesTheTokenIsRedacted()
    {
        string key = CliHarness.IssuedKey();
        string body = "{\"title\":\"Bad " + key + "\",\"detail\":\"" + key + "\",\"type\":\"" + key + "\"}";

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            StubHandler.Answer(HttpStatusCode.Forbidden, body, "application/problem+json"),
            CliHarness.Get());

        Assert.Equal(105, run.ExitCode);
        Assert.Contains("Bad [redacted]", run.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnInterruptDuringTheRequestExits115WithNothingWritten()
    {
        string key = CliHarness.IssuedKey();
        using CliInterrupt interrupt = new();
        StubHandler stub = new(async (_, cancellationToken) =>
        {
            interrupt.Raise();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("The interrupt did not cancel the request.");
        });

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            _ => stub,
            null,
            interrupt,
            CliHarness.Get());

        Assert.Equal(115, run.ExitCode);
        Assert.Single(stub.Requests);
        Assert.Contains("interrupted", run.Stderr, StringComparison.Ordinal);
    }

    /// <summary>
    /// The response's headers have arrived and the interrupt lands before its
    /// body is read, so the read is cancelled and nothing is written. The
    /// check immediately before the write is held by
    /// <see cref="AnInterruptAfterTheBodyIsReadButBeforeTheWriteExits115"/>.
    /// </summary>
    [Fact]
    public async Task AnInterruptAfterTheResponseButBeforeTheWriteExits115()
    {
        string key = CliHarness.IssuedKey();
        using CliInterrupt interrupt = new();
        StubHandler stub = new((_, _) =>
        {
            interrupt.Raise();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = StubHandler.AsJson(new StringContent(Json.Field("must not appear"))),
            });
        });

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            _ => stub,
            null,
            interrupt,
            CliHarness.Get());

        Assert.Equal(115, run.ExitCode);
    }

    /// <summary>
    /// The interrupt lands as the last byte of the body is read, after the
    /// request can no longer be cancelled, so only the check immediately
    /// before the write stands between it and a value on stdout.
    /// </summary>
    [Fact]
    public async Task AnInterruptAfterTheBodyIsReadButBeforeTheWriteExits115()
    {
        string key = CliHarness.IssuedKey();
        using CliInterrupt interrupt = new();
        StubHandler stub = new((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = StubHandler.AsJson(new StreamContent(new InterruptAtEndStream(
                Encoding.UTF8.GetBytes(Json.Field("must not appear")),
                interrupt))),
        }));

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            _ => stub,
            null,
            interrupt,
            CliHarness.Get());

        Assert.True(interrupt.IsRaised);
        Assert.Equal(115, run.ExitCode);
    }

    /// <summary>
    /// The write is the one step that cannot be taken back. A stdout that
    /// fails part way exits 117 and says part of the value may have reached
    /// it, whether or not an interrupt landed during the write: once the
    /// write has started, "interrupted before the value was written" would be
    /// false.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStdoutThatFailsPartWayExits117AndSaysSo(bool interruptDuringWrite)
    {
        string key = CliHarness.IssuedKey();
        using CliInterrupt interrupt = new();
        BreakingStdout stdout = new(interruptDuringWrite ? interrupt : null);

        (int exitCode, string stderr) = await CliHarness.RunWithStdoutAsync(
            CliHarness.Environment(key),
            StubHandler.Value(new string('v', 10_000)),
            stdout,
            interrupt,
            CliHarness.Get());

        Assert.Equal(interruptDuringWrite, interrupt.IsRaised);
        Assert.Equal(117, exitCode);
        Assert.Equal(
            "vault: stdout failed while the value was being written, and part of it may have reached stdout\n",
            stderr);
        Assert.Equal(5_000, stdout.Accepted);
    }

    /// <summary>
    /// A success that is not JSON, a captive portal's page or a site that is
    /// not Vault, is refused as 110 before its body is read, so it cannot hold
    /// the CLI for the budget and then be reported as a network failure.
    /// </summary>
    [Theory]
    [InlineData("text/html")]
    [InlineData("application/problem+json")]
    [InlineData(null)]
    public async Task ASuccessThatIsNotJsonIsRefusedUnread(string? mediaType)
    {
        string key = CliHarness.IssuedKey();
        EndlessStream body = new();
        StubHandler stub = new((_, _) =>
        {
            HttpResponseMessage response = new(HttpStatusCode.OK) { Content = new StreamContent(body) };
            if (mediaType is not null)
            {
                response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(mediaType);
            }

            return Task.FromResult(response);
        });

        CliRun run = await CliHarness.RunAsync(CliHarness.Environment(key), stub, CliHarness.Get());

        Assert.Equal(110, run.ExitCode);
        Assert.Equal(
            "vault: the server answered with something other than JSON; is the endpoint a Vault server?\n",
            run.Stderr);
        Assert.Equal(0, body.BytesRead);
    }

    [Fact]
    public async Task AnInterruptBeforeTheRequestSendsNothing()
    {
        string key = CliHarness.IssuedKey();
        using CliInterrupt interrupt = new();
        interrupt.Raise();
        StubHandler stub = StubHandler.Value("v");

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            _ => stub,
            null,
            interrupt,
            CliHarness.Get());

        Assert.Equal(115, run.ExitCode);
        Assert.Empty(stub.Requests);
    }

    [Fact]
    public async Task AnUnanticipatedExceptionInTheRequestPathExits117()
    {
        string key = CliHarness.IssuedKey();
        StubHandler stub = new((_, _) => throw new InvalidOperationException("boom " + key));

        CliRun run = await CliHarness.RunAsync(CliHarness.Environment(key), stub, CliHarness.Get());

        Assert.Equal(117, run.ExitCode);
        Assert.Equal("vault: internal error (InvalidOperationException)\n", run.Stderr);
    }

    [Fact]
    public async Task AnExceptionCreatingTheHandlerExits117()
    {
        string key = CliHarness.IssuedKey();

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            _ => throw new NotSupportedException(),
            null,
            null,
            CliHarness.Get());

        Assert.Equal(117, run.ExitCode);
    }

    /// <summary>
    /// A connection that drops after the headers, part way through the body,
    /// writes nothing: the value is printed only once it has been read whole.
    /// </summary>
    [Fact]
    public async Task ABodyThatFailsPartWayWritesNothing()
    {
        string key = CliHarness.IssuedKey();
        StubHandler stub = new((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = StubHandler.AsJson(new StreamContent(new FailingStream("{\"value\":\"partial-"u8.ToArray()))),
        }));

        CliRun run = await CliHarness.RunAsync(CliHarness.Environment(key), stub, CliHarness.Get());

        Assert.Equal(102, run.ExitCode);
        Assert.DoesNotContain("partial", run.StdoutText, StringComparison.Ordinal);
    }

    public static TheoryData<string, HttpRequestError, int, string> TransportErrors()
    {
        const string Direct = "direct";
        const string Before = "through a proxy, before the endpoint";
        const string After = "through a proxy, after the endpoint answered";
        const string Proxy = "the proxy HTTPS_PROXY names";
        const string NotHttp = "no complete HTTP response came back through " + Proxy
            + "; check that it names an HTTP proxy, not a TLS or other port";
        const string ProxiedTls = "the TLS handshake through " + Proxy + " failed: the endpoint's certificate,"
            + " or one the proxy presented in its place, is not trusted, or the proxy's own TLS failed";
        return new()
        {
            { Direct, HttpRequestError.NameResolutionError, 102, "the endpoint's host name could not be resolved" },
            { Direct, HttpRequestError.ConnectionError, 102, "could not connect to the endpoint" },
            { Direct, HttpRequestError.SecureConnectionError, 102, "the TLS handshake failed, or the server's certificate is not trusted" },
            { Direct, HttpRequestError.ResponseEnded, 102, "the connection to the endpoint failed" },
            { Direct, HttpRequestError.Unknown, 102, "the connection to the endpoint failed" },
            { Direct, HttpRequestError.InvalidResponse, 110, "the server's response was not valid HTTP" },
            { Direct, HttpRequestError.HttpProtocolError, 110, "the server's response was not valid HTTP" },
            { Direct, HttpRequestError.ConfigurationLimitExceeded, 110, "the server's response was not valid HTTP" },
            { Before, HttpRequestError.NameResolutionError, 102, "the host name of " + Proxy + " could not be resolved" },
            { Before, HttpRequestError.ConnectionError, 102, "could not connect to " + Proxy },
            { Before, HttpRequestError.SecureConnectionError, 102, ProxiedTls },
            { Before, HttpRequestError.ProxyTunnelError, 102, Proxy + " did not open a tunnel to the endpoint" },
            { Before, HttpRequestError.ResponseEnded, 102, NotHttp },
            { Before, HttpRequestError.Unknown, 102, "the connection to the endpoint through " + Proxy + " failed" },
            { Before, HttpRequestError.InvalidResponse, 102, NotHttp },
            { Before, HttpRequestError.HttpProtocolError, 102, NotHttp },
            { Before, HttpRequestError.ConfigurationLimitExceeded, 102, NotHttp },
            { After, HttpRequestError.ConnectionError, 102, "could not connect to " + Proxy },
            { After, HttpRequestError.ResponseEnded, 102, NotHttp },
            { After, HttpRequestError.Unknown, 102, "the connection to the endpoint through " + Proxy + " failed" },
            { After, HttpRequestError.InvalidResponse, 102, NotHttp },
            { After, HttpRequestError.HttpProtocolError, 102, NotHttp },
            { After, HttpRequestError.ConfigurationLimitExceeded, 102, NotHttp },
        };
    }

    /// <summary>
    /// A body that ends early through a proxy, after the response arrived,
    /// is the connection's failure and is not blamed on the proxy setting: a
    /// response already came back through it from the endpoint.
    /// </summary>
    [Fact]
    public async Task ABodyThatEndsEarlyThroughAProxyAfterTheResponseIsTheConnections()
    {
        string key = CliHarness.IssuedKey();
        StubHandler stub = new((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = StubHandler.AsJson(new StreamContent(new FailingStream(
                "{\"value\":\"partial-"u8.ToArray(),
                () => new HttpIOException(HttpRequestError.ResponseEnded)))),
        }));

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key, (CliProxy.Variable, "http://proxy.example.com:3128")),
            stub,
            CliHarness.Get());

        Assert.Equal("vault: the connection to the endpoint through the proxy HTTPS_PROXY names failed\n", run.Stderr);
        Assert.Equal(102, run.ExitCode);
    }

    /// <summary>
    /// Every transport error maps to one code and one whole line, direct and
    /// through a proxy. The stub stands in for the handler, so no connection
    /// is ever marked as having reached the endpoint and no response arrives:
    /// through a proxy that is a failure before the endpoint, which only the
    /// proxy can have caused. An earlier attempt answered with a 429 does not
    /// change that, which shows only that the CLI carries no state from one
    /// attempt to the next; that each attempt has a connection of its own is
    /// shown on real sockets by the retry tests in <c>ProxyTests</c> and
    /// <c>TransportTests</c>.
    /// </summary>
    [Theory]
    [MemberData(nameof(TransportErrors))]
    public async Task ATransportErrorMapsByItsKind(string route, HttpRequestError error, int expected, string line)
    {
        string key = CliHarness.IssuedKey();
        bool answerFirst = route.EndsWith("answered", StringComparison.Ordinal);
        int attempts = 0;
        StubHandler stub = new((_, _) =>
        {
            if (answerFirst && Interlocked.Increment(ref attempts) == 1)
            {
                HttpResponseMessage limited = new(HttpStatusCode.TooManyRequests);
                limited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
                return Task.FromResult(limited);
            }

            throw new HttpRequestException(error, "failed for " + key);
        });
        Dictionary<string, string?> environment = route == "direct"
            ? CliHarness.Environment(key)
            : CliHarness.Environment(key, (CliProxy.Variable, "http://proxy.example.com:3128"));

        CliRun run = await CliHarness.RunAsync(environment, stub, CliHarness.Get());

        Assert.Equal($"vault: {line}\n", run.Stderr);
        Assert.Equal(expected, run.ExitCode);
        Assert.Equal(answerFirst ? 2 : 1, stub.Requests.Count);
    }

    /// <summary>
    /// A stdout that takes half of what it is given and then fails, as a
    /// full disk behind a redirect does, raising the interrupt first if given
    /// one.
    /// </summary>
    private sealed class BreakingStdout(CliInterrupt? interrupt) : Stream
    {
        public int Accepted { get; private set; }

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Accepted += buffer.Length / 2;
            interrupt?.Raise();
            throw new IOException("No space left on device.");
        }

        public override void Flush()
        {
            // Nothing is buffered.
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }

    /// <summary>
    /// A body that never ends, counting what was taken from it.
    /// </summary>
    private sealed class EndlessStream : Stream
    {
        private long bytesRead;

        public long BytesRead => Interlocked.Read(ref bytesRead);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            buffer.AsSpan(offset, count).Fill((byte)'x');
            Interlocked.Add(ref bytesRead, count);
            return count;
        }

        public override void Flush()
        {
            // Nothing is written to a read-only stream.
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>
    /// A body that raises the interrupt on the read that would cross the
    /// bound, then either throws as a dropped connection does or returns the
    /// bytes that cross it. Reads are synchronous so no cancellation token is
    /// consulted and the read's own failure is what reaches the CLI.
    /// </summary>
    private sealed class InterruptingStream(CliInterrupt interrupt, bool breaks) : Stream
    {
        private long position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (position + count > CliTransport.MaximumResponseBytes)
            {
                interrupt.Raise();
                if (breaks)
                {
                    throw new IOException("The connection was reset.");
                }
            }

            buffer.AsSpan(offset, count).Fill((byte)'x');
            position += count;
            return count;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            byte[] chunk = new byte[buffer.Length];
            int read = Read(chunk, 0, chunk.Length);
            chunk.AsSpan(0, read).CopyTo(buffer.Span);
            return ValueTask.FromResult(read);
        }

        public override void Flush()
        {
            // Nothing is written to a read-only stream.
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>
    /// A body that never sends a byte, and optionally raises an interrupt
    /// the moment it is first read.
    /// </summary>
    private sealed class StalledStream(CliInterrupt? interrupt) : Stream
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

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            interrupt?.Raise();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override void Flush()
        {
            // Nothing is written to a read-only stream.
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class InterruptAtEndStream(byte[] bytes, CliInterrupt interrupt) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = base.Read(buffer, offset, count);
            if (read == 0)
            {
                interrupt.Raise();
            }

            return read;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = base.Read(buffer.Span);
            if (read == 0)
            {
                interrupt.Raise();
            }

            return ValueTask.FromResult(read);
        }
    }

    private sealed class FailingStream(byte[] prefix, Func<Exception>? failure = null) : Stream
    {
        private int position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (position < prefix.Length)
            {
                int copied = Math.Min(count, prefix.Length - position);
                Array.Copy(prefix, position, buffer, offset, copied);
                position += copied;
                return copied;
            }

            throw failure?.Invoke() ?? new IOException("The connection was reset.");
        }

        public override void Flush()
        {
            // Nothing is written to a read-only stream.
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
