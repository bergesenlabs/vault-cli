using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Vault.Cli;

/// <summary>
/// Which of the two reference forms a string parsed as.
/// </summary>
internal enum EntryReferenceForm
{
    /// <summary><c>&lt;entry-id&gt;/&lt;field&gt;</c>: an entry by its identifier.</summary>
    Id,

    /// <summary><c>&lt;vault&gt;/[&lt;collection&gt;/]&lt;title&gt;/&lt;field&gt;</c>: an entry by name.</summary>
    Name,
}

/// <summary>
/// One parsed reference to a secret, in the grammar <c>docs/cli.md</c>
/// documents under "References".
/// </summary>
/// <remarks>
/// <para>
/// Every command parses this grammar, and scripts hold references written in
/// it from the first release, so it is decided once and the parse of every
/// string is exactly one of: an id reference, a name reference, or a refusal.
/// </para>
/// <para>
/// Components are separated by <c>/</c>. The form is decided by how many
/// components there are, never by what they look like: with a field part, two
/// components are the id form and three or four are the name form; with
/// <c>--totp</c>, which replaces the field part, one is the id form and two or
/// three are the name form. So a title, a vault, or a collection that happens
/// to be a well-formed GUID is still a name, and only the leading component of
/// the id form is ever read as an identifier.
/// </para>
/// <para>
/// A component that contains <c>/</c> or <c>%</c> writes them as <c>%2F</c>
/// and <c>%25</c>. Those are the only two escapes, in either hex case, and any
/// other <c>%</c> is refused rather than taken literally, so a percent sign
/// left unescaped cannot quietly name something else. The escape is made of
/// characters no POSIX shell or PowerShell treats specially, so a reference
/// means the same thing whatever quoting surrounds it.
/// </para>
/// </remarks>
internal sealed record EntryReference
{
    public const char Separator = '/';

    private const char EscapeMarker = '%';

    private const string EscapedSeparator = "%2F";

    private const string EscapedMarker = "%25";

    private const string IdFormat = "D";

    private EntryReference(
        EntryReferenceForm form,
        Guid entryId,
        string? vault,
        string? collection,
        string? title,
        string? field)
    {
        Form = form;
        EntryId = entryId;
        Vault = vault;
        Collection = collection;
        Title = title;
        Field = field;
    }

    public EntryReferenceForm Form { get; }

    /// <summary>The entry identifier; <see cref="Guid.Empty"/> in the name form.</summary>
    public Guid EntryId { get; }

    public string? Vault { get; }

    /// <summary>The collection, or <see langword="null"/> for an entry at the top of its vault.</summary>
    public string? Collection { get; }

    public string? Title { get; }

    /// <summary>The field name, or <see langword="null"/> when <c>--totp</c> replaced it.</summary>
    public string? Field { get; }

    public static EntryReference ForId(Guid entryId, string? field)
    {
        return new EntryReference(EntryReferenceForm.Id, entryId, null, null, null, field);
    }

    public static EntryReference ForName(
        string vault,
        string? collection,
        string title,
        string? field)
    {
        return new EntryReference(
            EntryReferenceForm.Name,
            Guid.Empty,
            vault,
            collection,
            title,
            field);
    }

    /// <summary>
    /// Parses <paramref name="text"/>. With <paramref name="totp"/> the field
    /// part is absent, because <c>--totp</c> replaces it.
    /// </summary>
    /// <param name="error">
    /// Why the text was refused. It never repeats the text, because a
    /// reference typed by mistake may be a secret.
    /// </param>
    public static bool TryParse(
        string text,
        bool totp,
        [NotNullWhen(true)] out EntryReference? reference,
        [NotNullWhen(false)] out string? error)
    {
        return TryParse(text, totp ? Shape.Totp : Shape.Field, out reference, out error);
    }

    /// <summary>
    /// Parses <paramref name="text"/> as a reference to a whole entry, with no
    /// field part: the form <c>vault delete</c> takes, which is the same
    /// grammar as a reference with <c>--totp</c>.
    /// </summary>
    public static bool TryParseEntry(
        string text,
        [NotNullWhen(true)] out EntryReference? reference,
        [NotNullWhen(false)] out string? error)
    {
        return TryParse(text, Shape.Entry, out reference, out error);
    }

    private static bool TryParse(
        string text,
        Shape shape,
        [NotNullWhen(true)] out EntryReference? reference,
        [NotNullWhen(false)] out string? error)
    {
        reference = null;
        if (text.Length == 0)
        {
            error = "the reference is empty";
            return false;
        }

        string[] raw = text.Split(Separator);
        string[] parts = new string[raw.Length];
        for (int index = 0; index < raw.Length; index++)
        {
            if (!TryUnescape(raw[index], out string? part, out error))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(part))
            {
                error = "the reference has an empty part";
                return false;
            }

            parts[index] = part;
        }

        bool hasField = shape == Shape.Field;
        int entryParts = hasField ? parts.Length - 1 : parts.Length;
        string? field = hasField ? parts[^1] : null;
        switch (entryParts)
        {
            case 1:
                if (!Guid.TryParseExact(parts[0], IdFormat, out Guid entryId))
                {
                    error = shape switch
                    {
                        Shape.Totp => "an id reference with --totp is the entry id alone, in the 36-character form with hyphens",
                        Shape.Entry => "an id reference to an entry is the entry id alone, in the 36-character form with hyphens",
                        _ => "an id reference is <entry-id>/<field>, with the entry id in the 36-character form with hyphens",
                    };
                    return false;
                }

                reference = ForId(entryId, field);
                error = null;
                return true;

            case 2:
                reference = ForName(parts[0], null, parts[1], field);
                error = null;
                return true;

            case 3:
                reference = ForName(parts[0], parts[1], parts[2], field);
                error = null;
                return true;

            default:
                error = shape switch
                {
                    Shape.Totp => "with --totp a reference is <entry-id>, <vault>/<title>, or <vault>/<collection>/<title>",
                    Shape.Entry => "an entry reference is <entry-id>, <vault>/<title>, or <vault>/<collection>/<title>",
                    _ => "a reference is <entry-id>/<field>, <vault>/<title>/<field>, or <vault>/<collection>/<title>/<field>",
                };
                return false;
        }
    }

    /// <summary>
    /// Writes one component so that it parses back to itself.
    /// </summary>
    public static string Escape(string component)
    {
        ArgumentNullException.ThrowIfNull(component);
        StringBuilder escaped = new(component.Length);
        foreach (char character in component)
        {
            _ = character switch
            {
                EscapeMarker => escaped.Append(EscapedMarker),
                Separator => escaped.Append(EscapedSeparator),
                _ => escaped.Append(character),
            };
        }

        return escaped.ToString();
    }

    /// <summary>
    /// The canonical text of this reference, which <see cref="TryParse"/>
    /// reads back to an equal reference with the same <c>--totp</c> setting.
    /// </summary>
    public string Format()
    {
        List<string> components = Form == EntryReferenceForm.Id
            ? [EntryId.ToString(IdFormat)]
            : [Vault!];
        if (Form == EntryReferenceForm.Name)
        {
            if (Collection is not null)
            {
                components.Add(Collection);
            }

            components.Add(Title!);
        }

        if (Field is not null)
        {
            components.Add(Field);
        }

        return string.Join(
            Separator,
            components.Select((component, index) =>
                Form == EntryReferenceForm.Id && index == 0
                    ? component
                    : Escape(component)));
    }

    private static bool TryUnescape(
        string raw,
        [NotNullWhen(true)] out string? value,
        [NotNullWhen(false)] out string? error)
    {
        if (!raw.Contains(EscapeMarker, StringComparison.Ordinal))
        {
            value = raw;
            error = null;
            return true;
        }

        StringBuilder unescaped = new(raw.Length);
        for (int index = 0; index < raw.Length; index++)
        {
            char character = raw[index];
            if (character != EscapeMarker)
            {
                unescaped.Append(character);
                continue;
            }

            ReadOnlySpan<char> escape = raw.AsSpan(index, Math.Min(3, raw.Length - index));
            if (escape.Equals(EscapedMarker, StringComparison.Ordinal))
            {
                unescaped.Append(EscapeMarker);
            }
            else if (escape.Equals(EscapedSeparator, StringComparison.OrdinalIgnoreCase))
            {
                unescaped.Append(Separator);
            }
            else
            {
                value = null;
                error = "a % in a reference must be %2F for a slash or %25 for a percent sign";
                return false;
            }

            index += 2;
        }

        value = unescaped.ToString();
        error = null;
        return true;
    }

    /// <summary>Which parts a reference has after its entry part.</summary>
    private enum Shape
    {
        /// <summary>A field part, as <c>vault get</c>, <c>vault set</c>, and <c>vault unset</c> take.</summary>
        Field,

        /// <summary>No field part, because <c>--totp</c> replaces it.</summary>
        Totp,

        /// <summary>No field part, because the reference names a whole entry.</summary>
        Entry,
    }
}
