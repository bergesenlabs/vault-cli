using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Vault.Cli;

/// <summary>
/// Turns a refused response into the one line written to stderr.
/// </summary>
/// <remarks>
/// <para>
/// The line names the condition and the status, then the problem document's
/// <c>title</c>, <c>detail</c>, and <c>type</c> when the body is one, and the
/// <c>maximumLimit</c> extension of an oversized limit's refusal when it is a
/// whole number, so a script can correct its limit without parsing the
/// sentence. Nothing else in the body is repeated: no other extension member,
/// no other text, and no header. REST v1 composes its problem text never to repeat a submitted value
/// (<c>docs/rest-api-v1.md</c>, "Errors"), and the CLI adds nothing the
/// server withheld.
/// </para>
/// <para>
/// The three members are server text arriving on a terminal or a CI log, so
/// control and formatting characters are replaced and each member is capped.
/// A line break or an escape sequence in a title cannot break the one-line
/// diagnostic or drive the terminal. The bearer token is removed from them
/// first, so even a server that echoed it back could not put it in a log
/// through the CLI.
/// </para>
/// </remarks>
internal static class ProblemReport
{
    public const string ProblemMediaType = "application/problem+json";

    /// <summary>
    /// The one message every 401 gets. The server answers an unknown, revoked,
    /// expired, and emptied-grant key identically, with no body, and the CLI
    /// reads none, so every 401 is reported byte for byte the same.
    /// </summary>
    public const string Unauthorized =
        "the server did not accept the agent key (HTTP 401)";

    private const int MaximumMemberLength = 200;

    private const char Replacement = '?';

    private const string Redacted = "[redacted]";

    /// <param name="redact">
    /// Field names the caller gave a write, which REST v1 quotes when it
    /// refuses one, as <c>The field "&lt;name&gt;" is missing or not
    /// valid.</c> (Vault's <c>AgentProblem</c>). Each is replaced where it
    /// appears in double quotes, the way the server quotes it, and only
    /// there, so a name that is also an ordinary word, or a single letter,
    /// leaves the rest of the line readable. Names are replaced before the
    /// length cap, so a long one is matched whole. A field name typed or
    /// piped by mistake may be a secret.
    /// </param>
    /// <param name="request">
    /// What the refused request was, which words a 412: only a write that
    /// sent <c>If-Match</c> can say the entry changed after it was read, and
    /// only a write can say the write was refused. A 412 is mapped by its
    /// status alone, so a read or a create answered with one is reported
    /// without either claim.
    /// </param>
    public static string Describe(
        int status,
        CliExitCode code,
        ProblemBody? problem,
        string token,
        IReadOnlyList<string>? redact = null,
        RefusedRequest request = RefusedRequest.Read)
    {
        (string Find, string Replace)[] secrets =
        [
            (token, Redacted),
            .. (redact ?? [])
                .SelectMany(text => new[] { text, text.Trim() })
                .Where(text => !string.IsNullOrWhiteSpace(text))
                .Distinct(StringComparer.Ordinal)
                .OrderByDescending(text => text.Length)
                .Select(text => ($"\"{text}\"", $"\"{Redacted}\"")),
        ];
        string condition = code switch
        {
            CliExitCode.Forbidden => "the agent key does not hold the permission this needs",
            CliExitCode.Absent => "not found, or outside what the agent key can reach",
            CliExitCode.Conflict => "the server reported a conflict or an unmet precondition",
            CliExitCode.VersionConflict => request switch
            {
                RefusedRequest.ConditionalWrite => "the entry changed after it was read, so the write was refused",
                RefusedRequest.Write => "the server reported an unmet precondition, so the write was refused",
                _ => "the server reported an unmet precondition",
            },
            CliExitCode.RateLimited => "rate limited; try again later",
            CliExitCode.RequestRefused => "the server refused the request",
            _ => "the server failed or answered in a way vault does not expect",
        };

        StringBuilder line = new(condition);
        line.Append(CultureInfo.InvariantCulture, $" (HTTP {status})");
        string? title = Clean(problem?.Title, secrets);
        string? detail = Clean(problem?.Detail, secrets);
        string? type = Clean(problem?.Type, secrets);
        if (title is not null)
        {
            line.Append(": ").Append(title);
        }

        if (detail is not null)
        {
            line.Append(": ").Append(detail);
        }

        if (type is not null)
        {
            line.Append(" (").Append(type).Append(')');
        }

        if (problem?.MaximumLimit is { ValueKind: JsonValueKind.Number } maximum
            && maximum.TryGetInt32(out int maximumLimit))
        {
            line.Append(CultureInfo.InvariantCulture, $"; the most this endpoint returns is {maximumLimit} (maximumLimit)");
        }

        return line.ToString();
    }

    /// <summary>
    /// Whether a refusal's body is worth reading at all. Anything but a
    /// problem document is reported by its status alone, so its body is not
    /// read, and a proxy's error page cannot hold the CLI for the budget.
    /// </summary>
    public static bool IsProblem(MediaTypeHeaderValue? contentType)
    {
        return string.Equals(contentType?.MediaType, ProblemMediaType, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The problem document in <paramref name="body"/>, or <see langword="null"/>
    /// when it is not one: a body that is not a JSON object, or members that
    /// are not strings. The caller has already checked the media type.
    /// </summary>
    public static ProblemBody? Parse(byte[] body)
    {
        try
        {
            return JsonSerializer.Deserialize(body, CliJsonContext.Default.ProblemBody);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Clean(string? text, (string Find, string Replace)[] secrets)
    {
        if (text is null)
        {
            return null;
        }

        foreach ((string find, string replace) in secrets)
        {
            text = text.Replace(find, replace, StringComparison.Ordinal);
        }

        StringBuilder cleaned = new(Math.Min(text.Length, MaximumMemberLength));
        foreach (char character in text)
        {
            if (cleaned.Length == MaximumMemberLength)
            {
                break;
            }

            cleaned.Append(IsSafe(character) ? character : Replacement);
        }

        if (cleaned.Length > 0 && char.IsHighSurrogate(cleaned[^1]))
        {
            cleaned.Length--;
        }

        string result = cleaned.ToString().Trim();
        return result.Length == 0 ? null : result;
    }

    /// <summary>
    /// Whether <paramref name="character"/> can reach a terminal as itself:
    /// not a control, formatting, separator, private-use, or unassigned one.
    /// </summary>
    public static bool IsSafe(char character)
    {
        return CharUnicodeInfo.GetUnicodeCategory(character) switch
        {
            UnicodeCategory.Control
                or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator
                or UnicodeCategory.PrivateUse
                or UnicodeCategory.OtherNotAssigned => false,
            _ => true,
        };
    }
}

/// <summary>
/// The kind of request a refusal answered, as far as its wording needs it.
/// </summary>
internal enum RefusedRequest
{
    /// <summary>A <c>GET</c>.</summary>
    Read,

    /// <summary>A write that sent no <c>If-Match</c>: a create.</summary>
    Write,

    /// <summary>A write that sent <c>If-Match</c>: an update or a delete.</summary>
    ConditionalWrite,
}
