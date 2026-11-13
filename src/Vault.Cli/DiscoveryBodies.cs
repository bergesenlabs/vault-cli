using System.Text.Json.Serialization;

namespace Vault.Cli;

/// <summary>
/// A body the CLI reads for discovery or name resolution, which it checks is
/// whole before any of it is used.
/// </summary>
internal interface IDiscoveryBody
{
    /// <summary>
    /// Whether no list in the body holds a null item. A missing member, or a
    /// null where the contract always has a value, is already refused by the
    /// reader.
    /// </summary>
    bool IsComplete();
}

/// <summary>
/// <c>GET /api/v1/vaults</c>: every vault and collection the key may see.
/// This and the other discovery shapes in this file are also the JSON the CLI
/// writes for <c>vault vaults</c>, <c>vault list</c>, and <c>vault search</c>
/// (<c>docs/cli.md</c>, "Output").
/// </summary>
/// <remarks>
/// <para>
/// Every member is required, so a response missing one is refused, 110, and
/// the CLI's output never has a member the server did not send. A member the
/// server adds is read past and never written, so the output changes only
/// when these classes do. Times are kept as the text the server sent, so they
/// are written back exactly.
/// </para>
/// <para>
/// No count, total, or "has more" is declared, so none can be written: the
/// server's <c>truncated</c> is the one statement about completeness the
/// output makes.
/// </para>
/// </remarks>
internal sealed class VaultListBody : IDiscoveryBody
{
    [JsonPropertyName("items")]
    public required IReadOnlyList<VaultBody> Items { get; init; }

    public bool IsComplete()
    {
        return Items.All(vault => vault is not null && vault.Collections.All(collection => collection is not null));
    }
}

internal sealed class VaultBody
{
    [JsonPropertyName("id")]
    public required Guid Id { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("createdAtUtc")]
    public required string CreatedAtUtc { get; init; }

    [JsonPropertyName("updatedAtUtc")]
    public required string UpdatedAtUtc { get; init; }

    [JsonPropertyName("collections")]
    public required IReadOnlyList<CollectionBody> Collections { get; init; }
}

internal sealed class CollectionBody
{
    [JsonPropertyName("id")]
    public required Guid Id { get; init; }

    [JsonPropertyName("vaultId")]
    public required Guid VaultId { get; init; }

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("createdAtUtc")]
    public required string CreatedAtUtc { get; init; }

    [JsonPropertyName("updatedAtUtc")]
    public required string UpdatedAtUtc { get; init; }
}

/// <summary>
/// A bounded result: the items, the limit the server applied, and whether it
/// cut the result off there. Deliberately not a page (<c>docs/rest-api-v1.md</c>,
/// "Pagination").
/// </summary>
internal sealed class BoundedBody<T> : IDiscoveryBody
    where T : class
{
    [JsonPropertyName("items")]
    public required IReadOnlyList<T> Items { get; init; }

    [JsonPropertyName("limit")]
    public required int Limit { get; init; }

    [JsonPropertyName("truncated")]
    public required bool Truncated { get; init; }

    public bool IsComplete()
    {
        return Items.All(item => item is not null);
    }
}

/// <summary>One entry of <c>GET /api/v1/entries</c>, redacted.</summary>
internal sealed class EntrySummaryBody
{
    [JsonPropertyName("id")]
    public required Guid Id { get; init; }

    [JsonPropertyName("vaultId")]
    public required Guid VaultId { get; init; }

    [JsonPropertyName("collectionId")]
    public required Guid? CollectionId { get; init; }

    [JsonPropertyName("template")]
    public required string Template { get; init; }

    [JsonPropertyName("title")]
    public required string Title { get; init; }

    [JsonPropertyName("version")]
    public required long Version { get; init; }

    [JsonPropertyName("createdAtUtc")]
    public required string CreatedAtUtc { get; init; }

    [JsonPropertyName("updatedAtUtc")]
    public required string UpdatedAtUtc { get; init; }
}

/// <summary>
/// One hit of <c>GET /api/v1/entries/search</c>. Its title is the stored
/// one after NFKC normalization and lowercasing, because a hit is labelled
/// from the search summary (Vault's <c>docs/search.md</c>).
/// </summary>
internal sealed class EntryHitBody
{
    [JsonPropertyName("id")]
    public required Guid Id { get; init; }

    [JsonPropertyName("vaultId")]
    public required Guid VaultId { get; init; }

    [JsonPropertyName("collectionId")]
    public required Guid? CollectionId { get; init; }

    [JsonPropertyName("template")]
    public required string Template { get; init; }

    [JsonPropertyName("title")]
    public required string Title { get; init; }
}

/// <summary>
/// The part of a redacted <c>GET /api/v1/entries/{id}</c> that name
/// resolution reads: the fields' names and values, from which only the
/// <c>Title</c> field's value is ever used. A sensitive value arrives as null
/// in a redacted read, and nothing else in this body is printed or kept.
/// </summary>
internal sealed class EntryDetailBody : IDiscoveryBody
{
    [JsonPropertyName("fields")]
    public required IReadOnlyList<EntryFieldBody> Fields { get; init; }

    public bool IsComplete()
    {
        return Fields.All(field => field is not null);
    }
}

internal sealed class EntryFieldBody
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("value")]
    public string? Value { get; init; }
}
