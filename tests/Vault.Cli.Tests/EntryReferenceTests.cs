using System.Net;
using System.Text;

namespace Vault.Cli.Tests;

/// <summary>
/// The reference grammar <c>docs/cli.md</c> publishes under "References".
/// </summary>
/// <remarks>
/// The documented examples are read from the page itself, so the page cannot
/// drift from the parser, and a generated sweep checks that every reference
/// the CLI can write parses back to itself, for components chosen to collide
/// with the grammar: separators, escapes, near-escapes, and GUIDs.
/// </remarks>
public sealed class EntryReferenceTests
{
    private const string DocsPath = "docs/cli.md";

    private const string ExamplesHeader = "| Reference | `--totp` | Parses as |";

    private const string Refused = "refused";

    public static TheoryData<string, bool, string> DocumentedExamples()
    {
        TheoryData<string, bool, string> data = [];
        foreach (string[] row in RepositoryFiles.TableRows(DocsPath, ExamplesHeader))
        {
            Assert.Equal(3, row.Length);
            Assert.Contains(row[1], (string[])["yes", "no"]);
            data.Add(Unquote(row[0]), row[1] == "yes", row[2]);
        }

        return data;
    }

    [Fact]
    public void TheDocumentedExamplesCoverBothFormsAndRefusals()
    {
        string[] outcomes = [.. DocumentedExamples().Select(row => (string)row[2])];

        Assert.Contains(outcomes, outcome => outcome.StartsWith("entry ", StringComparison.Ordinal));
        Assert.Contains(outcomes, outcome => outcome.StartsWith("vault ", StringComparison.Ordinal));
        Assert.Contains(outcomes, outcome => outcome.Contains("collection ", StringComparison.Ordinal));
        Assert.Contains(Refused, outcomes);
        Assert.Contains(DocumentedExamples(), row => (bool)row[1]);
    }

    [Theory]
    [MemberData(nameof(DocumentedExamples))]
    public void EveryDocumentedExampleParsesAsTheDocsSay(string text, bool totp, string expected)
    {
        bool parsed = EntryReference.TryParse(text, totp, out EntryReference? reference, out string? error);

        if (expected == Refused)
        {
            Assert.False(parsed, $"{text} parsed as {(reference is null ? "nothing" : Describe(reference))}.");
            Assert.False(string.IsNullOrWhiteSpace(error));
        }
        else
        {
            Assert.True(parsed, error);
            Assert.Equal(expected, Describe(reference!));
        }
    }

    /// <summary>
    /// Each documented example through the whole CLI: a refused one is a
    /// usage error with no request, and a name reference is resolved, so its
    /// first request is the container listing, and a vault name the key
    /// cannot see is absent.
    /// </summary>
    [Theory]
    [MemberData(nameof(DocumentedExamples))]
    public async Task EveryDocumentedExampleThatIsNotAnIdReferenceIsRefusedOrResolvedByName(
        string text,
        bool totp,
        string expected)
    {
        if (expected.StartsWith("entry ", StringComparison.Ordinal))
        {
            return;
        }

        string key = CliHarness.IssuedKey();
        StubHandler stub = StubHandler.Answer(HttpStatusCode.OK, "{\"items\":[]}");
        string[] arguments = totp ? ["get", "--totp", "--", text] : ["get", "--", text];

        CliRun run = await CliHarness.RunAsync(CliHarness.Environment(key), stub, arguments);

        if (expected == Refused)
        {
            Assert.Equal(100, run.ExitCode);
            Assert.Empty(stub.Requests);
            return;
        }

        Assert.Equal(106, run.ExitCode);
        Assert.Equal("vault: no vault the agent key can see has that name\n", run.Stderr);
        RecordedRequest request = Assert.Single(stub.Requests);
        Assert.Equal($"{CliHarness.Origin}/api/v1/vaults", request.Uri.AbsoluteUri);
    }

    [Theory]
    [InlineData("3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c/Password", false)]
    [InlineData("3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c", true)]
    public async Task AnIdReferenceReachesTheServer(string text, bool totp)
    {
        string key = CliHarness.IssuedKey();
        StubHandler stub = StubHandler.Answer(HttpStatusCode.OK, "{\"value\":\"v\",\"code\":\"1\"}");
        string[] arguments = totp ? ["get", "--totp", text] : ["get", text];

        CliRun run = await CliHarness.RunAsync(CliHarness.Environment(key), stub, arguments);

        Assert.Equal(0, run.ExitCode);
        Assert.Single(stub.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("//")]
    [InlineData(" /Password")]
    [InlineData("3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c/ ")]
    [InlineData("3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c")]
    [InlineData("3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7")]
    [InlineData("3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c0/Password")]
    [InlineData("(3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c)/Password")]
    [InlineData("3f2a8c1e%2D5b7d-4e9f-a0c1-2d3e4f5a6b7c/Password")]
    [InlineData("Vault/Title/Field%")]
    [InlineData("Vault/Title/Field%2")]
    [InlineData("Vault/Title/Field%2G")]
    [InlineData("Vault/Title/Field%20")]
    [InlineData("Vault/Title/Field%%25")]
    [InlineData("a/b/c/d/e/f")]
    public async Task AMalformedReferenceExits100WithNoRequest(string text)
    {
        string key = CliHarness.IssuedKey();
        StubHandler stub = StubHandler.Value("v");

        CliRun run = await CliHarness.RunAsync(CliHarness.Environment(key), stub, "get", "--", text);

        Assert.Equal(100, run.ExitCode);
        Assert.Empty(stub.Requests);
        Assert.False(EntryReference.TryParse(text, totp: false, out _, out _));
    }

    /// <summary>
    /// A reference typed by mistake may be the key itself, or a secret, and
    /// the refusal goes to stderr, which a CI log keeps. No diagnostic repeats
    /// it, in either form.
    /// </summary>
    [Theory]
    [InlineData("not-a-guid-SECRET-MARKER/Password")]
    [InlineData("Vault/Title-SECRET-MARKER/Password/extra/part")]
    [InlineData("Vault/SECRET-MARKER%zz/Password")]
    public async Task NoRefusalRepeatsTheReference(string text)
    {
        string key = CliHarness.IssuedKey();
        StubHandler stub = StubHandler.Value("v");

        CliRun run = await CliHarness.RunAsync(CliHarness.Environment(key), stub, "get", text);

        Assert.Equal(100, run.ExitCode);
        Assert.DoesNotContain("SECRET-MARKER", run.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void ATitleThatIsAGuidIsANameInEveryPosition()
    {
        string guid = Guid.NewGuid().ToString("D");

        Assert.True(EntryReference.TryParse($"{guid}/{guid}/Password", false, out EntryReference? title, out _));
        Assert.Equal(EntryReferenceForm.Name, title.Form);
        Assert.Equal(guid, title.Vault);
        Assert.Equal(guid, title.Title);

        Assert.True(EntryReference.TryParse($"Ops/{guid}/{guid}/Password", false, out EntryReference? collection, out _));
        Assert.Equal(EntryReferenceForm.Name, collection.Form);
        Assert.Equal(guid, collection.Collection);
        Assert.Equal(guid, collection.Title);

        Assert.True(EntryReference.TryParse($"{guid}/{guid}", true, out EntryReference? totp, out _));
        Assert.Equal(EntryReferenceForm.Name, totp.Form);
        Assert.Equal(guid, totp.Title);
    }

    [Theory]
    [InlineData("AWS / prod")]
    [InlineData("100% uptime")]
    [InlineData("%2F")]
    [InlineData("%25")]
    [InlineData("a%2Fb/c%")]
    [InlineData("//")]
    [InlineData("%")]
    public void ATitleHoldingTheSeparatorOrTheEscapeRoundTrips(string title)
    {
        EntryReference reference = EntryReference.ForName("Ops", null, title, "Password");

        string text = reference.Format();

        Assert.Equal(3, text.Split('/').Length);
        Assert.True(EntryReference.TryParse(text, false, out EntryReference? parsed, out string? error), error);
        Assert.Equal(reference, parsed);
        Assert.Equal(title, parsed.Title);
    }

    /// <summary>
    /// Every reference the CLI writes parses back to itself. The components
    /// are generated from an alphabet built to collide with the grammar: the
    /// separator, the escape marker, the letters that complete an escape in
    /// either case, a GUID, and characters outside ASCII.
    /// </summary>
    [Fact]
    public void EveryFormattedReferenceParsesBackToItself()
    {
        string[] alphabet =
        [
            "/", "%", "2", "F", "f", "5", " ", "a", "Z", ".", "-", "é", "\U0001F511",
            "%2F", "%25", "%2f", Guid.Empty.ToString("D"),
        ];
        Random random = new(238);
        int checkedCount = 0;

        for (int attempt = 0; attempt < 4000; attempt++)
        {
            bool totp = attempt % 2 == 0;
            string? field = totp ? null : Component(random, alphabet);
            EntryReference reference = (attempt / 2 % 3) switch
            {
                0 => EntryReference.ForId(Guid.NewGuid(), field),
                1 => EntryReference.ForName(Component(random, alphabet), null, Component(random, alphabet), field),
                _ => EntryReference.ForName(
                    Component(random, alphabet),
                    Component(random, alphabet),
                    Component(random, alphabet),
                    field),
            };

            if (new[] { reference.Vault, reference.Collection, reference.Title, field }
                    .Any(part => part is not null && string.IsNullOrWhiteSpace(part)))
            {
                continue;
            }

            string text = reference.Format();
            Assert.True(
                EntryReference.TryParse(text, totp, out EntryReference? parsed, out string? error),
                $"{text} (totp {totp}) did not parse: {error}");
            Assert.Equal(reference, parsed);
            checkedCount++;
        }

        Assert.True(checkedCount > 3000, $"Only {checkedCount} references were checked.");
    }

    [Theory]
    [InlineData("a", "a")]
    [InlineData("a/b", "a%2Fb")]
    [InlineData("100%", "100%25")]
    [InlineData("%2F", "%252F")]
    [InlineData("café", "café")]
    public void EscapeWritesOnlyTheTwoEscapes(string component, string expected)
    {
        Assert.Equal(expected, EntryReference.Escape(component));
    }

    [Fact]
    public void BothHexCasesOfTheSeparatorEscapeAreRead()
    {
        Assert.True(EntryReference.TryParse("V/a%2fb%2Fc/F", false, out EntryReference? reference, out _));
        Assert.Equal("a/b/c", reference.Title);
    }

    private static string Component(Random random, string[] alphabet)
    {
        StringBuilder component = new();
        int length = random.Next(1, 6);
        for (int index = 0; index < length; index++)
        {
            component.Append(alphabet[random.Next(alphabet.Length)]);
        }

        return component.ToString();
    }

    private static string Unquote(string cell)
    {
        Assert.StartsWith("`", cell, StringComparison.Ordinal);
        Assert.EndsWith("`", cell, StringComparison.Ordinal);
        return cell[1..^1];
    }

    /// <summary>
    /// The "Parses as" column's wording, built from what the parser returned.
    /// </summary>
    private static string Describe(EntryReference reference)
    {
        List<string> parts = reference.Form == EntryReferenceForm.Id
            ? [$"entry `{reference.EntryId:D}`"]
            : [$"vault `{reference.Vault}`"];
        if (reference.Collection is not null)
        {
            parts.Add($"collection `{reference.Collection}`");
        }

        if (reference.Title is not null)
        {
            parts.Add($"title `{reference.Title}`");
        }

        if (reference.Field is not null)
        {
            parts.Add($"field `{reference.Field}`");
        }

        return string.Join(", ", parts);
    }
}
