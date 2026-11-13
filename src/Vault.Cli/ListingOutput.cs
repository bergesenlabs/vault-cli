using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Vault.Cli;

/// <summary>
/// Writes what <c>vault vaults</c>, <c>vault list</c>, and <c>vault search</c>
/// found, as JSON or as a table (<c>docs/cli.md</c>, "Output").
/// </summary>
/// <remarks>
/// <para>
/// The JSON is the server's body re-written through the shapes in
/// <c>DiscoveryBodies.cs</c>: the items, and for a bounded result the limit
/// and the truncated flag, and nothing the CLI inferred. It is one line,
/// ending in a line feed. Most characters, a time's <c>+</c> and accented
/// letters included, are written as UTF-8; quotes, backslashes, control
/// characters, and a few others, such as characters outside the Basic
/// Multilingual Plane and U+2028, are written as JSON escapes. Either way a
/// JSON reader gets back exactly the text the server sent.
/// </para>
/// <para>
/// The table is for a person. Every name and title in it is server text, so a
/// control or formatting character is replaced with <c>?</c> and cannot move
/// the cursor or forge a row. A truncated result ends with a line that says
/// so, naming the limit.
/// </para>
/// </remarks>
internal static class ListingOutput
{
    private const string Gap = "  ";

    private const char Replacement = '?';

    /// <summary>
    /// The context the JSON is written through. The relaxed encoder leaves
    /// <c>+</c> in a time's offset and letters outside ASCII as they are; the
    /// output is never embedded in HTML, which is what the default encoder's
    /// extra escaping is for.
    /// </summary>
    private static readonly CliJsonContext Output = new(new JsonSerializerOptions
    {
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    public static string Vaults(VaultListBody body, bool table)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (!table)
        {
            return Json(body, Output.VaultListBody);
        }

        List<string[]> rows = [["ID", "KIND", "NAME"]];
        foreach (VaultBody vault in body.Items)
        {
            rows.Add([vault.Id.ToString("D"), "vault", Clean(vault.Name)]);
            foreach (CollectionBody collection in vault.Collections)
            {
                rows.Add([collection.Id.ToString("D"), "collection", Gap + Clean(collection.Name)]);
            }
        }

        return Table(rows, body.Items.Count == 0 ? "(no vaults)" : null);
    }

    public static string Entries(BoundedBody<EntrySummaryBody> body, bool table)
    {
        ArgumentNullException.ThrowIfNull(body);
        return table
            ? Bounded(
                body,
                [.. body.Items.Select(item => new[] { item.Id.ToString("D"), Clean(item.Template), Clean(item.Title) })],
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"truncated: more entries exist beyond the limit of {body.Limit}"))
            : Json(body, Output.BoundedBodyEntrySummaryBody);
    }

    public static string Hits(BoundedBody<EntryHitBody> body, bool table)
    {
        ArgumentNullException.ThrowIfNull(body);
        return table
            ? Bounded(
                body,
                [.. body.Items.Select(item => new[] { item.Id.ToString("D"), Clean(item.Template), Clean(item.Title) })],
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"truncated: the search stopped at the limit of {body.Limit} with entries unexamined, so more may match"))
            : Json(body, Output.BoundedBodyEntryHitBody);
    }

    private static string Bounded<T>(BoundedBody<T> body, List<string[]> items, string truncation)
        where T : class
    {
        List<string[]> rows = [["ID", "TEMPLATE", "TITLE"], .. items];
        string? footer = items.Count == 0 ? "(no entries)" : null;
        string table = Table(rows, footer);
        return body.Truncated
            ? table + truncation + "; narrow the query or raise --limit\n"
            : table;
    }

    private static string Json<T>(T body, JsonTypeInfo<T> type)
    {
        return JsonSerializer.Serialize(body, type) + "\n";
    }

    /// <summary>
    /// Every column but the last is padded to its widest cell, and the last
    /// is left as it is, so a long title does not widen every line.
    /// </summary>
    private static string Table(List<string[]> rows, string? footer)
    {
        int columns = rows[0].Length;
        int[] widths = new int[columns];
        foreach (string[] row in rows)
        {
            for (int column = 0; column < columns - 1; column++)
            {
                widths[column] = Math.Max(widths[column], row[column].Length);
            }
        }

        StringBuilder text = new();
        foreach (string[] row in rows)
        {
            for (int column = 0; column < columns - 1; column++)
            {
                text.Append(row[column].PadRight(widths[column])).Append(Gap);
            }

            text.Append(row[^1]).Append('\n');
        }

        if (footer is not null)
        {
            text.Append(footer).Append('\n');
        }

        return text.ToString();
    }

    private static string Clean(string text)
    {
        StringBuilder cleaned = new(text.Length);
        foreach (char character in text)
        {
            cleaned.Append(ProblemReport.IsSafe(character) ? character : Replacement);
        }

        return cleaned.ToString();
    }
}
