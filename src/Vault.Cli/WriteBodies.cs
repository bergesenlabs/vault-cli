using System.Text.Json.Serialization;

namespace Vault.Cli;

/// <summary>
/// What <c>vault create --stdin</c> reads:
/// <c>{"fields":[{"name":"...","value":"...","sensitive":true}]}</c>.
/// </summary>
/// <remarks>
/// A member the shape does not declare is refused rather than read past, so a
/// misspelled <c>sensitive</c> cannot quietly store a value as standard, and
/// a member such as <c>existingFieldId</c> cannot be smuggled into a create.
/// Names are matched exactly, case included.
/// </remarks>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed class CreateInputBody
{
    [JsonPropertyName("fields")]
    public required IReadOnlyList<InputFieldBody> Fields { get; init; }
}

/// <summary>One field of <see cref="CreateInputBody"/>.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed class InputFieldBody
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("value")]
    public required string Value { get; init; }

    /// <summary>
    /// Left out, the server's default applies: the template's classification
    /// for a template field, and sensitive for any other.
    /// </summary>
    [JsonPropertyName("sensitive")]
    public bool? Sensitive { get; init; }
}

/// <summary>
/// One field as REST v1's create and update take it (Vault's
/// <c>EntryFieldRequest</c>).
/// </summary>
/// <remarks>
/// A <see langword="null"/> <see cref="Value"/> with an
/// <see cref="ExistingFieldId"/> asks the server to keep the value it already
/// stores for that field, which is how <c>vault set</c> and
/// <c>vault unset</c> keep every field they do not change without reading a
/// sensitive value or sending one back.
/// </remarks>
internal sealed class FieldRequestBody
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("value")]
    public required string? Value { get; init; }

    [JsonPropertyName("sensitive")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Sensitive { get; init; }

    [JsonPropertyName("existingFieldId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ExistingFieldId { get; init; }
}

/// <summary>
/// <c>POST /api/v1/entries</c> (Vault's <c>CreateEntryRequest</c>). The
/// generation members are written only when <c>--generate</c> and its
/// constraints were given, because a constraint sent without the flag is
/// refused by the server.
/// </summary>
internal sealed class CreateRequestBody
{
    [JsonPropertyName("vaultId")]
    public required Guid VaultId { get; init; }

    [JsonPropertyName("collectionId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? CollectionId { get; init; }

    [JsonPropertyName("template")]
    public required string Template { get; init; }

    [JsonPropertyName("fields")]
    public required IReadOnlyList<FieldRequestBody> Fields { get; init; }

    [JsonPropertyName("generateSecret")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? GenerateSecret { get; init; }

    [JsonPropertyName("style")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Style { get; init; }

    [JsonPropertyName("length")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Length { get; init; }

    [JsonPropertyName("wordCount")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? WordCount { get; init; }

    [JsonPropertyName("characterSets")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? CharacterSets { get; init; }

    [JsonPropertyName("avoidAmbiguous")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AvoidAmbiguous { get; init; }
}

/// <summary>
/// <c>PUT /api/v1/entries/{id}</c> (Vault's <c>UpdateEntryRequest</c>). It
/// never carries <c>collectionId</c> or <c>moveToVaultRoot</c>, so a write
/// from the CLI never moves an entry.
/// </summary>
internal sealed class UpdateRequestBody
{
    [JsonPropertyName("template")]
    public required string Template { get; init; }

    [JsonPropertyName("fields")]
    public required IReadOnlyList<FieldRequestBody> Fields { get; init; }
}

/// <summary>
/// What a create or an update answers: the entry's id and its new version.
/// A generating create's <c>generatedValue</c> is not declared, so it is read
/// past and never becomes a string the CLI holds.
/// </summary>
internal sealed class EntryWrittenBody : IDiscoveryBody
{
    [JsonPropertyName("id")]
    public required Guid Id { get; init; }

    [JsonPropertyName("version")]
    public required long Version { get; init; }

    public bool IsComplete()
    {
        return true;
    }
}

/// <summary>
/// The part of a redacted <c>GET /api/v1/entries/{id}</c> a write is built
/// from: the template, the version to send back in <c>If-Match</c>, and each
/// field's id, name, and classification. No field's value is declared, so
/// none is kept, a standard one included.
/// </summary>
internal sealed class EntryRevisionBody : IDiscoveryBody
{
    [JsonPropertyName("id")]
    public required Guid Id { get; init; }

    [JsonPropertyName("template")]
    public required string Template { get; init; }

    [JsonPropertyName("version")]
    public required long Version { get; init; }

    [JsonPropertyName("fields")]
    public required IReadOnlyList<RevisionFieldBody> Fields { get; init; }

    public bool IsComplete()
    {
        return Fields.All(field => field is not null);
    }
}

internal sealed class RevisionFieldBody
{
    [JsonPropertyName("id")]
    public required Guid Id { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("sensitive")]
    public required bool Sensitive { get; init; }
}
