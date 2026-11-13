using System.Net;

namespace Vault.Cli.Tests;

/// <summary>
/// <c>vault vaults</c>, <c>vault list</c>, and <c>vault search</c> against a
/// stub: the output contract, truncation, limits, and container names.
/// </summary>
public sealed class DiscoveryCommandTests
{
    private const string VaultsPath = "/api/v1/vaults";

    private const string EntriesPath = "/api/v1/entries";

    private const string SearchPath = "/api/v1/entries/search";

    private const string Personal = "11111111-1111-4111-8111-111111111111";

    private const string Shared = "22222222-2222-4222-8222-222222222222";

    private const string PersonalWork = "33333333-3333-4333-8333-333333333333";

    private const string SharedWork = "44444444-4444-4444-8444-444444444444";

    private const string Dup1 = "55555555-5555-4555-8555-555555555555";

    private const string Dup2 = "66666666-6666-4666-8666-666666666666";

    private const string Entry1 = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";

    private const string Entry2 = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";

    private const string Entry3 = "cccccccc-cccc-4ccc-8ccc-cccccccccccc";

    private const string Time = "2026-10-01T09:30:00+00:00";

    /// <summary>
    /// The container listing as the server sends it, with a member the CLI
    /// does not declare at each level, which its output must not carry.
    /// </summary>
    private const string VaultsBody =
        $$"""
        {"items":[
          {"id":"{{Personal}}","name":"Personal","createdAtUtc":"{{Time}}","updatedAtUtc":"{{Time}}","quota":7,
           "collections":[{"id":"{{PersonalWork}}","vaultId":"{{Personal}}","name":"Work","createdAtUtc":"{{Time}}","updatedAtUtc":"{{Time}}","extra":true}]},
          {"id":"{{Shared}}","name":"Shared","createdAtUtc":"{{Time}}","updatedAtUtc":"{{Time}}",
           "collections":[{"id":"{{SharedWork}}","vaultId":"{{Shared}}","name":"Work","createdAtUtc":"{{Time}}","updatedAtUtc":"{{Time}}"}]},
          {"id":"{{Dup1}}","name":"Dup","createdAtUtc":"{{Time}}","updatedAtUtc":"{{Time}}","collections":[]},
          {"id":"{{Dup2}}","name":"Dup","createdAtUtc":"{{Time}}","updatedAtUtc":"{{Time}}","collections":[]}
        ],"count":4}
        """;

    private const string VaultsJson =
        $$"""{"items":[{"id":"{{Personal}}","name":"Personal","createdAtUtc":"{{Time}}","updatedAtUtc":"{{Time}}","collections":[{"id":"{{PersonalWork}}","vaultId":"{{Personal}}","name":"Work","createdAtUtc":"{{Time}}","updatedAtUtc":"{{Time}}"}]},{"id":"{{Shared}}","name":"Shared","createdAtUtc":"{{Time}}","updatedAtUtc":"{{Time}}","collections":[{"id":"{{SharedWork}}","vaultId":"{{Shared}}","name":"Work","createdAtUtc":"{{Time}}","updatedAtUtc":"{{Time}}"}]},{"id":"{{Dup1}}","name":"Dup","createdAtUtc":"{{Time}}","updatedAtUtc":"{{Time}}","collections":[]},{"id":"{{Dup2}}","name":"Dup","createdAtUtc":"{{Time}}","updatedAtUtc":"{{Time}}","collections":[]}]}""" + "\n";

    /// <summary>
    /// Three entries under a limit of two, so a truncation assertion cannot
    /// hold because the fixture happened to fit.
    /// </summary>
    private const string TruncatedEntriesBody =
        $$"""
        {"items":[
          {"id":"{{Entry1}}","vaultId":"{{Personal}}","collectionId":null,"template":"WebsiteLogin","title":"GitHub","version":3,"createdAtUtc":"{{Time}}","updatedAtUtc":"{{Time}}","hasMore":true},
          {"id":"{{Entry2}}","vaultId":"{{Personal}}","collectionId":"{{PersonalWork}}","template":"ApiCredential","title":"Café API","version":1,"createdAtUtc":"{{Time}}","updatedAtUtc":"{{Time}}"},
          {"id":"{{Entry3}}","vaultId":"{{Personal}}","collectionId":null,"template":"SecureNote","title":"Notes","version":9,"createdAtUtc":"{{Time}}","updatedAtUtc":"{{Time}}"}
        ],"limit":2,"truncated":true,"total":3}
        """;

    private const string TruncatedEntriesJson =
        $$"""{"items":[{"id":"{{Entry1}}","vaultId":"{{Personal}}","collectionId":null,"template":"WebsiteLogin","title":"GitHub","version":3,"createdAtUtc":"{{Time}}","updatedAtUtc":"{{Time}}"},{"id":"{{Entry2}}","vaultId":"{{Personal}}","collectionId":"{{PersonalWork}}","template":"ApiCredential","title":"Café API","version":1,"createdAtUtc":"{{Time}}","updatedAtUtc":"{{Time}}"},{"id":"{{Entry3}}","vaultId":"{{Personal}}","collectionId":null,"template":"SecureNote","title":"Notes","version":9,"createdAtUtc":"{{Time}}","updatedAtUtc":"{{Time}}"}],"limit":2,"truncated":true}""" + "\n";

    private const string TruncatedHitsBody =
        $$"""
        {"items":[
          {"id":"{{Entry1}}","vaultId":"{{Personal}}","collectionId":null,"template":"WebsiteLogin","title":"github"},
          {"id":"{{Entry2}}","vaultId":"{{Personal}}","collectionId":"{{PersonalWork}}","template":"ApiCredential","title":"github api","version":4},
          {"id":"{{Entry3}}","vaultId":"{{Personal}}","collectionId":null,"template":"WebsiteLogin","title":"github enterprise"}
        ],"limit":2,"truncated":true}
        """;

    private const string TruncatedHitsJson =
        $$"""{"items":[{"id":"{{Entry1}}","vaultId":"{{Personal}}","collectionId":null,"template":"WebsiteLogin","title":"github"},{"id":"{{Entry2}}","vaultId":"{{Personal}}","collectionId":"{{PersonalWork}}","template":"ApiCredential","title":"github api"},{"id":"{{Entry3}}","vaultId":"{{Personal}}","collectionId":null,"template":"WebsiteLogin","title":"github enterprise"}],"limit":2,"truncated":true}""" + "\n";

    private const string EmptyBounded = """{"items":[],"limit":25,"truncated":false}""";

    public static TheoryData<string, bool, string[]> Modes()
    {
        TheoryData<string, bool, string[]> data = [];
        foreach (string command in new[] { "vaults", "list", "search" })
        {
            data.Add(command, false, []);
            data.Add(command, true, []);
            data.Add(command, true, ["--json"]);
            data.Add(command, false, ["--table"]);
        }

        return data;
    }

    /// <summary>
    /// JSON when stdout is redirected, the table on a terminal, and each
    /// option overriding the default it contradicts, for every command. The
    /// JSON is the whole fixed document, so a field cannot be added, renamed,
    /// or inferred without changing it here.
    /// </summary>
    [Theory]
    [MemberData(nameof(Modes))]
    public async Task EachCommandWritesJsonOrATableByTerminalAndOption(string command, bool terminal, string[] options)
    {
        string key = CliHarness.IssuedKey();
        StubHandler stub = Server();
        string[] arguments = command switch
        {
            "vaults" => ["vaults", .. options],
            "list" => ["list", "--vault", Personal, .. options],
            _ => ["search", "github", .. options],
        };

        CliRun run = await CliHarness.RunAsync(CliHarness.Environment(key), stub, terminal, arguments);

        Assert.Equal(0, run.ExitCode);
        bool table = options.Contains("--table") || (terminal && !options.Contains("--json"));
        if (table)
        {
            Assert.StartsWith("ID", run.StdoutText, StringComparison.Ordinal);
            Assert.DoesNotContain("{", run.StdoutText, StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(
                command switch
                {
                    "vaults" => VaultsJson,
                    "list" => TruncatedEntriesJson,
                    _ => TruncatedHitsJson,
                },
                run.StdoutText);
        }
    }

    [Fact]
    public async Task TheVaultsTableListsEachVaultAndItsCollections()
    {
        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(CliHarness.IssuedKey()),
            Server(),
            "vaults",
            "--table");

        Assert.Equal(
            "ID                                    KIND        NAME\n"
                + $"{Personal}  vault       Personal\n"
                + $"{PersonalWork}  collection    Work\n"
                + $"{Shared}  vault       Shared\n"
                + $"{SharedWork}  collection    Work\n"
                + $"{Dup1}  vault       Dup\n"
                + $"{Dup2}  vault       Dup\n",
            run.StdoutText);
    }

    /// <summary>
    /// Without <c>--complete</c> a truncated result is written with the flag
    /// shown, in the JSON as the server's member and in the table as a footer
    /// naming the limit, and exits 0.
    /// </summary>
    [Theory]
    [InlineData("list")]
    [InlineData("search")]
    public async Task ATruncatedResultShowsTheFlagInBothModesAndExits0(string command)
    {
        string key = CliHarness.IssuedKey();
        string[] arguments = command == "list" ? ["list", "--vault", Personal] : ["search", "github"];

        CliRun json = await CliHarness.RunAsync(CliHarness.Environment(key), Server(), [.. arguments, "--json"]);
        CliRun table = await CliHarness.RunAsync(CliHarness.Environment(key), Server(), [.. arguments, "--table"]);

        Assert.Equal(0, json.ExitCode);
        Assert.Contains("\"limit\":2,\"truncated\":true}", json.StdoutText, StringComparison.Ordinal);
        Assert.Equal(0, table.ExitCode);
        string footer = table.StdoutText.Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1];
        Assert.StartsWith("truncated: ", footer, StringComparison.Ordinal);
        Assert.Contains("limit of 2", footer, StringComparison.Ordinal);
        Assert.Equal(5, table.StdoutText.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("search")]
    public async Task CompleteTurnsATruncatedResultInto112WithNothingWritten(string command)
    {
        StubHandler stub = Server();
        string[] arguments = command == "list"
            ? ["list", "--vault", Personal, "--complete"]
            : ["search", "github", "--complete"];

        CliRun run = await CliHarness.RunAsync(CliHarness.Environment(CliHarness.IssuedKey()), stub, true, arguments);

        Assert.Equal(112, run.ExitCode);
        Assert.Empty(run.Stdout);
        Assert.Contains("limit of 2", run.Stderr, StringComparison.Ordinal);
        Assert.Single(stub.Requests);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("search")]
    public async Task CompleteLeavesAnUntruncatedResultAlone(string command)
    {
        StubHandler stub = RouteStub.Serve(
            (EntriesPath, HttpStatusCode.OK, EmptyBounded),
            (SearchPath, HttpStatusCode.OK, EmptyBounded));
        string[] arguments = command == "list"
            ? ["list", "--vault", Personal, "--complete"]
            : ["search", "github", "--complete"];

        CliRun run = await CliHarness.RunAsync(CliHarness.Environment(CliHarness.IssuedKey()), stub, arguments);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("{\"items\":[],\"limit\":25,\"truncated\":false}\n", run.StdoutText);
    }

    /// <summary>
    /// An oversized limit is the server's to refuse, once: the refusal and
    /// its <c>maximumLimit</c> are reported, and there is no second request
    /// at a smaller value.
    /// </summary>
    [Fact]
    public async Task AnOversizedLimitReportsTheMaximumAfterExactlyOneRequest()
    {
        StubHandler stub = RouteStub.Serve((
            SearchPath,
            HttpStatusCode.BadRequest,
            RouteStub.Problem(
                400,
                "limit-too-large",
                "Limit too large",
                "A limit of 101 was asked for; this endpoint returns at most 100 per call.",
                ",\"maximumLimit\":100")));

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(CliHarness.IssuedKey()),
            stub,
            "search",
            "github",
            "--limit",
            "101");

        Assert.Equal(111, run.ExitCode);
        Assert.EndsWith(
            "(https://vault.invalid/problems/limit-too-large); the most this endpoint returns is 100 (maximumLimit)\n",
            run.Stderr,
            StringComparison.Ordinal);
        RecordedRequest request = Assert.Single(stub.Requests);
        Assert.Contains("limit=101", request.Uri.Query, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\"100\"")]
    [InlineData("100.5")]
    [InlineData("null")]
    public async Task AMaximumLimitThatIsNotAWholeNumberIsNotRepeated(string maximum)
    {
        StubHandler stub = RouteStub.Serve((
            SearchPath,
            HttpStatusCode.BadRequest,
            RouteStub.Problem(400, "limit-too-large", "Limit too large", "Too many.", $",\"maximumLimit\":{maximum}")));

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(CliHarness.IssuedKey()),
            stub,
            "search",
            "github",
            "--limit=101");

        Assert.Equal(111, run.ExitCode);
        Assert.Contains("Limit too large: Too many.", run.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("maximumLimit", run.Stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-3")]
    public async Task ALimitBelowOneReachesTheServerAndItsRefusalIs111(string limit)
    {
        StubHandler stub = RouteStub.Serve((
            EntriesPath,
            HttpStatusCode.BadRequest,
            RouteStub.Problem(400, "limit-invalid", "Limit invalid", "A limit must be at least 1.")));

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(CliHarness.IssuedKey()),
            stub,
            "list",
            "--vault",
            Personal,
            "--limit",
            limit);

        Assert.Equal(111, run.ExitCode);
        Assert.Contains("(https://vault.invalid/problems/limit-invalid)", run.Stderr, StringComparison.Ordinal);
        RecordedRequest request = Assert.Single(stub.Requests);
        Assert.Equal($"?vaultId={Personal}&limit={limit}", request.Uri.Query);
    }

    [Fact]
    public async Task ListWithoutAVaultReachesTheServerAndItsRefusalIs111()
    {
        StubHandler stub = RouteStub.Serve((
            EntriesPath,
            HttpStatusCode.BadRequest,
            RouteStub.Problem(400, "vault-id-required", "Vault required", "Name the vault to list with a vaultId query parameter.")));

        CliRun run = await CliHarness.RunAsync(CliHarness.Environment(CliHarness.IssuedKey()), stub, "list");

        Assert.Equal(111, run.ExitCode);
        Assert.Contains("(https://vault.invalid/problems/vault-id-required)", run.Stderr, StringComparison.Ordinal);
        RecordedRequest request = Assert.Single(stub.Requests);
        Assert.Equal(string.Empty, request.Uri.Query);
    }

    /// <summary>
    /// A 404 and an empty result are told apart by the exit code alone: the
    /// first is absent with nothing on stdout, the second is success with an
    /// empty item list.
    /// </summary>
    [Fact]
    public async Task A404IsAbsentAndAnEmptyResultIsSuccess()
    {
        StubHandler missing = RouteStub.Serve((
            EntriesPath,
            HttpStatusCode.NotFound,
            RouteStub.Problem(404, "not-found", "Not found", "No such vault.")));
        StubHandler empty = RouteStub.Serve((EntriesPath, HttpStatusCode.OK, EmptyBounded));

        CliRun absent = await CliHarness.RunAsync(
            CliHarness.Environment(CliHarness.IssuedKey()),
            missing,
            "list",
            "--vault",
            Personal);
        CliRun none = await CliHarness.RunAsync(
            CliHarness.Environment(CliHarness.IssuedKey()),
            empty,
            "list",
            "--vault",
            Personal);

        Assert.Equal(106, absent.ExitCode);
        Assert.Empty(absent.Stdout);
        Assert.Equal(0, none.ExitCode);
        Assert.Equal("{\"items\":[],\"limit\":25,\"truncated\":false}\n", none.StdoutText);
    }

    [Fact]
    public async Task AnEmptyResultHasATableToo()
    {
        StubHandler empty = RouteStub.Serve((EntriesPath, HttpStatusCode.OK, EmptyBounded));

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(CliHarness.IssuedKey()),
            empty,
            "list",
            "--vault",
            Personal,
            "--table");

        Assert.Equal("ID  TEMPLATE  TITLE\n(no entries)\n", run.StdoutText);
    }

    /// <summary>
    /// A container name is matched exactly against the listing: none is
    /// absent, several is ambiguous, and either stops the run after the
    /// listing alone. The diagnostic says how many and never repeats the name.
    /// </summary>
    [Theory]
    [InlineData("list", "--vault", "Nope", 106, "no vault the agent key can see has that name")]
    [InlineData("list", "--vault", "personal", 106, "no vault the agent key can see has that name")]
    [InlineData("list", "--vault", "Personal ", 106, "no vault the agent key can see has that name")]
    [InlineData("list", "--vault", "Dup", 107, "2 vaults the agent key can see have that name")]
    [InlineData("search", "--vault", "Dup", 107, "2 vaults the agent key can see have that name")]
    [InlineData("search", "--collection", "Work", 107, "2 collections the agent key can see have that name")]
    [InlineData("search", "--collection", "Wor", 106, "no collection the agent key can see has that name")]
    public async Task AContainerNameMatchingNoneOrSeveralStopsAfterTheListing(
        string command,
        string option,
        string name,
        int code,
        string message)
    {
        StubHandler stub = Server();
        string[] arguments = command == "list" ? ["list", option, name] : ["search", "github", option, name];

        CliRun run = await CliHarness.RunAsync(CliHarness.Environment(CliHarness.IssuedKey()), stub, arguments);

        Assert.Equal(code, run.ExitCode);
        Assert.Equal($"vault: {message}\n", run.Stderr);
        RecordedRequest request = Assert.Single(stub.Requests);
        Assert.Equal(VaultsPath, request.Uri.AbsolutePath);
    }

    [Fact]
    public async Task ACollectionNameIsLookedForInTheNamedVault()
    {
        StubHandler stub = Server();

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(CliHarness.IssuedKey()),
            stub,
            "list",
            "--vault",
            "Shared",
            "--collection",
            "Work");

        Assert.Equal(0, run.ExitCode);
        Assert.Collection(
            stub.Requests,
            request => Assert.Equal(VaultsPath, request.Uri.AbsolutePath),
            request => Assert.Equal($"?vaultId={Shared}&collectionId={SharedWork}", request.Uri.Query));
    }

    [Fact]
    public async Task ACollectionNameIsNotLookedForInAVaultTheIdNamesWhenTheKeyCannotSeeIt()
    {
        StubHandler stub = Server();

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(CliHarness.IssuedKey()),
            stub,
            "list",
            "--vault",
            Dup1,
            "--collection",
            "Work");

        Assert.Equal(106, run.ExitCode);
        Assert.Single(stub.Requests);
    }

    /// <summary>
    /// An id is taken as one, without the listing, in either option and in
    /// either hex case.
    /// </summary>
    [Fact]
    public async Task IdsAreAcceptedWithoutTheListing()
    {
        StubHandler stub = Server();

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(CliHarness.IssuedKey()),
            stub,
            "search",
            "github",
            "--vault",
            Personal.ToUpperInvariant(),
            "--collection",
            PersonalWork,
            "--limit",
            "2");

        Assert.Equal(0, run.ExitCode);
        RecordedRequest request = Assert.Single(stub.Requests);
        Assert.Equal(SearchPath, request.Uri.AbsolutePath);
        Assert.Equal($"?query=github&vaultId={Personal}&collectionId={PersonalWork}&limit=2", request.Uri.Query);
    }

    /// <summary>
    /// The query travels as one escaped query parameter, so a slash, an
    /// ampersand, or a question mark in it cannot change the path or add a
    /// parameter.
    /// </summary>
    [Fact]
    public async Task TheQueryIsOneEscapedQueryParameter()
    {
        StubHandler stub = Server();

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(CliHarness.IssuedKey()),
            stub,
            "search",
            "--",
            "-a/b c&vaultId=x?é+%");

        Assert.Equal(0, run.ExitCode);
        RecordedRequest request = Assert.Single(stub.Requests);
        Assert.Equal(SearchPath, request.Uri.AbsolutePath);
        Assert.Equal("?query=-a%2Fb%20c%26vaultId%3Dx%3F%C3%A9%2B%25", request.Uri.Query);
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("\t ")]
    public async Task AnEmptyQueryExits100WithNoRequest(string query)
    {
        StubHandler stub = Server();

        CliRun run = await CliHarness.RunAsync(CliHarness.Environment(CliHarness.IssuedKey()), stub, "search", query);

        Assert.Equal(100, run.ExitCode);
        Assert.Equal("vault: the query is empty\n", run.Stderr);
        Assert.Empty(stub.Requests);
    }

    /// <summary>
    /// Search answers a query over 200 characters, once trimmed, with an
    /// empty result, so the CLI refuses it rather than report nothing found.
    /// 200 is sent, and surrounding spaces do not count, as the server does
    /// not count them.
    /// </summary>
    [Theory]
    [InlineData(200, "", true)]
    [InlineData(200, "   ", true)]
    [InlineData(201, "", false)]
    public async Task AQueryOverTheSearchMaximumExits100WithNoRequest(int length, string padding, bool sent)
    {
        StubHandler stub = Server();
        string query = padding + new string('q', length) + padding;

        CliRun run = await CliHarness.RunAsync(CliHarness.Environment(CliHarness.IssuedKey()), stub, "search", query);

        Assert.Equal(sent ? 0 : 100, run.ExitCode);
        Assert.Equal(sent ? 1 : 0, stub.Requests.Count);
        Assert.DoesNotContain("qqq", run.Stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("vaults", "--complete")]
    [InlineData("vaults", "--limit", "5")]
    [InlineData("vaults", "--vault", "Personal")]
    [InlineData("list", "--totp")]
    [InlineData("list", "--newline")]
    [InlineData("search", "q", "--totp")]
    [InlineData("get", "x/y", "--json")]
    [InlineData("get", "x/y", "--complete")]
    [InlineData("list", "--json", "--table")]
    [InlineData("list", "--json", "--json")]
    [InlineData("list", "--limit", "ten")]
    [InlineData("list", "--limit", "")]
    [InlineData("list", "--limit", "1.5")]
    [InlineData("list", "--limit", "99999999999")]
    [InlineData("list", "--vault", "")]
    [InlineData("list", "--vault", "  ")]
    [InlineData("list", "--collection=")]
    [InlineData("list", "--complete=yes")]
    [InlineData("list", "extra")]
    [InlineData("vaults", "extra")]
    [InlineData("search")]
    [InlineData("search", "a", "b")]
    public async Task AMisusedOptionOrArgumentExits100WithNoRequest(params string[] arguments)
    {
        await AssertRefused(arguments);
    }

    /// <summary>
    /// A whole number the 32-bit limit cannot hold is said to be out of
    /// range, not to be no number; 2147483647 is the last that is sent.
    /// </summary>
    [Theory]
    [InlineData("2147483647", "?vaultId=11111111-1111-4111-8111-111111111111&limit=2147483647", null)]
    [InlineData("+5", "?vaultId=11111111-1111-4111-8111-111111111111&limit=5", null)]
    [InlineData("2147483648", null, "--limit is out of range")]
    [InlineData("-2147483649", null, "--limit is out of range")]
    [InlineData("5x", null, "--limit needs a whole number")]
    public async Task ALimitIsSentAsTheWholeNumberItNamesOrRefusedForWhatItIs(string limit, string? query, string? refusal)
    {
        StubHandler stub = Server();

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(CliHarness.IssuedKey()),
            stub,
            "list",
            "--vault",
            Personal,
            "--limit",
            limit);

        if (refusal is null)
        {
            Assert.Equal(0, run.ExitCode);
            Assert.Equal(query, Assert.Single(stub.Requests).Uri.Query);
        }
        else
        {
            Assert.Equal(100, run.ExitCode);
            Assert.StartsWith($"vault: {refusal}; usage: vault list ", run.Stderr, StringComparison.Ordinal);
            Assert.Empty(stub.Requests);
        }
    }

    private static async Task AssertRefused(string[] arguments)
    {
        StubHandler stub = Server();

        CliRun run = await CliHarness.RunAsync(CliHarness.Environment(CliHarness.IssuedKey()), stub, arguments);

        Assert.Equal(100, run.ExitCode);
        Assert.Contains("usage: vault ", run.Stderr, StringComparison.Ordinal);
        Assert.Empty(stub.Requests);
    }

    [Fact]
    public async Task NoDiscoveryRequestAsksForReveal()
    {
        StubHandler stub = Server();

        await CliHarness.RunAsync(CliHarness.Environment(CliHarness.IssuedKey()), stub, "vaults");
        await CliHarness.RunAsync(CliHarness.Environment(CliHarness.IssuedKey()), stub, "list", "--vault", "Personal");
        await CliHarness.RunAsync(CliHarness.Environment(CliHarness.IssuedKey()), stub, "search", "x", "--vault", "Shared");

        Assert.Equal(5, stub.Requests.Count);
        Assert.All(stub.Requests, request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.DoesNotContain("reveal", request.Uri.Query, StringComparison.OrdinalIgnoreCase);
        });
    }

    /// <summary>
    /// A title is server text, so in the table a control or formatting
    /// character cannot reach the terminal or start a new row.
    /// </summary>
    [Fact]
    public async Task TheTableReplacesControlCharactersInServerText()
    {
        string body =
            $$"""{"items":[{"id":"{{Entry1}}","vaultId":"{{Personal}}","collectionId":null,"template":"WebsiteLogin","title":"a\u001b[31mb\nc‮d"}],"limit":25,"truncated":false}""";
        StubHandler stub = RouteStub.Serve((SearchPath, HttpStatusCode.OK, body));

        CliRun run = await CliHarness.RunAsync(CliHarness.Environment(CliHarness.IssuedKey()), stub, "search", "a", "--table");

        Assert.Equal(
            $"ID                                    TEMPLATE      TITLE\n{Entry1}  WebsiteLogin  a?[31mb?c?d\n",
            run.StdoutText);
    }

    /// <summary>
    /// A response missing a member the output declares, or holding null
    /// where the contract has a value, is not Vault's, 110, rather than output
    /// with a hole in it.
    /// </summary>
    [Theory]
    [InlineData("""{"items":[],"limit":25}""")]
    [InlineData("""{"items":[],"truncated":false}""")]
    [InlineData("""{"items":null,"limit":25,"truncated":false}""")]
    [InlineData("""{"items":[null],"limit":25,"truncated":false}""")]
    [InlineData("""{"items":[{"id":"aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa","vaultId":"11111111-1111-4111-8111-111111111111","collectionId":null,"template":"WebsiteLogin","title":null}],"limit":25,"truncated":false}""")]
    [InlineData("""{"items":[{"id":"aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa","vaultId":"11111111-1111-4111-8111-111111111111","template":"WebsiteLogin","title":"t"}],"limit":25,"truncated":false}""")]
    [InlineData("""{"items":[],"limit":25,"truncated":false,"truncated":true}""")]
    [InlineData("""[]""")]
    public async Task AnIncompleteResponseIs110(string body)
    {
        StubHandler stub = RouteStub.Serve((SearchPath, HttpStatusCode.OK, body));

        CliRun run = await CliHarness.RunAsync(CliHarness.Environment(CliHarness.IssuedKey()), stub, "search", "a");

        Assert.Equal(110, run.ExitCode);
    }

    private static StubHandler Server()
    {
        return RouteStub.Serve(
            (VaultsPath, HttpStatusCode.OK, VaultsBody),
            (EntriesPath, HttpStatusCode.OK, TruncatedEntriesBody),
            (SearchPath, HttpStatusCode.OK, TruncatedHitsBody));
    }
}
