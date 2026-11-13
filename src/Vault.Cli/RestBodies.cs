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

    /// <summary>
    /// The extension a <c>limit-too-large</c> refusal carries. It is read as
    /// whatever JSON arrived, so a member of another type costs only this
    /// number and not the rest of the problem, and it is reported only when it
    /// is a whole number.
    /// </summary>
    [JsonPropertyName("maximumLimit")]
    public JsonElement? MaximumLimit { get; init; }
}

/// <summary>
/// Source-generated, because the CLI is AOT compatible and reflection-based
/// serialization is a build error there. A duplicated member is refused
/// rather than resolved to whichever copy came last, so a body that says two
/// things is not read as either.
/// </summary>
/// <remarks>
/// Nullable annotations are respected, so a discovery member the contract
/// never leaves null, such as a title, that arrives null is a response the
/// CLI cannot parse, 110, rather than a hole in the output. The discovery
/// shapes are also what the CLI writes, so its JSON carries exactly the
/// members declared in <c>DiscoveryBodies.cs</c>, whatever else the server
/// adds.
/// </remarks>
[JsonSourceGenerationOptions(AllowDuplicateProperties = false, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(FieldValueBody))]
[JsonSerializable(typeof(TotpCodeBody))]
[JsonSerializable(typeof(ProblemBody))]
[JsonSerializable(typeof(VaultListBody))]
[JsonSerializable(typeof(BoundedBody<EntrySummaryBody>))]
[JsonSerializable(typeof(BoundedBody<EntryHitBody>))]
[JsonSerializable(typeof(EntryDetailBody))]
[JsonSerializable(typeof(CreateInputBody))]
[JsonSerializable(typeof(CreateRequestBody))]
[JsonSerializable(typeof(UpdateRequestBody))]
[JsonSerializable(typeof(EntryWrittenBody))]
[JsonSerializable(typeof(EntryRevisionBody))]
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

    /// <summary>
    /// A discovery body, or 110 when it is not one: malformed JSON, a member
    /// missing, or null where the contract always has a value.
    /// </summary>
    public static T Parse<T>(byte[] body, JsonTypeInfo<T> type)
        where T : class, IDiscoveryBody
    {
        T? parsed = Read(body, type);
        return parsed is not null && parsed.IsComplete()
            ? parsed
            : throw new CliFailure(CliExitCode.ServerOrProtocol, Unparsable);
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
