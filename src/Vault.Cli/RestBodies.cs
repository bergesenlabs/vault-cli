using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Vault.Cli;

/// <summary>
/// <c>GET /api/v1/entries/{id}/fields/{name}</c> answers <c>{"value": "..."}</c>.
/// </summary>
internal sealed class FieldValueBody
{
    [JsonPropertyName("value")]
    public string? Value { get; init; }
}

/// <summary>
/// <c>GET /api/v1/entries/{id}/totp</c> answers the code with its expiry and
/// period. The CLI prints the code only.
/// </summary>
internal sealed class TotpCodeBody
{
    [JsonPropertyName("code")]
    public string? Code { get; init; }
}

/// <summary>
/// The three members of an RFC 7807 problem document the CLI reports. Any
/// other member, an extension included, is read past and never repeated.
/// </summary>
internal sealed class ProblemBody
{
    [JsonPropertyName("type")]
    public string? Type { get; init; }

    [JsonPropertyName("title")]
    public string? Title { get; init; }

    [JsonPropertyName("detail")]
    public string? Detail { get; init; }
}

/// <summary>
/// Source-generated, because the CLI is AOT compatible and reflection-based
/// serialization is a build error there. A duplicated member is refused
/// rather than resolved to whichever copy came last, so a body that says two
/// things is not read as either.
/// </summary>
[JsonSourceGenerationOptions(AllowDuplicateProperties = false)]
[JsonSerializable(typeof(FieldValueBody))]
[JsonSerializable(typeof(TotpCodeBody))]
[JsonSerializable(typeof(ProblemBody))]
internal sealed partial class CliJsonContext : JsonSerializerContext;

/// <summary>
/// Reads a successful response's body into the one string the command prints.
/// </summary>
internal static class RestBodies
{
    private const string Unparsable = "the server's response could not be read as Vault's";

    /// <summary>
    /// The field's value. A field that exists but holds nothing is reported
    /// as absent, 106, because printing an empty string with exit 0 is the
    /// one outcome a script capturing the value cannot tell from success.
    /// </summary>
    public static string FieldValue(byte[] body)
    {
        string? value = Read(body, CliJsonContext.Default.FieldValueBody)?.Value;
        return value switch
        {
            null => throw new CliFailure(CliExitCode.ServerOrProtocol, Unparsable),
            "" => throw new CliFailure(
                CliExitCode.Absent,
                "the field exists but holds no value, so there is nothing to print"),
            _ => value,
        };
    }

    public static string TotpCode(byte[] body)
    {
        string? code = Read(body, CliJsonContext.Default.TotpCodeBody)?.Code;
        return string.IsNullOrEmpty(code)
            ? throw new CliFailure(CliExitCode.ServerOrProtocol, Unparsable)
            : code;
    }

    private static T? Read<T>(byte[] body, JsonTypeInfo<T> type)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize(body, type);
        }
        catch (JsonException)
        {
            throw new CliFailure(CliExitCode.ServerOrProtocol, Unparsable);
        }
    }
}
