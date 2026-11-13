using System.Net;

namespace Vault.Cli.Tests;

/// <summary>
/// <c>vault get</c> on the name form of a reference: the vault and collection
/// resolved by name, the title found by search, confirmed against the stored
/// title from a redacted read, and only then the one field read.
/// </summary>
public sealed class NameReferenceTests
{
    private const string Vault = "11111111-1111-4111-8111-111111111111";

    private const string Other = "22222222-2222-4222-8222-222222222222";

    private const string Work = "33333333-3333-4333-8333-333333333333";

    private const string Entry1 = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";

    private const string Entry2 = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";

    private const string Time = "2026-10-01T09:30:00+00:00";

    private const string VaultsPath = "/api/v1/vaults";

    private const string SearchPath = "/api/v1/entries/search";

    private const string SensitiveMarker = "SENSITIVE-MARKER-9f1";

    /// <summary>
    /// Two vaults, one named like a GUID, so a reference's vault part is shown
    /// to be read as a name whatever it looks like.
    /// </summary>
    private const string VaultsBody =
        $$"""
        {"items":[
          {"id":"{{Vault}}","name":"Personal","createdAtUtc":"{{Time}}","updatedAtUtc":"{{Time}}",
           "collections":[{"id":"{{Work}}","vaultId":"{{Vault}}","name":"Work","createdAtUtc":"{{Time}}","updatedAtUtc":"{{Time}}"}]},
          {"id":"{{Other}}","name":"{{Entry2}}","createdAtUtc":"{{Time}}","updatedAtUtc":"{{Time}}","collections":[]}
        ]}
        """;

    [Fact]
    public async Task OneConfirmedMatchReadsThatEntrysField()
    {
        StubHandler stub = Server(
            Hits(false, Hit(Entry1, Vault, null, "prod db")),
            (Entry1, "Prod DB"));

        CliRun run = await Get("Personal/Prod DB/Password", stub);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal($"value of {Entry1}", run.StdoutText);
        Assert.Collection(
            stub.Requests,
            request => Assert.Equal($"{CliHarness.Origin}{VaultsPath}", request.Uri.AbsoluteUri),
            request => Assert.Equal(
                $"{CliHarness.Origin}{SearchPath}?query=Prod%20DB&vaultId={Vault}&limit=100",
                request.Uri.AbsoluteUri),
            request => Assert.Equal($"{CliHarness.Origin}/api/v1/entries/{Entry1}", request.Uri.AbsoluteUri),
            request => Assert.Equal(
                $"{CliHarness.Origin}/api/v1/entries/{Entry1}/fields/Password",
                request.Uri.AbsoluteUri));
    }

    /// <summary>
    /// Search folds case, so <c>Prod DB</c> and <c>prod db</c> are both
    /// candidates; the stored titles tell them apart, and the reference names
    /// only the one it spells.
    /// </summary>
    [Theory]
    [InlineData("Prod DB", Entry1)]
    [InlineData("prod db", Entry2)]
    public async Task TitlesThatDifferOnlyByCaseResolveToTheOneSpelledExactly(string title, string expected)
    {
        StubHandler stub = Server(
            Hits(false, Hit(Entry1, Vault, null, "prod db"), Hit(Entry2, Vault, null, "prod db")),
            (Entry1, "Prod DB"),
            (Entry2, "prod db"));

        CliRun run = await Get($"Personal/{title}/Password", stub);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal($"value of {expected}", run.StdoutText);
        Assert.Equal(5, stub.Requests.Count);
        Assert.EndsWith($"/api/v1/entries/{expected}/fields/Password", stub.Requests[^1].Uri.AbsoluteUri, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TwoEntriesWithTheSameTitleAreAmbiguousAndNoFieldIsRead()
    {
        StubHandler stub = Server(
            Hits(false, Hit(Entry1, Vault, null, "prod db"), Hit(Entry2, Vault, null, "prod db")),
            (Entry1, "Prod DB"),
            (Entry2, "Prod DB"));

        CliRun run = await Get("Personal/Prod DB/Password", stub);

        Assert.Equal(107, run.ExitCode);
        Assert.Equal(
            "vault: 2 entries the agent key can reach have that title in that place; use the id form\n",
            run.Stderr);
        Assert.Equal(4, stub.Requests.Count);
        Assert.DoesNotContain(stub.Requests, request => request.Uri.AbsolutePath.Contains("/fields/", StringComparison.Ordinal));
    }

    /// <summary>
    /// Search matches any standard field, so a hit can be an entry whose
    /// username holds the title. Its own title does not normalize to the
    /// reference's, so it is not a candidate, and nothing is read for it.
    /// </summary>
    [Fact]
    public async Task AHitWhoseOtherFieldHoldsTheTitleIsAbsent()
    {
        StubHandler stub = Server(Hits(false, Hit(Entry1, Vault, null, "deploy box")), (Entry1, "Deploy box"));

        CliRun run = await Get("Personal/Prod DB/Password", stub);

        Assert.Equal(106, run.ExitCode);
        Assert.Equal("vault: no entry the agent key can reach has that title in that place\n", run.Stderr);
        Assert.Equal(2, stub.Requests.Count);
    }

    [Fact]
    public async Task NoHitIsAbsent()
    {
        StubHandler stub = Server(Hits(false));

        CliRun run = await Get("Personal/Prod DB/Password", stub);

        Assert.Equal(106, run.ExitCode);
        Assert.Equal(2, stub.Requests.Count);
    }

    /// <summary>
    /// Search labels a hit with the NFKC-folded, lowercased title, so a title
    /// holding a compatibility character (a full-width letter, a ligature, a
    /// circled digit) comes back in its folded spelling and is still a
    /// candidate for a reference that spells it as stored. Lowercasing alone
    /// would miss each of these. A line feed in a title comes back as a space,
    /// because a summary cannot hold one inside a value.
    /// </summary>
    [Theory]
    [InlineData("Ｐrod DB", "prod db")]
    [InlineData("Oﬃce", "office")]
    [InlineData("Rack ①", "rack 1")]
    [InlineData("Prod\nDB", "prod db")]
    public async Task ATitleWithACompatibilityCharacterResolvesFromItsFoldedHit(string stored, string label)
    {
        StubHandler stub = Server(Hits(false, Hit(Entry1, Vault, null, label)), (Entry1, stored));

        CliRun run = await Get($"Personal/{stored}/Password", stub);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal($"value of {Entry1}", run.StdoutText);
        Assert.Equal($"/api/v1/entries/{Entry1}", stub.Requests[2].Uri.AbsolutePath);
        Assert.Equal($"/api/v1/entries/{Entry1}/fields/Password", stub.Requests[3].Uri.AbsolutePath);
    }

    /// <summary>
    /// The title's length is measured as search measures a query, with
    /// surrounding spaces set aside, so 200 characters with a space either
    /// side are sent.
    /// </summary>
    [Fact]
    public async Task ATitleOf200CharactersWithSurroundingSpacesIsSent()
    {
        StubHandler stub = Server(Hits(false));

        CliRun run = await Get($"Personal/ {new string('t', 200)} /Password", stub);

        Assert.Equal(106, run.ExitCode);
        Assert.Equal(2, stub.Requests.Count);
    }

    /// <summary>
    /// A candidate whose normalized title matches but whose stored title is
    /// not the reference's, ordinally, is not a match. There is no fallback
    /// to the case-folded comparison once the exact one finds nothing.
    /// </summary>
    [Theory]
    [InlineData("PROD DB")]
    [InlineData("Prod DB ")]
    [InlineData("Ｐrod DB")]
    public async Task AStoredTitleThatOnlyNormalizesToTheReferenceIsAbsent(string stored)
    {
        StubHandler stub = Server(Hits(false, Hit(Entry1, Vault, null, "prod db")), (Entry1, stored));

        CliRun run = await Get("Personal/Prod DB/Password", stub);

        Assert.Equal(106, run.ExitCode);
        Assert.Equal(3, stub.Requests.Count);
    }

    /// <summary>
    /// A truncated search could have missed the entry named, or a second one
    /// with the same title, so it fails even with exactly one exact match
    /// among the hits, before any entry or field is read.
    /// </summary>
    [Fact]
    public async Task ATruncatedResolutionSearchIs112EvenWithOneExactMatch()
    {
        StubHandler stub = Server(Hits(true, Hit(Entry1, Vault, null, "prod db")), (Entry1, "Prod DB"));

        CliRun run = await Get("Personal/Prod DB/Password", stub);

        Assert.Equal(112, run.ExitCode);
        Assert.Contains("qualify it with a collection, or use the id form", run.Stderr, StringComparison.Ordinal);
        Assert.Equal(2, stub.Requests.Count);
    }

    /// <summary>
    /// No request carries <c>reveal</c>, and a sensitive value that the
    /// redacted read happens to carry reaches neither stdout nor stderr: only
    /// the title is taken from that response.
    /// </summary>
    [Theory]
    [InlineData("Password", 0)]
    [InlineData("Missing", 106)]
    public async Task NothingButTheTitleIsTakenFromTheRedactedRead(string field, int code)
    {
        string entry =
            $$"""{"id":"{{Entry1}}","vaultId":"{{Vault}}","collectionId":null,"template":"WebsiteLogin","version":2,"createdAtUtc":"{{Time}}","updatedAtUtc":"{{Time}}","fields":[{"id":"{{Entry2}}","name":"Title","sensitive":false,"value":"Prod DB"},{"id":"{{Other}}","name":"Password","sensitive":true,"value":"{{SensitiveMarker}}"}]}""";
        StubHandler stub = RouteStub.Serve(
            (VaultsPath, HttpStatusCode.OK, VaultsBody),
            (SearchPath, HttpStatusCode.OK, Hits(false, Hit(Entry1, Vault, null, "prod db"))),
            ($"/api/v1/entries/{Entry1}", HttpStatusCode.OK, entry),
            ($"/api/v1/entries/{Entry1}/fields/Password", HttpStatusCode.OK, Json.Field("the one value")),
            (
                $"/api/v1/entries/{Entry1}/fields/Missing",
                HttpStatusCode.NotFound,
                RouteStub.Problem(404, "not-found", "Not found", "No such field.")));

        CliRun run = await Get($"Personal/Prod DB/{field}", stub);

        Assert.Equal(code, run.ExitCode);
        Assert.DoesNotContain(SensitiveMarker, run.StdoutText, StringComparison.Ordinal);
        Assert.DoesNotContain(SensitiveMarker, run.Stderr, StringComparison.Ordinal);
        Assert.Equal(code == 0 ? "the one value" : string.Empty, run.StdoutText);
        Assert.All(stub.Requests, request =>
            Assert.DoesNotContain("reveal", request.Uri.Query, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(string.Empty, stub.Requests[2].Uri.Query);
    }

    /// <summary>
    /// Search answers a query over 200 characters with an empty result, which
    /// would read as absent, so such a title is refused before any request.
    /// 200 is the last length that is sent.
    /// </summary>
    [Theory]
    [InlineData(201, 100, 0)]
    [InlineData(200, 106, 2)]
    public async Task ATitleOverTheSearchMaximumIs100WithNoRequest(int length, int code, int requests)
    {
        StubHandler stub = Server(Hits(false));
        string title = new('t', length);

        CliRun run = await Get($"Personal/{title}/Password", stub);

        Assert.Equal(code, run.ExitCode);
        Assert.Equal(requests, stub.Requests.Count);
        Assert.DoesNotContain("ttt", run.Stderr, StringComparison.Ordinal);
    }

    /// <summary>
    /// The collection form searches in that collection, and a hit is a
    /// candidate only where the reference places it: in the collection for
    /// the collection form, at the top of the vault for the vault form, and
    /// in the named vault for both.
    /// </summary>
    [Fact]
    public async Task TheCollectionFormSearchesThatCollectionAndKeepsOnlyItsHits()
    {
        StubHandler stub = Server(
            Hits(false, Hit(Entry1, Vault, null, "prod db"), Hit(Entry2, Vault, Work, "prod db")),
            (Entry1, "Prod DB"),
            (Entry2, "Prod DB"));

        CliRun run = await Get("Personal/Work/Prod DB/Password", stub);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal($"value of {Entry2}", run.StdoutText);
        Assert.Equal(
            $"?query=Prod%20DB&vaultId={Vault}&collectionId={Work}&limit=100",
            stub.Requests[1].Uri.Query);
        Assert.Equal(4, stub.Requests.Count);
    }

    [Fact]
    public async Task TheVaultFormKeepsOnlyHitsAtTheTopOfThatVault()
    {
        StubHandler stub = Server(
            Hits(false, Hit(Entry1, Vault, Work, "prod db"), Hit(Entry2, Other, null, "prod db")),
            (Entry1, "Prod DB"),
            (Entry2, "Prod DB"));

        CliRun run = await Get("Personal/Prod DB/Password", stub);

        Assert.Equal(106, run.ExitCode);
        Assert.Equal(2, stub.Requests.Count);
    }

    [Theory]
    [InlineData("Nope/Prod DB/Password", 106, "no vault the agent key can see has that name")]
    [InlineData("personal/Prod DB/Password", 106, "no vault the agent key can see has that name")]
    [InlineData("Personal/work/Prod DB/Password", 106, "no collection the agent key can see has that name")]
    [InlineData($"{Other}/Prod DB/Password", 106, "no vault the agent key can see has that name")]
    public async Task AVaultOrCollectionPartIsAlwaysANameMatchedExactly(string reference, int code, string message)
    {
        StubHandler stub = Server(Hits(false));

        CliRun run = await Get(reference, stub);

        Assert.Equal(code, run.ExitCode);
        Assert.Equal($"vault: {message}\n", run.Stderr);
        Assert.Single(stub.Requests);
    }

    [Fact]
    public async Task AVaultNamedLikeAGuidIsFoundByName()
    {
        StubHandler stub = Server(Hits(false, Hit(Entry1, Other, null, "prod db")), (Entry1, "Prod DB"));

        CliRun run = await Get($"{Entry2}/Prod DB/Password", stub);

        Assert.Equal(0, run.ExitCode);
        Assert.Contains($"vaultId={Other}", stub.Requests[1].Uri.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheTotpFormResolvesThenReadsTheCode()
    {
        StubHandler stub = Server(Hits(false, Hit(Entry1, Vault, null, "prod db")), (Entry1, "Prod DB"));

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(CliHarness.IssuedKey()),
            stub,
            "get",
            "--totp",
            "Personal/Prod DB");

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("123456", run.StdoutText);
        Assert.Equal($"/api/v1/entries/{Entry1}/totp", stub.Requests[^1].Uri.AbsolutePath);
    }

    /// <summary>
    /// A redacted read with no title, two, or a null one is not Vault's: every
    /// entry has exactly one standard <c>Title</c> field.
    /// </summary>
    [Theory]
    [InlineData("""[{"name":"Username","value":"Prod DB"}]""")]
    [InlineData("""[{"name":"title","value":"Prod DB"}]""")]
    [InlineData("""[{"name":"Title","value":null}]""")]
    [InlineData("""[{"name":"Title","value":"Prod DB"},{"name":"Title","value":"Prod DB"}]""")]
    [InlineData("""[null]""")]
    public async Task AnEntryWithoutOneReadableTitleIs110(string fields)
    {
        StubHandler stub = RouteStub.Serve(
            (VaultsPath, HttpStatusCode.OK, VaultsBody),
            (SearchPath, HttpStatusCode.OK, Hits(false, Hit(Entry1, Vault, null, "prod db"))),
            ($"/api/v1/entries/{Entry1}", HttpStatusCode.OK, $$"""{"fields":{{fields}}}"""));

        CliRun run = await Get("Personal/Prod DB/Password", stub);

        Assert.Equal(110, run.ExitCode);
        Assert.Equal(3, stub.Requests.Count);
    }

    [Fact]
    public async Task NoResolutionDiagnosticRepeatsTheReference()
    {
        StubHandler stub = Server(
            Hits(false, Hit(Entry1, Vault, null, "prod db"), Hit(Entry2, Vault, null, "prod db")),
            (Entry1, "Prod DB"),
            (Entry2, "Prod DB"));

        CliRun run = await Get("Personal/Prod DB/Password", stub);

        Assert.Equal(107, run.ExitCode);
        Assert.DoesNotContain("Prod DB", run.Stderr, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Personal", run.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(Entry1, run.Stderr, StringComparison.Ordinal);
    }

    private static Task<CliRun> Get(string reference, StubHandler stub)
    {
        return CliHarness.RunAsync(CliHarness.Environment(CliHarness.IssuedKey()), stub, "get", "--", reference);
    }

    private static string Hit(string id, string vault, string? collection, string title)
    {
        string collectionJson = collection is null ? "null" : $"\"{collection}\"";
        return $$"""{"id":"{{id}}","vaultId":"{{vault}}","collectionId":{{collectionJson}},"template":"WebsiteLogin","title":"{{title}}"}""";
    }

    private static string Hits(bool truncated, params string[] hits)
    {
        return $$"""{"items":[{{string.Join(',', hits)}}],"limit":100,"truncated":{{(truncated ? "true" : "false")}}}""";
    }

    /// <summary>
    /// The container listing, the search answering <paramref name="hits"/>,
    /// and for each entry its redacted read with the stored title, its field
    /// read, and its TOTP code.
    /// </summary>
    private static StubHandler Server(string hits, params (string Id, string Title)[] entries)
    {
        List<(string, HttpStatusCode, string)> routes =
        [
            (VaultsPath, HttpStatusCode.OK, VaultsBody),
            (SearchPath, HttpStatusCode.OK, hits),
        ];
        foreach ((string id, string title) in entries)
        {
            routes.Add((
                $"/api/v1/entries/{id}",
                HttpStatusCode.OK,
                $$"""{"id":"{{id}}","fields":[{"id":"{{Work}}","name":"Title","sensitive":false,"value":{{Json.Quote(title)}}},{"id":"{{Other}}","name":"Password","sensitive":true,"value":null}]}"""));
            routes.Add(($"/api/v1/entries/{id}/fields/Password", HttpStatusCode.OK, Json.Field($"value of {id}")));
            routes.Add(($"/api/v1/entries/{id}/totp", HttpStatusCode.OK, """{"code":"123456"}"""));
        }

        return RouteStub.Serve([.. routes]);
    }
}
