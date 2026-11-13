using System.Net;
using System.Net.Http.Headers;

namespace Vault.Cli.Tests;

/// <summary>
/// The bounded retry on 429. Every wait goes through a recording clock, so
/// each test asserts the delays the CLI asked for and the requests it sent,
/// and none of them sleeps.
/// </summary>
public sealed class RateLimitTests
{
    [Fact]
    public async Task OneWaitThenSuccessPrintsTheValueAfterTwoRequests()
    {
        StubHandler stub = Sequence(Limited(TimeSpan.FromSeconds(1)), Value("after"));
        RecordingTimeProvider clock = new();

        CliRun run = await Run(stub, clock);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("after"u8.ToArray(), run.Stdout);
        Assert.Equal(2, stub.Requests.Count);
        Assert.Equal([TimeSpan.FromSeconds(1)], clock.Delays);
    }

    /// <summary>
    /// Each attempt is a new request carrying the same token, to the same
    /// address, with nothing added.
    /// </summary>
    [Fact]
    public async Task ARetryResendsTheSameRequest()
    {
        StubHandler stub = Sequence(Limited(TimeSpan.Zero), Value("v"));

        await Run(stub, new RecordingTimeProvider());

        Assert.Equal(2, stub.Requests.Count);
        Assert.Equal(stub.Requests[0].Uri, stub.Requests[1].Uri);
        Assert.Equal(stub.Requests[0].Authorization, stub.Requests[1].Authorization);
        Assert.Equal(stub.Requests[0].HeaderNames, stub.Requests[1].HeaderNames);
    }

    [Fact]
    public async Task ThreeRateLimitsExit109AfterExactlyThreeRequests()
    {
        StubHandler stub = Sequence(
            Limited(TimeSpan.FromSeconds(1)),
            Limited(TimeSpan.FromSeconds(1)),
            Limited(TimeSpan.FromSeconds(1)),
            Value("never"));
        RecordingTimeProvider clock = new();

        CliRun run = await Run(stub, clock);

        Assert.Equal(109, run.ExitCode);
        Assert.Equal(3, stub.Requests.Count);
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)], clock.Delays);
        Assert.Contains("gave up after 3 attempts", run.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AWaitPastTheBudgetExits109AtOnce()
    {
        StubHandler stub = Sequence(Limited(TimeSpan.FromSeconds(121)), Value("never"));
        RecordingTimeProvider clock = new();

        CliRun run = await Run(stub, clock);

        Assert.Equal(109, run.ExitCode);
        Assert.Single(stub.Requests);
        Assert.Empty(clock.Delays);
        Assert.Contains("a wait of 121 seconds, past the 120 left", run.Stderr, StringComparison.Ordinal);
    }

    /// <summary>
    /// The whole budget is one wait's worth: a 120-second wait is taken.
    /// </summary>
    [Fact]
    public async Task AWaitOfTheWholeBudgetIsTaken()
    {
        StubHandler stub = Sequence(Limited(TimeSpan.FromSeconds(120)), Value("v"));
        RecordingTimeProvider clock = new();

        CliRun run = await Run(stub, clock);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal([TimeSpan.FromSeconds(120)], clock.Delays);
    }

    public static TheoryData<string, Action<HttpResponseMessage>> UnusableRetryAfter()
    {
        return new()
        {
            { "missing", _ => { } },
            { "not a number", response => response.Headers.TryAddWithoutValidation("Retry-After", "soon") },
            { "fractional", response => response.Headers.TryAddWithoutValidation("Retry-After", "1.5") },
            { "negative", response => response.Headers.TryAddWithoutValidation("Retry-After", "-1") },
        };
    }

    [Theory]
    [MemberData(nameof(UnusableRetryAfter))]
    public async Task ARateLimitWithNoUsableWaitExits109AfterOneRequest(string name, Action<HttpResponseMessage> configure)
    {
        _ = name;
        StubHandler stub = Sequence(
            () => Response(HttpStatusCode.TooManyRequests, configure),
            Value("never"));
        RecordingTimeProvider clock = new();

        CliRun run = await Run(stub, clock);

        Assert.Equal(109, run.ExitCode);
        Assert.Single(stub.Requests);
        Assert.Empty(clock.Delays);
        Assert.Contains("named no wait in Retry-After", run.Stderr, StringComparison.Ordinal);
    }

    /// <summary>
    /// <c>Retry-After</c> as an HTTP date is a wait until that instant on the
    /// injected clock, and a date already past is a retry at once.
    /// </summary>
    [Theory]
    [InlineData(30, 30)]
    [InlineData(-30, 0)]
    public async Task ARetryAfterDateIsAWaitUntilThatInstant(int offsetSeconds, int expectedSeconds)
    {
        RecordingTimeProvider clock = new();
        DateTimeOffset at = clock.GetUtcNow().AddSeconds(offsetSeconds);
        StubHandler stub = Sequence(
            () => Response(
                HttpStatusCode.TooManyRequests,
                response => response.Headers.RetryAfter = new RetryConditionHeaderValue(at)),
            Value("v"));

        CliRun run = await Run(stub, clock);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(2, stub.Requests.Count);
        Assert.Equal(
            expectedSeconds == 0 ? [] : [TimeSpan.FromSeconds(expectedSeconds)],
            clock.Delays);
    }

    [Fact]
    public async Task ADatePastTheBudgetExits109AtOnce()
    {
        RecordingTimeProvider clock = new();
        DateTimeOffset at = clock.GetUtcNow().AddSeconds(200);
        StubHandler stub = Sequence(
            () => Response(
                HttpStatusCode.TooManyRequests,
                response => response.Headers.RetryAfter = new RetryConditionHeaderValue(at)),
            Value("never"));

        CliRun run = await Run(stub, clock);

        Assert.Equal(109, run.ExitCode);
        Assert.Single(stub.Requests);
        Assert.Empty(clock.Delays);
    }

    /// <summary>
    /// The server asks for 60 seconds. One invocation's requests share the
    /// 120-second budget: the first request spends 60, the second spends the
    /// other 60, and its next 429 ends the run without a third wait.
    /// </summary>
    [Fact]
    public async Task RequestsInOneInvocationShareTheBudget()
    {
        RecordingTimeProvider clock = new();
        RateLimitBudget budget = new(clock);
        StubHandler stub = Sequence(
            Limited(TimeSpan.FromSeconds(60)),
            Value("first"),
            Limited(TimeSpan.FromSeconds(60)),
            Limited(TimeSpan.FromSeconds(60)),
            Value("never"));
        Uri first = RestRequest.FieldUri(new Uri(CliHarness.Origin), CliHarness.EntryId, "One");
        Uri second = RestRequest.FieldUri(new Uri(CliHarness.Origin), CliHarness.EntryId, "Two");
        using CliInterrupt interrupt = new();
        string key = CliHarness.IssuedKey();

        byte[] body = await RestRequest.SendAsync(stub, first, key, interrupt, CliTransport.Timeout, budget, null);
        CliFailure failure = await Assert.ThrowsAsync<CliFailure>(
            () => RestRequest.SendAsync(stub, second, key, interrupt, CliTransport.Timeout, budget, null));

        Assert.Equal(Json.Field("first"), System.Text.Encoding.UTF8.GetString(body));
        Assert.Equal(CliExitCode.RateLimited, failure.Code);
        Assert.Contains("past the 0 left", failure.Message, StringComparison.Ordinal);
        Assert.Equal(4, stub.Requests.Count);
        Assert.Equal([TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60)], clock.Delays);
        Assert.Equal(TimeSpan.FromSeconds(120), budget.Requested);
    }

    /// <summary>
    /// Nothing but 429 is retried: each of these is answered once, and the
    /// run ends with that answer's own code, with a <c>Retry-After</c>
    /// present that a retrying client might be tempted by.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.BadRequest, 111)]
    [InlineData(HttpStatusCode.Unauthorized, 104)]
    [InlineData(HttpStatusCode.Forbidden, 105)]
    [InlineData(HttpStatusCode.NotFound, 106)]
    [InlineData(HttpStatusCode.Conflict, 108)]
    [InlineData(HttpStatusCode.PreconditionFailed, 118)]
    [InlineData(HttpStatusCode.PreconditionRequired, 108)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 110)]
    public async Task OtherRefusalsAreAttemptedExactlyOnce(HttpStatusCode status, int expected)
    {
        StubHandler stub = Sequence(
            () => Response(status, response => response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(1))),
            Value("never"));
        RecordingTimeProvider clock = new();

        CliRun run = await Run(stub, clock);

        Assert.Equal(expected, run.ExitCode);
        Assert.Single(stub.Requests);
        Assert.Empty(clock.Delays);
    }

    /// <summary>
    /// Each attempt has its own deadline, and a 429's wait is not spent from
    /// it. On the real clock, a three-second wait inside a two-second
    /// deadline still ends in the value, though the second answer takes
    /// 200 ms and gives up when its deadline does: had the deadline covered
    /// the whole request, or been charged with the wait, the second attempt
    /// would have nothing left and exit 102. The margins are wide so a busy
    /// runner's timers cannot decide it.
    /// </summary>
    [Fact]
    public async Task TheWaitIsNotSpentFromTheAttemptDeadline()
    {
        int answered = 0;
        StubHandler stub = new(async (_, cancellationToken) =>
        {
            if (Interlocked.Increment(ref answered) == 1)
            {
                return Limited(TimeSpan.FromSeconds(3))();
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
            return Value("in time")();
        });

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(CliHarness.IssuedKey()),
            _ => stub,
            TimeSpan.FromSeconds(2),
            null,
            null,
            TimeProvider.System,
            CliHarness.Get());

        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Equal("in time"u8.ToArray(), run.Stdout);
        Assert.Equal(2, stub.Requests.Count);
    }

    [Fact]
    public async Task ARefusedConnectionIsAttemptedExactlyOnce()
    {
        int attempts = 0;
        StubHandler stub = new((_, _) =>
        {
            attempts++;
            throw new HttpRequestException(HttpRequestError.ConnectionError);
        });
        RecordingTimeProvider clock = new();

        CliRun run = await Run(stub, clock);

        Assert.Equal(102, run.ExitCode);
        Assert.Equal(1, attempts);
        Assert.Empty(clock.Delays);
    }

    /// <summary>
    /// An interrupt while the CLI waits out a 429 ends the run with 115 and
    /// sends nothing more.
    /// </summary>
    [Fact]
    public async Task AnInterruptDuringTheWaitExits115WithNoFurtherRequest()
    {
        StubHandler stub = Sequence(Limited(TimeSpan.FromSeconds(60)), Value("never"));
        RecordingTimeProvider clock = new() { Hold = true };
        using CliInterrupt interrupt = new();

        Task<CliRun> running = CliHarness.RunAsync(
            CliHarness.Environment(CliHarness.IssuedKey()),
            _ => stub,
            null,
            interrupt,
            null,
            clock,
            CliHarness.Get());
        await clock.FirstDelay.WaitAsync(TimeSpan.FromSeconds(20));
        interrupt.Raise();
        CliRun run = await running.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(115, run.ExitCode);
        Assert.Single(stub.Requests);
        Assert.Equal([TimeSpan.FromSeconds(60)], clock.Delays);
    }

    private static Task<CliRun> Run(StubHandler stub, RecordingTimeProvider clock)
    {
        return CliHarness.RunAsync(
            CliHarness.Environment(CliHarness.IssuedKey()),
            _ => stub,
            null,
            null,
            null,
            clock,
            CliHarness.Get());
    }

    private static StubHandler Sequence(params Func<HttpResponseMessage>[] responses)
    {
        int next = 0;
        return new StubHandler((_, _) => Task.FromResult(responses[next++]()));
    }

    private static Func<HttpResponseMessage> Limited(TimeSpan retryAfter)
    {
        return () => Response(
            HttpStatusCode.TooManyRequests,
            response => response.Headers.RetryAfter = new RetryConditionHeaderValue(retryAfter));
    }

    private static Func<HttpResponseMessage> Value(string value)
    {
        return () => Response(HttpStatusCode.OK, _ => { }, Json.Field(value));
    }

    private static HttpResponseMessage Response(
        HttpStatusCode status,
        Action<HttpResponseMessage> configure,
        string? body = null)
    {
        HttpResponseMessage response = new(status);
        if (body is not null)
        {
            response.Content = StubHandler.AsJson(new StringContent(body));
        }

        configure(response);
        return response;
    }
}
