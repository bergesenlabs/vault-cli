using System.Globalization;
using System.Text;

namespace Vault.Cli;

/// <summary>
/// A vault and, optionally, a collection, each resolved to its identifier.
/// </summary>
internal readonly record struct ResolvedContainers(Guid? VaultId, Guid? CollectionId);

/// <summary>
/// Turns names into identifiers: a vault or collection named on the command
/// line, and an entry named by a reference's name form
/// (<c>docs/cli.md</c>, "Name references").
/// </summary>
/// <remarks>
/// <para>
/// Every comparison that decides a match is ordinal equality, and a match
/// must be the only one. No match is absent, 106, more than one is ambiguous,
/// 107, and there is never a substring, prefix, or case-folded fallback once
/// the exact comparison finds nothing. A diagnostic names how many candidates
/// there were and nothing about them, and never repeats the name it was
/// given, because a name typed by mistake may be a secret.
/// </para>
/// <para>
/// Nothing is cached between runs, so every run resolves afresh against what
/// the key can reach at that moment. No request made here carries
/// <c>reveal</c>, and the only part of a redacted entry that is used is its
/// title.
/// </para>
/// </remarks>
internal static class NameResolution
{
    /// <summary>
    /// The most a search returns in one call (Vault's
    /// <c>EntrySearchService.MaximumResultLimit</c>). Resolution asks for all
    /// of it, so a truncated answer is as unlikely as the server allows.
    /// </summary>
    public const int MaximumSearchLimit = 100;

    /// <summary>
    /// The longest query search accepts once trimmed (Vault's
    /// <c>EntrySearchSummary.MaximumQueryLength</c>). The server answers a
    /// longer one with an empty result rather than a refusal, and that would
    /// read as "absent", so the CLI refuses it before sending anything.
    /// </summary>
    public const int MaximumQueryLength = 200;

    /// <summary>
    /// The field every template has, which holds the entry's title
    /// (Vault's <c>EntryTemplateSchema.TitleFieldName</c>). It is always a
    /// standard field, so a redacted read carries its value.
    /// </summary>
    public const string TitleFieldName = "Title";

    /// <summary>
    /// The query, when search can answer it faithfully, or why not: empty, or
    /// longer than search accepts.
    /// </summary>
    public static string? QueryProblem(string query)
    {
        ArgumentNullException.ThrowIfNull(query);
        int length = query.Trim().Length;
        return length switch
        {
            0 => "the query is empty",
            > MaximumQueryLength =>
                $"the query is longer than the {MaximumQueryLength} characters search accepts, and the server"
                    + " would answer it with an empty result rather than a refusal",
            _ => null,
        };
    }

    /// <summary>
    /// Resolves the <c>--vault</c> and <c>--collection</c> of a listing. Each
    /// may be an identifier, taken as one without a request, or a name, which
    /// is looked up in <c>GET /api/v1/vaults</c>; the listing is read at most
    /// once. A collection name is looked for in the resolved vault, or in
    /// every vault the key can see when none was given.
    /// </summary>
    public static async Task<ResolvedContainers> ResolveContainersAsync(
        RestSession session,
        string? vault,
        string? collection)
    {
        ArgumentNullException.ThrowIfNull(session);
        Guid? vaultId = AsId(vault);
        Guid? collectionId = AsId(collection);
        bool needsListing = (vault is not null && vaultId is null) || (collection is not null && collectionId is null);
        if (!needsListing)
        {
            return new ResolvedContainers(vaultId, collectionId);
        }

        VaultListBody listing = await ReadVaultsAsync(session);
        vaultId ??= vault is null ? null : MatchVault(listing, vault);
        collectionId ??= collection is null ? null : MatchCollection(listing, vaultId, collection);
        return new ResolvedContainers(vaultId, collectionId);
    }

    /// <summary>
    /// Resolves where <c>vault create</c> puts its entry: the vault it needs,
    /// and the collection when one was given. With <c>--vault</c> this is
    /// <see cref="ResolveContainersAsync"/>. With only <c>--collection</c>,
    /// the vault is the one that holds that collection, found in
    /// <c>GET /api/v1/vaults</c> by the collection's id, or by its name across
    /// every vault the key can see, which must match exactly one.
    /// </summary>
    public static async Task<(Guid VaultId, Guid? CollectionId)> ResolveCreateTargetAsync(
        RestSession session,
        string? vault,
        string? collection)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (vault is not null)
        {
            ResolvedContainers containers = await ResolveContainersAsync(session, vault, collection);
            return (containers.VaultId!.Value, containers.CollectionId);
        }

        ArgumentNullException.ThrowIfNull(collection);
        VaultListBody listing = await ReadVaultsAsync(session);
        Guid? id = AsId(collection);
        CollectionBody[] matches =
        [
            .. listing.Items
                .SelectMany(item => item.Collections)
                .Where(item => id is Guid wanted
                    ? item.Id == wanted
                    : string.Equals(item.Name, collection, StringComparison.Ordinal)),
        ];
        Guid collectionId = Single([.. matches.Select(item => item.Id)], "collection", "collections");
        return (matches[0].VaultId, collectionId);
    }

    /// <summary>
    /// Resolves a name reference to the one entry it names, or throws the
    /// failure that stops the run before any value is read.
    /// </summary>
    /// <remarks>
    /// <list type="number">
    /// <item>The vault, and the collection when there is one, are resolved
    /// by name, always: in a reference they are names even when they look like
    /// identifiers.</item>
    /// <item>The title is searched for in that place, at the endpoint
    /// maximum. A truncated search fails the run, 112, whatever it found,
    /// because the entry it would have missed could be the one named.</item>
    /// <item>A hit is a candidate when it sits exactly where the reference
    /// says, in the collection or at the top of the vault, and its title
    /// equals the reference's after the normalization search applies, NFKC
    /// and invariant lowercase. Search matches any standard field, not only
    /// the title, which is why the title is compared at all.</item>
    /// <item>Each candidate's stored title is read from a redacted entry
    /// read, which discloses nothing and is not recorded, and only an entry
    /// whose stored title equals the reference's ordinally remains.</item>
    /// </list>
    /// </remarks>
    public static async Task<Guid> ResolveEntryAsync(RestSession session, EntryReference reference)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(reference);
        string title = reference.Title!;
        VaultListBody listing = await ReadVaultsAsync(session);
        Guid vaultId = MatchVault(listing, reference.Vault!);
        Guid? collectionId = reference.Collection is null
            ? null
            : MatchCollection(listing, vaultId, reference.Collection);

        BoundedBody<EntryHitBody> search = RestBodies.Parse(
            await session.GetAsync(RestRequest.SearchUri(
                session.Origin,
                title,
                vaultId,
                collectionId,
                MaximumSearchLimit)),
            CliJsonContext.Default.BoundedBodyEntryHitBody);
        if (search.Truncated)
        {
            throw new CliFailure(
                CliExitCode.Incomplete,
                $"the search for the title was cut off at the limit of {search.Limit}, so the reference cannot be"
                    + " resolved with certainty; qualify it with a collection, or use the id form");
        }

        string normalized = Normalize(title);
        Guid[] candidates =
        [
            .. search.Items
                .Where(hit => hit.VaultId == vaultId
                    && hit.CollectionId == collectionId
                    && string.Equals(Normalize(hit.Title), normalized, StringComparison.Ordinal))
                .Select(hit => hit.Id)
                .Distinct(),
        ];

        List<Guid> matches = [];
        foreach (Guid candidate in candidates)
        {
            if (string.Equals(await StoredTitleAsync(session, candidate), title, StringComparison.Ordinal))
            {
                matches.Add(candidate);
            }
        }

        return matches.Count switch
        {
            1 => matches[0],
            0 => throw new CliFailure(
                CliExitCode.Absent,
                "no entry the agent key can reach has that title in that place"),
            _ => throw new CliFailure(
                CliExitCode.Ambiguous,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{matches.Count} entries the agent key can reach have that title in that place; use the id form")),
        };
    }

    /// <summary>
    /// The normalization search applies to a summary and to a query (Vault's
    /// <c>EntrySearchSummary.Normalize</c>), so a hit's title and a
    /// reference's title are compared in the same form.
    /// </summary>
    public static string Normalize(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
    }

    private static async Task<VaultListBody> ReadVaultsAsync(RestSession session)
    {
        return RestBodies.Parse(
            await session.GetAsync(RestRequest.VaultsUri(session.Origin)),
            CliJsonContext.Default.VaultListBody);
    }

    private static async Task<string> StoredTitleAsync(RestSession session, Guid entryId)
    {
        EntryDetailBody entry = RestBodies.Parse(
            await session.GetAsync(RestRequest.EntryUri(session.Origin, entryId)),
            CliJsonContext.Default.EntryDetailBody);
        EntryFieldBody[] titles =
        [
            .. entry.Fields.Where(field => string.Equals(field.Name, TitleFieldName, StringComparison.Ordinal)),
        ];
        return titles is [{ Value: string value }]
            ? value
            : throw new CliFailure(
                CliExitCode.ServerOrProtocol,
                "the server's entry has no readable title, which every Vault entry has");
    }

    private static Guid? AsId(string? text)
    {
        return text is not null && Guid.TryParseExact(text, "D", out Guid id) ? id : null;
    }

    private static Guid MatchVault(VaultListBody listing, string name)
    {
        Guid[] matches =
        [
            .. listing.Items
                .Where(vault => string.Equals(vault.Name, name, StringComparison.Ordinal))
                .Select(vault => vault.Id),
        ];
        return Single(matches, "vault", "vaults");
    }

    private static Guid MatchCollection(VaultListBody listing, Guid? vaultId, string name)
    {
        Guid[] matches =
        [
            .. listing.Items
                .Where(vault => vaultId is null || vault.Id == vaultId)
                .SelectMany(vault => vault.Collections)
                .Where(collection => string.Equals(collection.Name, name, StringComparison.Ordinal))
                .Select(collection => collection.Id),
        ];
        return Single(matches, "collection", "collections");
    }

    private static Guid Single(Guid[] matches, string noun, string plural)
    {
        return matches.Length switch
        {
            1 => matches[0],
            0 => throw new CliFailure(
                CliExitCode.Absent,
                $"no {noun} the agent key can see has that name"),
            _ => throw new CliFailure(
                CliExitCode.Ambiguous,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{matches.Length} {plural} the agent key can see have that name")),
        };
    }
}
