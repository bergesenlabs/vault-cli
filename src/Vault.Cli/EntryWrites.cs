using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace Vault.Cli;

/// <summary>
/// <c>vault create</c>, <c>vault set</c>, <c>vault unset</c>, and
/// <c>vault delete</c> (ADR 0015, note of 2026-11-13, "Writes", and the note
/// that amends it).
/// </summary>
/// <remarks>
/// <para>
/// A value reaches a write only from stdin or from the server's generator,
/// and no write prints one: each prints the entry's id, and its new version
/// or that it was parked. A generated value is read past in the response and
/// never becomes a string here.
/// </para>
/// <para>
/// <c>set</c> and <c>unset</c> read the entry redacted, build the whole field
/// list REST v1's <c>PUT</c> replaces, and send it with <c>If-Match</c> naming
/// the version read. Every field they do not change is sent with its id, its
/// name and classification as read, and no value, which the server takes as
/// "keep what is stored". So no sensitive value is read to keep it and none
/// is sent back; the redacted read still needs the key's <c>read</c>.
/// <c>delete</c> reads the version the same way.
/// </para>
/// <para>
/// A <c>412</c> means the entry changed between that read and the write, and
/// nothing was written. The write is built again from a fresh read, at most
/// twice, and a third <c>412</c> is reported as 118.
/// </para>
/// </remarks>
internal static class EntryWrites
{
    /// <summary>One write and at most two more after a 412.</summary>
    public const int MaximumAttempts = 3;

    private const int Created = 201;

    private const int Updated = 200;

    private const int Parked = 204;

    private const string InputShape =
        "{\"fields\":[{\"name\":\"...\",\"value\":\"...\",\"sensitive\":true}]}";

    /// <summary>
    /// The fields <c>vault create --stdin</c> was given, as they will be sent.
    /// Anything but the documented shape is refused, 100, without repeating
    /// any of it, and so is a field named like the title, which
    /// <c>--title</c> alone gives. The bytes are cleared once read.
    /// </summary>
    public static IReadOnlyList<FieldRequestBody> ParseCreateInput(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        CreateInputBody? input;
        try
        {
            input = JsonSerializer.Deserialize(bytes, CliJsonContext.Default.CreateInputBody);
        }
        catch (JsonException)
        {
            input = null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }

        if (input is null
            || input.Fields.Any(field => field is null || !IsWellFormed(field.Name) || !IsWellFormed(field.Value)))
        {
            throw new CliFailure(
                CliExitCode.Usage,
                $"stdin is not the JSON vault create reads, {InputShape}, with each name and value a string"
                    + " of whole Unicode characters");
        }

        if (input.Fields.Any(field => SameName(field.Name, NameResolution.TitleFieldName)))
        {
            throw new CliFailure(
                CliExitCode.Usage,
                $"the title is given with {CliArguments.TitleOption}, not as a field on stdin");
        }

        return [.. input.Fields.Select(field => new FieldRequestBody
        {
            Name = field.Name,
            Value = field.Value,
            Sensitive = field.Sensitive,
        })];
    }

    public static async Task<string> CreateAsync(
        RestSession session,
        CreateOptions options,
        string? vault,
        string? collection,
        IReadOnlyList<FieldRequestBody> fields)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(options);
        (Guid vaultId, Guid? collectionId) = await NameResolution.ResolveCreateTargetAsync(
            session,
            vault,
            collection);
        CreateRequestBody request = new()
        {
            VaultId = vaultId,
            CollectionId = collectionId,
            Template = options.Template,
            Fields =
            [
                new FieldRequestBody { Name = NameResolution.TitleFieldName, Value = options.Title },
                .. fields,
            ],
            GenerateSecret = options.Generate ? true : null,
            Style = options.Style,
            Length = options.Length,
            WordCount = options.WordCount,
            CharacterSets = options.CharacterSets,
            AvoidAmbiguous = options.AvoidAmbiguous ? true : null,
        };

        byte[] answer = await SendAsync(session, new RestCall(
            HttpMethod.Post,
            RestRequest.CreateUri(session.Origin),
            Created,
            JsonSerializer.SerializeToUtf8Bytes(request, CliJsonContext.Default.CreateRequestBody),
            IdempotencyKey: Guid.NewGuid().ToString("D"),
            Redact: [.. fields.Select(field => field.Name)]));
        return Written(answer);
    }

    /// <summary>
    /// Adds the field the reference names, or changes its value when the
    /// entry has it, matched as the server matches a name: ignoring case and
    /// the whitespace around it. A changed field keeps its stored name, its
    /// id, and its classification unless <paramref name="sensitive"/> gives
    /// one; a new field is sensitive unless <c>--plain</c> said otherwise.
    /// </summary>
    public static Task<string> SetAsync(
        RestSession session,
        EntryReference reference,
        string value,
        bool? sensitive)
    {
        ArgumentNullException.ThrowIfNull(reference);
        string name = reference.Field!;
        return UpdateAsync(session, reference, [name], entry =>
        {
            RevisionFieldBody? target = Target(entry, name);
            List<FieldRequestBody> fields = [];
            foreach (RevisionFieldBody field in entry.Fields)
            {
                fields.Add(ReferenceEquals(field, target)
                    ? new FieldRequestBody
                    {
                        Name = field.Name,
                        Value = value,
                        Sensitive = sensitive ?? field.Sensitive,
                        ExistingFieldId = field.Id,
                    }
                    : Kept(field));
            }

            if (target is null)
            {
                fields.Add(new FieldRequestBody { Name = name, Value = value, Sensitive = sensitive ?? true });
            }

            return fields;
        });
    }

    /// <summary>
    /// Drops the field the reference names, matched as <see cref="SetAsync"/>
    /// matches it. An entry without that field is absent, 106, and nothing is
    /// written.
    /// </summary>
    public static Task<string> UnsetAsync(RestSession session, EntryReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        string name = reference.Field!;
        return UpdateAsync(session, reference, [name], entry =>
        {
            RevisionFieldBody target = Target(entry, name)
                ?? throw new CliFailure(
                    CliExitCode.Absent,
                    "the entry has no field with that name, so there is nothing to unset");
            return [.. entry.Fields.Where(field => !ReferenceEquals(field, target)).Select(Kept)];
        });
    }

    /// <summary>
    /// Parks the entry for the owner to decide on. REST v1's delete never
    /// destroys anything for an agent; the owner approves or refuses it in
    /// Vault.
    /// </summary>
    public static async Task<string> DeleteAsync(RestSession session, EntryReference reference)
    {
        ArgumentNullException.ThrowIfNull(session);
        Guid entryId = await ResolveAsync(session, reference);
        await WithRetryAsync(session, entryId, entry => SendAsync(session, new RestCall(
            HttpMethod.Delete,
            RestRequest.EntryUri(session.Origin, entryId),
            Parked,
            IfMatch: Version(entry))));
        return string.Create(CultureInfo.InvariantCulture, $"{{\"id\":\"{entryId:D}\",\"parked\":true}}\n");
    }

    /// <summary>
    /// Reads, builds, and sends an update. <paramref name="redact"/> is the
    /// field name the caller typed, which a refusal never repeats.
    /// </summary>
    private static async Task<string> UpdateAsync(
        RestSession session,
        EntryReference reference,
        IReadOnlyList<string> redact,
        Func<EntryRevisionBody, IReadOnlyList<FieldRequestBody>> build)
    {
        ArgumentNullException.ThrowIfNull(session);
        Guid entryId = await ResolveAsync(session, reference);
        byte[] answer = await WithRetryAsync(session, entryId, entry =>
        {
            UpdateRequestBody request = new() { Template = entry.Template, Fields = build(entry) };
            return SendAsync(session, new RestCall(
                HttpMethod.Put,
                RestRequest.EntryUri(session.Origin, entryId),
                Updated,
                JsonSerializer.SerializeToUtf8Bytes(request, CliJsonContext.Default.UpdateRequestBody),
                IfMatch: Version(entry),
                Redact: redact));
        });
        return Written(answer);
    }

    /// <summary>
    /// Reads the entry redacted and sends the write built from it, again from
    /// a fresh read after each 412, up to <see cref="MaximumAttempts"/>.
    /// </summary>
    private static async Task<byte[]> WithRetryAsync(
        RestSession session,
        Guid entryId,
        Func<EntryRevisionBody, Task<byte[]>> write)
    {
        for (int attempt = 1; ; attempt++)
        {
            EntryRevisionBody entry = RestBodies.Parse(
                await session.GetAsync(RestRequest.EntryUri(session.Origin, entryId)),
                CliJsonContext.Default.EntryRevisionBody);
            try
            {
                return await write(entry);
            }
            catch (CliFailure failure) when (failure.Code == CliExitCode.VersionConflict)
            {
                if (attempt == MaximumAttempts)
                {
                    throw new CliFailure(
                        CliExitCode.VersionConflict,
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"{failure.Message}; it changed again on each of {MaximumAttempts} attempts, and nothing was written"));
                }
            }
        }
    }

    /// <summary>
    /// Sends one write and clears its body afterwards, since an update or a
    /// create may carry a value.
    /// </summary>
    private static async Task<byte[]> SendAsync(RestSession session, RestCall call)
    {
        try
        {
            return await session.SendAsync(call);
        }
        finally
        {
            if (call.Body is not null)
            {
                CryptographicOperations.ZeroMemory(call.Body);
            }
        }
    }

    private static async Task<Guid> ResolveAsync(RestSession session, EntryReference reference)
    {
        return reference.Form == EntryReferenceForm.Id
            ? reference.EntryId
            : await NameResolution.ResolveEntryAsync(session, reference);
    }

    /// <summary>
    /// The field the entry holds under <paramref name="name"/>, or
    /// <see langword="null"/>. Two would be an entry the server's own rule
    /// on names forbids, so that is a response the CLI cannot act on, 110.
    /// </summary>
    private static RevisionFieldBody? Target(EntryRevisionBody entry, string name)
    {
        RevisionFieldBody[] matches = [.. entry.Fields.Where(field => SameName(field.Name, name))];
        return matches.Length switch
        {
            0 => null,
            1 => matches[0],
            _ => throw new CliFailure(
                CliExitCode.ServerOrProtocol,
                "the server's entry has two fields whose names match, which no Vault entry has"),
        };
    }

    /// <summary>A field sent so that the server keeps what it stores for it.</summary>
    private static FieldRequestBody Kept(RevisionFieldBody field)
    {
        return new FieldRequestBody
        {
            Name = field.Name,
            Value = null,
            Sensitive = field.Sensitive,
            ExistingFieldId = field.Id,
        };
    }

    /// <summary>
    /// Whether <paramref name="text"/> is whole Unicode text. A JSON escape or
    /// a command-line argument can carry half a surrogate pair, which the
    /// serializer would send as U+FFFD: a value other than the one given,
    /// and a name the server would quote in a spelling no redaction matches.
    /// </summary>
    public static bool IsWellFormed(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        for (int index = 0; index < text.Length; index++)
        {
            if (char.IsHighSurrogate(text[index]) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]))
            {
                index++;
            }
            else if (char.IsSurrogate(text[index]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// How the server compares field names: ordinal, ignoring case, after
    /// trimming (Vault's <c>EntryDraftValidator.FieldNameComparer</c>).
    /// </summary>
    private static bool SameName(string left, string right)
    {
        return string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static string Version(EntryRevisionBody entry)
    {
        return string.Create(CultureInfo.InvariantCulture, $"\"{entry.Version}\"");
    }

    /// <summary>
    /// The id and version a create or an update answered, as the one line the
    /// command prints. The response bytes are cleared once read, because a
    /// generating create's carry the generated value.
    /// </summary>
    private static string Written(byte[] answer)
    {
        EntryWrittenBody written;
        try
        {
            written = RestBodies.Parse(answer, CliJsonContext.Default.EntryWrittenBody);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(answer);
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{{\"id\":\"{written.Id:D}\",\"version\":{written.Version}}}\n");
    }
}
