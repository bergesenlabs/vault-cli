using System.Globalization;
using System.Net.Http.Headers;

namespace Vault.Cli;

/// <summary>
/// How long one invocation may wait on 429s, shared by every request it
/// makes: at most <see cref="AttemptsPerRequest"/> attempts at any one
/// request, and at most <see cref="TotalWait"/> of waiting in all.
/// </summary>
/// <remarks>
/// <para>
/// The server asks for <c>Retry-After: 60</c> on an agent key's rate limit,
/// so the budget allows two waits. A wait is only ever the one the server
/// asked for, as delta-seconds or as an HTTP date. One that is missing,
/// unparsable, or longer than what is left of the budget ends the run with
/// 109 at once rather than waiting part of it, because a request sent before
/// the server's window reopens would only be refused again.
/// </para>
/// <para>
/// Only a 429 is retried by the CLI. Every other refusal is an answer
/// waiting cannot change, and the CLI does not retry a transport failure.
/// The handler underneath does resend a request on a new connection when one
/// closes before any byte of a response, a few times within one attempt and
/// its deadline, so the server may see a request more than once without
/// having answered it; that is the handler's, not an attempt. Waiting goes through
/// the injected <see cref="TimeProvider"/>, and an interrupt during a wait
/// ends the run with 115 before any further request.
/// </para>
/// </remarks>
internal sealed class RateLimitBudget(TimeProvider time)
{
    public const int AttemptsPerRequest = 3;

    public static readonly TimeSpan TotalWait = TimeSpan.FromSeconds(120);

    private TimeSpan requested = TimeSpan.Zero;

    /// <summary>The waiting this invocation has asked for so far.</summary>
    public TimeSpan Requested => requested;

    /// <summary>
    /// Whether attempt <paramref name="attempt"/>, just answered 429, may be
    /// followed by another, and after how long. When it may not,
    /// <paramref name="reason"/> says why, in fixed text and numbers.
    /// </summary>
    public bool TryAdmit(
        int attempt,
        RetryConditionHeaderValue? retryAfter,
        out TimeSpan delay,
        out string reason)
    {
        delay = TimeSpan.Zero;
        if (attempt >= AttemptsPerRequest)
        {
            reason = $"gave up after {AttemptsPerRequest} attempts";
            return false;
        }

        TimeSpan? asked = retryAfter switch
        {
            { Delta: TimeSpan delta } => delta,
            { Date: DateTimeOffset date } => date > time.GetUtcNow() ? date - time.GetUtcNow() : TimeSpan.Zero,
            _ => null,
        };
        if (asked is not TimeSpan wait)
        {
            reason = "the server named no wait in Retry-After, so vault did not retry";
            return false;
        }

        TimeSpan remaining = TotalWait - requested;
        if (wait > remaining)
        {
            reason = string.Create(
                CultureInfo.InvariantCulture,
                $"the server asked for a wait of {Math.Ceiling(wait.TotalSeconds):0} seconds, past the"
                    + $" {remaining.TotalSeconds:0} left of the {TotalWait.TotalSeconds:0} seconds one run may wait");
            return false;
        }

        requested += wait;
        delay = wait;
        reason = string.Empty;
        return true;
    }

    public Task WaitAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return delay <= TimeSpan.Zero
            ? Task.CompletedTask
            : Task.Delay(delay, time, cancellationToken);
    }
}
