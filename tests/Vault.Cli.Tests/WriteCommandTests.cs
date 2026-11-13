using System.Net;
using System.Text;

namespace Vault.Cli.Tests;

/// <summary>
/// <c>vault create</c>, <c>vault set</c>, <c>vault unset</c>, and
/// <c>vault delete</c> against a fake REST v1 server: what each sends, that a
/// value only ever comes from stdin or the server's generator, that every
/// field a write does not change is kept by id without its value, the
/// <c>If-Match</c> and <c>Idempotency-Key</c> headers, the 412 retry and its
/// cap, and that no value ever reaches stdout or stderr.
/// </summary>
public sealed class WriteCommandTests
{
    private const string Vault = "11111111-1111-4111-8111-111111111111";

    private const string Other = "22222222-2222-4222-8222-222222222222";

    private const string Copilot = "33333333-3333-4333-8333-333333333333";

    private const string NewEntry = "44444444-4444-4444-8444-444444444444";

    private const string TitleId = "a0000000-0000-4000-8000-000000000001";

    private const string UsernameId = "a0000000-0000-4000-8000-000000000002";

    private const string PasswordId = "a0000000-0000-4000-8000-000000000003";

    private const string CustomId = "a0000000-0000-4000-8000-000000000004";

    private const string Time = "2026-11-13T09:30:00+00:00";

    private const string VaultsPath = "/api/v1/vaults";

    private const string EntriesPath = "/api/v1/entries";

    private const string SearchPath = "/api/v1/entries/search";

    private const string Secret = "S3CRET-VALUE-written-from-stdin-0042";

    private const string Generated = "GENERATED-VALUE-the-server-chose-9931";

    private const string VaultsBody =
        $$"""
        {"items":[
          {"id":"{{Vault}}","name":"Personal","createdAtUtc":"{{Time}}","updatedAtUtc":"{{Time}}","collections":[]},
          {"id":"{{Other}}","name":"Agents","createdAtUtc":"{{Time}}","updatedAtUtc":"{{Time}}",
           "collections":[{"id":"{{Copilot}}","vaultId":"{{Other}}","name":"copilot","createdAtUtc":"{{Time}}","updatedAtUtc":"{{Time}}"}]}
        ]}
        """;

    /// <summary><see cref="CliHarness.EntryId"/>, as a constant an attribute can name.</summary>
    private const string Entry = "3f2a8c1e-5b7d-4e9f-a0c1-2d3e4f5a6b7c";

    private const string EntryPath = $"/api/v1/entries/{Entry}";

    private readonly string key = CliHarness.IssuedKey();

    // create

    [Fact]
    public async Task CreateSendsTheTitleAndTheStdinFieldsWithAFreshIdempotencyKeyAndPrintsTheIdAndVersion()
    {
        WriteServer server = Created();

        CliRun run = await Run(
            server,
            $$"""{"fields":[{"name":"Username","value":"deploy"},{"name":"Password","value":"{{Secret}}","sensitive":true}]}""",
            "create", "--vault", Vault, "--template", "WebsiteLogin", "--title", "Build server", "--stdin");

        Assert.Equal(0, run.ExitCode);
        Assert.Equal($"{{\"id\":\"{NewEntry}\",\"version\":1}}\n", run.StdoutText);
        SeenRequest post = Assert.Single(server.Requests);
        Assert.Equal(HttpMethod.Post, post.Method);
        Assert.Equal(EntriesPath, post.PathAndQuery);
        Assert.Equal("application/json", post.ContentType);
        Assert.Null(post.IfMatch);
        Assert.True(Guid.TryParseExact(post.IdempotencyKey, "D", out _));
        Assert.Equal(
            $$"""{"vaultId":"{{Vault}}","template":"WebsiteLogin","fields":[{"name":"Title","value":"Build server"},"""
                + $$"""{"name":"Username","value":"deploy"},{"name":"Password","value":"{{Secret}}","sensitive":true}]}""",
            post.Body);
        AssertNoValue(run, Secret);
    }

    [Fact]
    public async Task EachCreateSendsItsOwnIdempotencyKey()
    {
        WriteServer server = Created();
        string[] arguments = ["create", "--vault", Vault, "--template", "SecureNote", "--title", "Note"];

        Assert.Equal(0, (await Run(server, null, arguments)).ExitCode);
        Assert.Equal(0, (await Run(server, null, arguments)).ExitCode);

        Assert.Equal(2, server.Requests.Select(request => request.IdempotencyKey).Distinct().Count());
    }

    /// <summary>
    /// The generated value comes back once, on the create's 201, and the CLI
    /// prints only the id and the version. Each constraint is sent beside the
    /// flag, as given.
    /// </summary>
    [Fact]
    public async Task AGeneratingCreateSendsTheFlagAndItsConstraintsAndNeverPrintsTheGeneratedValue()
    {
        WriteServer server = new WriteServer()
            .On(HttpMethod.Get, VaultsPath, WriteServer.Json(HttpStatusCode.OK, VaultsBody))
            .On(HttpMethod.Post, EntriesPath, WriteServer.Json(
                HttpStatusCode.Created,
                $$"""{"id":"{{NewEntry}}","version":1,"generatedValue":"{{Generated}}"}"""));

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            _ => server,
            null,
            null,
            null,
            null,
            [
                "create", "--collection", "copilot", "--template", "WebsiteLogin", "--title", "example.com",
                "--generate", "--style", "Characters", "--length", "24", "--word-count", "5",
                "--character-sets", "Lowercase, Uppercase,Digits", "--avoid-ambiguous",
            ],
            stdin: new UnreadableStdin());

        Assert.Equal(0, run.ExitCode);
        Assert.Equal($"{{\"id\":\"{NewEntry}\",\"version\":1}}\n", run.StdoutText);
        AssertNoValue(run, Generated);
        SeenRequest post = server.Requests[^1];
        Assert.Equal(
            $$"""{"vaultId":"{{Other}}","collectionId":"{{Copilot}}","template":"WebsiteLogin","fields":[{"name":"Title","value":"example.com"}],"generateSecret":true,"style":"Characters","length":24,"wordCount":5,"characterSets":["Lowercase","Uppercase","Digits"],"avoidAmbiguous":true}""",
            post.Body);
    }

    /// <summary>
    /// <c>--collection</c> alone finds its vault in the container listing,
    /// by name or by id; <c>--vault</c> alone creates at the top of the vault.
    /// </summary>
    [Theory]
    [InlineData("--collection", "copilot", Other, Copilot)]
    [InlineData("--collection", Copilot, Other, Copilot)]
    [InlineData("--vault", "Personal", Vault, null)]
    public async Task TheContainersResolveToTheVaultAndCollectionTheCreateNames(
        string option,
        string value,
        string vaultId,
        string? collectionId)
    {
        WriteServer server = Created();

        CliRun run = await Run(server, null, "create", option, value, "--template", "SecureNote", "--title", "Note");

        Assert.Equal(0, run.ExitCode);
        string body = server.Requests[^1].Body!;
        Assert.StartsWith(
            collectionId is null
                ? $$"""{"vaultId":"{{vaultId}}","template":"""
                : $$"""{"vaultId":"{{vaultId}}","collectionId":"{{collectionId}}","template":""",
            body,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--collection", "nothing", 106)]
    [InlineData("--collection", "55555555-5555-4555-8555-555555555555", 106)]
    [InlineData("--vault", "nothing", 106)]
    public async Task AContainerTheKeyCannotSeeIsAbsentAndNothingIsCreated(string option, string value, int expected)
    {
        WriteServer server = Created();

        CliRun run = await Run(server, null, "create", option, value, "--template", "SecureNote", "--title", "Note");

        Assert.Equal(expected, run.ExitCode);
        Assert.DoesNotContain(server.Requests, request => request.Method == HttpMethod.Post);
    }

    /// <summary>
    /// <c>--generate</c> needs no constraint: alone it sends the flag and
    /// nothing else, and the server generates with the owner's stored
    /// preference.
    /// </summary>
    [Fact]
    public async Task GenerateAloneSendsTheFlagAndNoConstraint()
    {
        WriteServer server = Created();

        CliRun run = await Run(
            server,
            """{"fields":[{"name":"Username","value":"deploy"}]}""",
            "create", "--vault", Vault, "--template", "WebsiteLogin", "--title", "T", "--generate", "--stdin");

        Assert.Equal(0, run.ExitCode);
        SeenRequest post = Assert.Single(server.Requests, request => request.Method == HttpMethod.Post);
        Assert.Contains("\"generateSecret\":true", post.Body, StringComparison.Ordinal);
        Assert.All(
            ["style", "length", "wordCount", "characterSets", "avoidAmbiguous"],
            member => Assert.DoesNotContain($"\"{member}\"", post.Body, StringComparison.Ordinal));
    }

    /// <summary>
    /// <c>--vault</c> and <c>--collection</c> together, each by name or by
    /// id, send both: the collection is looked for in that vault.
    /// </summary>
    [Theory]
    [InlineData("Agents", "copilot")]
    [InlineData(Other, "copilot")]
    [InlineData("Agents", Copilot)]
    [InlineData(Other, Copilot)]
    public async Task AVaultAndACollectionTogetherSendBothIds(string vault, string collection)
    {
        WriteServer server = Created();

        CliRun run = await Run(
            server,
            null,
            "create", "--vault", vault, "--collection", collection, "--template", "SecureNote", "--title", "Note");

        Assert.Equal(0, run.ExitCode);
        Assert.StartsWith(
            $$"""{"vaultId":"{{Other}}","collectionId":"{{Copilot}}","template":""",
            server.Requests[^1].Body,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// A collection name is looked for only in the vault given, so a
    /// collection of that name in another vault is absent.
    /// </summary>
    [Theory]
    [InlineData("Personal")]
    [InlineData(Vault)]
    public async Task ACollectionNameFromAnotherVaultIsAbsentAndNothingIsCreated(string vault)
    {
        WriteServer server = Created();

        CliRun run = await Run(
            server,
            null,
            "create", "--vault", vault, "--collection", "copilot", "--template", "SecureNote", "--title", "Note");

        Assert.Equal(106, run.ExitCode);
        Assert.DoesNotContain(server.Requests, request => request.Method == HttpMethod.Post);
    }

    /// <summary>
    /// <c>--collection</c> alone finds its vault by the collection, so a name
    /// two vaults both hold is ambiguous rather than a guess.
    /// </summary>
    [Fact]
    public async Task ACollectionNameInTwoVaultsIsAmbiguousAndNothingIsCreated()
    {
        const string Shared = "55555555-5555-4555-8555-555555555555";
        string listing = VaultsBody.Replace(
            "\"collections\":[]",
            $$"""
            "collections":[{"id":"{{Shared}}","vaultId":"{{Vault}}","name":"copilot","createdAtUtc":"{{Time}}","updatedAtUtc":"{{Time}}"}]
            """,
            StringComparison.Ordinal);
        WriteServer server = new WriteServer()
            .On(HttpMethod.Get, VaultsPath, WriteServer.Json(HttpStatusCode.OK, listing))
            .On(HttpMethod.Post, EntriesPath, WriteServer.Json(
                HttpStatusCode.Created,
                $$"""{"id":"{{NewEntry}}","version":1}"""));

        CliRun run = await Run(
            server,
            null,
            "create", "--collection", "copilot", "--template", "SecureNote", "--title", "Note");

        Assert.Equal(107, run.ExitCode);
        Assert.Contains("2 collections", run.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(server.Requests, request => request.Method == HttpMethod.Post);
    }

    /// <summary>
    /// Stdin that is not the documented shape is refused before any request,
    /// and the diagnostic repeats none of it.
    /// </summary>
    [Theory]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("""{"fields":null}""")]
    [InlineData("""{"fields":[null]}""")]
    [InlineData("""{"fields":[{"name":"Password"}]}""")]
    [InlineData("""{"fields":[{"value":"x"}]}""")]
    [InlineData("""{"fields":[{"name":"Password","value":null}]}""")]
    [InlineData("""{"fields":[{"name":"Password","value":42}]}""")]
    [InlineData("""{"fields":[{"name":"Password","value":"x","sensative":true}]}""")]
    [InlineData("""{"fields":[{"name":"Password","value":"x","existingFieldId":"a0000000-0000-4000-8000-000000000003"}]}""")]
    [InlineData("""{"fields":[{"Name":"Password","value":"x"}]}""")]
    [InlineData("""{"fields":[],"generateSecret":true}""")]
    [InlineData("""{"fields":[{"name":"Password","value":"x","name":"Other"}]}""")]
    public async Task StdinThatIsNotTheCreateShapeIsRefusedBeforeAnyRequest(string stdin)
    {
        WriteServer server = Created();

        CliRun run = await Run(server, stdin, "create", "--vault", Vault, "--template", "WebsiteLogin", "--title", "T", "--stdin");

        Assert.Equal(100, run.ExitCode);
        Assert.Empty(server.Requests);
        Assert.Contains("stdin is not the JSON vault create reads", run.Stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Title")]
    [InlineData("title")]
    [InlineData(" TITLE ")]
    public async Task AFieldNamedLikeTheTitleIsRefusedBecauseTitleGivesIt(string name)
    {
        WriteServer server = Created();

        CliRun run = await Run(
            server,
            $$"""{"fields":[{"name":"{{name}}","value":"x"}]}""",
            "create", "--vault", Vault, "--template", "WebsiteLogin", "--title", "T", "--stdin");

        Assert.Equal(100, run.ExitCode);
        Assert.Contains("--title", run.Stderr, StringComparison.Ordinal);
        Assert.Empty(server.Requests);
    }

    /// <summary>
    /// A field whose name only resembles the title is an ordinary field.
    /// </summary>
    [Fact]
    public async Task AFieldWhoseNameOnlyContainsTitleIsSent()
    {
        WriteServer server = Created();

        CliRun run = await Run(
            server,
            """{"fields":[{"name":"Subtitle","value":"x"}]}""",
            "create", "--vault", Vault, "--template", "SecureNote", "--title", "T", "--stdin");

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("\"name\":\"Subtitle\"", server.Requests[^1].Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("create", "--template", "WebsiteLogin", "--title", "T")]
    [InlineData("create", "--vault", Vault, "--title", "T")]
    [InlineData("create", "--vault", Vault, "--template", "WebsiteLogin")]
    [InlineData("create", "--vault", Vault, "--template", " ", "--title", "T")]
    [InlineData("create", "--vault", Vault, "--template", "WebsiteLogin", "--title", " ")]
    [InlineData("create", "--vault", Vault, "--template", "WebsiteLogin", "--title", "T", "--length", "12")]
    [InlineData("create", "--vault", Vault, "--template", "WebsiteLogin", "--title", "T", "--style", "Words")]
    [InlineData("create", "--vault", Vault, "--template", "WebsiteLogin", "--title", "T", "--word-count", "5")]
    [InlineData("create", "--vault", Vault, "--template", "WebsiteLogin", "--title", "T", "--character-sets", "Digits")]
    [InlineData("create", "--vault", Vault, "--template", "WebsiteLogin", "--title", "T", "--avoid-ambiguous")]
    [InlineData("create", "--vault", Vault, "--template", "WebsiteLogin", "--title", "T", "--generate", "--length", "twelve")]
    [InlineData("create", "--vault", Vault, "--template", "WebsiteLogin", "--title", "T", "--generate", "--style", " ")]
    [InlineData("create", "--vault", Vault, "--template", "WebsiteLogin", "--title", "T", "--generate", "--character-sets", "Digits,,Symbols")]
    [InlineData("create", "--vault", Vault, "--template", "WebsiteLogin", "--title", "T", "--sensitive")]
    [InlineData("create", "--vault", Vault, "--template", "WebsiteLogin", "--title", "T", "--generate=yes")]
    [InlineData("create", "extra", "--vault", Vault, "--template", "WebsiteLogin", "--title", "T")]
    [InlineData("set", $"{Entry}/Password")]
    [InlineData("set", $"{Entry}/Password", "--stdin", "--sensitive", "--plain")]
    [InlineData("set", $"{Entry}/Password", "--stdin", "--totp")]
    [InlineData("set", Entry, "--stdin")]
    [InlineData("set", "--stdin")]
    [InlineData("unset", $"{Entry}/Password", "--stdin")]
    [InlineData("unset", Entry)]
    [InlineData("delete", "a/b/c/d")]
    [InlineData("delete", Entry, "--stdin")]
    [InlineData("delete")]
    public async Task AMalformedWriteCommandLineIsAUsageErrorBeforeAnyRequestOrRead(params string[] arguments)
    {
        WriteServer server = Created();

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            _ => server,
            null,
            null,
            null,
            null,
            arguments,
            stdin: new UnreadableStdin());

        Assert.Equal(100, run.ExitCode);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task ACreateAnsweredWithAnUndocumentedSuccessIs110()
    {
        WriteServer server = new WriteServer().On(
            HttpMethod.Post,
            EntriesPath,
            WriteServer.Json(HttpStatusCode.OK, $$"""{"id":"{{NewEntry}}","version":1}"""));

        CliRun run = await Run(server, null, "create", "--vault", Vault, "--template", "SecureNote", "--title", "T");

        Assert.Equal(110, run.ExitCode);
    }

    [Theory]
    [InlineData(409, "idempotency-key-conflict", 108)]
    [InlineData(409, "quota-exceeded", 108)]
    [InlineData(400, "generation-constraint-out-of-policy", 111)]
    [InlineData(403, "forbidden", 105)]
    [InlineData(413, "payload-too-large", 111)]
    public async Task ACreateTheServerRefusesExitsWithTheStatusCodeAndSaysNothingWasApplied(
        int status,
        string type,
        int expected)
    {
        WriteServer server = new WriteServer().On(HttpMethod.Post, EntriesPath, WriteServer.Problem(status, type));

        CliRun run = await Run(server, null, "create", "--vault", Vault, "--template", "SecureNote", "--title", "T");

        Assert.Equal(expected, run.ExitCode);
        Assert.Contains(type, run.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("may have been applied", run.Stderr, StringComparison.Ordinal);
    }

    /// <summary>
    /// A 412 is 118 by its status alone, even on a create, which sends no
    /// <c>If-Match</c> and is not retried; the line says the write was
    /// refused but not that the entry changed after a read, since none was
    /// made.
    /// </summary>
    [Fact]
    public async Task ACreateAnswered412Exits118AfterOneRequestWithoutClaimingARead()
    {
        WriteServer server = new WriteServer().On(
            HttpMethod.Post,
            EntriesPath,
            WriteServer.Problem(412, "precondition-failed"));

        CliRun run = await Run(server, null, "create", "--vault", Vault, "--template", "SecureNote", "--title", "T");

        Assert.Equal(118, run.ExitCode);
        Assert.Single(server.Requests);
        Assert.Contains("unmet precondition, so the write was refused (HTTP 412)", run.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("after it was read", run.Stderr, StringComparison.Ordinal);
    }

    // set

    /// <summary>
    /// The field is matched as the server matches a name, ignoring case, and
    /// keeps its stored spelling, id, and classification. Every other field
    /// is sent with its id, name, and classification and no value, so the
    /// server keeps what it stores, and no field is read through the field
    /// endpoint.
    /// </summary>
    [Fact]
    public async Task SetChangesTheNamedFieldAndKeepsEveryOtherByIdWithoutItsValue()
    {
        WriteServer server = Revisions(EntryBody(7));

        CliRun run = await Run(server, Secret + "\n", "set", $"{Entry}/ password ", "--stdin");

        Assert.Equal(0, run.ExitCode);
        Assert.Equal($"{{\"id\":\"{Entry}\",\"version\":8}}\n", run.StdoutText);
        Assert.Collection(
            server.Requests,
            read => Assert.Equal((HttpMethod.Get, EntryPath), (read.Method, read.PathAndQuery)),
            write =>
            {
                Assert.Equal((HttpMethod.Put, EntryPath), (write.Method, write.PathAndQuery));
                Assert.Equal("\"7\"", write.IfMatch);
                Assert.Null(write.IdempotencyKey);
                Assert.Equal("application/json", write.ContentType);
                Assert.Equal(
                    """{"template":"WebsiteLogin","fields":["""
                        + Kept("Title", false, TitleId) + ","
                        + Kept("Username", false, UsernameId) + ","
                        + $$"""{"name":"Password","value":"{{Secret}}","sensitive":true,"existingFieldId":"{{PasswordId}}"},"""
                        + Kept("API key", true, CustomId)
                        + "]}",
                    write.Body);
            });
        AssertNoValue(run, Secret);
    }

    [Theory]
    [InlineData(new string[0], true)]
    [InlineData(new[] { "--sensitive" }, true)]
    [InlineData(new[] { "--plain" }, false)]
    public async Task ANewFieldIsAddedSensitiveUnlessPlainIsGiven(string[] options, bool sensitive)
    {
        WriteServer server = Revisions(EntryBody(7));

        CliRun run = await Run(server, Secret, ["set", $"{Entry}/Recovery code", "--stdin", .. options]);

        Assert.Equal(0, run.ExitCode);
        Assert.EndsWith(
            $$"""{{Kept("API key", true, CustomId)}},{"name":"Recovery code","value":"{{Secret}}","sensitive":{{(sensitive ? "true" : "false")}}}]}""",
            server.Requests[^1].Body,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--sensitive", "Username", UsernameId, true)]
    [InlineData("--plain", "API key", CustomId, false)]
    public async Task AnExistingFieldTakesTheClassificationGiven(string option, string field, string id, bool sensitive)
    {
        WriteServer server = Revisions(EntryBody(7));

        CliRun run = await Run(server, Secret, "set", $"{Entry}/{field}", "--stdin", option);

        Assert.Equal(0, run.ExitCode);
        Assert.Contains(
            $$"""{"name":"{{field}}","value":"{{Secret}}","sensitive":{{(sensitive ? "true" : "false")}},"existingFieldId":"{{id}}"}""",
            server.Requests[^1].Body,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// With neither <c>--sensitive</c> nor <c>--plain</c>, an existing field
    /// keeps its stored classification, a standard one included; only a new
    /// field defaults to sensitive.
    /// </summary>
    [Fact]
    public async Task AnExistingStandardFieldStaysStandardWithoutAFlag()
    {
        string entry = EntryBody(7).Replace(
            "\"name\":\"API key\",\"sensitive\":true",
            "\"name\":\"API key\",\"sensitive\":false",
            StringComparison.Ordinal);
        WriteServer server = Revisions(entry);

        CliRun run = await Run(server, Secret, "set", $"{Entry}/API key", "--stdin");

        Assert.Equal(0, run.ExitCode);
        Assert.EndsWith(
            $$"""{"name":"API key","value":"{{Secret}}","sensitive":false,"existingFieldId":"{{CustomId}}"}]}""",
            server.Requests[^1].Body,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// Exactly one trailing line ending is removed, a line feed or a carriage
    /// return and line feed; anything else is the value.
    /// </summary>
    [Theory]
    [InlineData("v", "v")]
    [InlineData("v\n", "v")]
    [InlineData("v\r\n", "v")]
    [InlineData("v\n\n", "v\\n")]
    [InlineData("v\r\n\r\n", "v\\r\\n")]
    [InlineData("v\r", "v\\r")]
    [InlineData("\nv", "\\nv")]
    [InlineData(" v ", " v ")]
    [InlineData("two\nlines\n", "two\\nlines")]
    public async Task StdinLosesExactlyOneTrailingLineEnding(string stdin, string sent)
    {
        WriteServer server = Revisions(EntryBody(7));

        CliRun run = await Run(server, stdin, "set", $"{Entry}/Password", "--stdin");

        Assert.Equal(0, run.ExitCode);
        Assert.Contains($"\"value\":\"{sent}\",", server.Requests[^1].Body, StringComparison.Ordinal);
    }

    /// <summary>
    /// Empty, or only whitespace once one line ending is removed, which the
    /// server would store as an empty value and so clear the field.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("  ")]
    [InlineData("\t")]
    [InlineData("\n\n")]
    [InlineData(" \r\n")]
    [InlineData("\u00a0\u2003")]
    public async Task AnEmptyValueIsRefusedBeforeAnyRequest(string stdin)
    {
        WriteServer server = Revisions(EntryBody(7));

        CliRun run = await Run(server, stdin, "set", $"{Entry}/Password", "--stdin");

        Assert.Equal(100, run.ExitCode);
        Assert.Contains("stdin is empty", run.Stderr, StringComparison.Ordinal);
        Assert.Empty(server.Requests);
    }

    /// <summary>
    /// 64 KiB is the most stdin may hold: the last size accepted and the first
    /// refused.
    /// </summary>
    [Theory]
    [InlineData(StdinInput.MaximumBytes, 0)]
    [InlineData(StdinInput.MaximumBytes + 1, 100)]
    [InlineData(StdinInput.MaximumBytes * 4, 100)]
    public async Task StdinIsBoundedAt64KiB(int length, int expected)
    {
        WriteServer server = Revisions(EntryBody(7));

        CliRun run = await RunBytes(server, Encoding.ASCII.GetBytes(new string('c', length)), "set", $"{Entry}/Certificate", "--stdin");

        Assert.Equal(expected, run.ExitCode);
        if (expected == 0)
        {
            Assert.Contains(new string('c', length), server.Requests[^1].Body, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("64 KiB", run.Stderr, StringComparison.Ordinal);
            Assert.Empty(server.Requests);
        }
    }

    [Fact]
    public async Task StdinThatIsNotUtf8IsRefusedBeforeAnyRequest()
    {
        WriteServer server = Revisions(EntryBody(7));

        CliRun run = await RunBytes(server, [0x63, 0x61, 0x66, 0xE9], "set", $"{Entry}/Password", "--stdin");

        Assert.Equal(100, run.ExitCode);
        Assert.Contains("not UTF-8", run.Stderr, StringComparison.Ordinal);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task UnicodeOnStdinIsSentAsItIs()
    {
        WriteServer server = Revisions(EntryBody(7));

        CliRun run = await Run(server, "café 🔑\n", "set", $"{Entry}/Password", "--stdin");

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("\"value\":\"caf\\u00E9 \\uD83D\\uDD11\",", server.Requests[^1].Body, StringComparison.Ordinal);
    }

    /// <summary>
    /// A terminal on stdin is refused without reading it: a typed value would
    /// echo, and an unattended run would hang waiting for one.
    /// </summary>
    [Theory]
    [InlineData("set", $"{Entry}/Password", "--stdin")]
    [InlineData("create", "--vault", Vault, "--template", "SecureNote", "--title", "T", "--stdin")]
    public async Task AStdinThatIsATerminalIsRefusedWithoutBeingRead(params string[] arguments)
    {
        WriteServer server = Revisions(EntryBody(7));

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            _ => server,
            null,
            null,
            null,
            null,
            arguments,
            stdin: new UnreadableStdin(),
            stdinIsTerminal: true);

        Assert.Equal(100, run.ExitCode);
        Assert.Contains("stdin is a terminal", run.Stderr, StringComparison.Ordinal);
        Assert.Empty(server.Requests);
    }

    /// <summary>
    /// A 412 means the entry changed after the read and nothing was written.
    /// The write is built again from a fresh read, with the new version.
    /// </summary>
    [Fact]
    public async Task A412IsRetriedFromAFreshReadWithTheNewVersion()
    {
        WriteServer server = new WriteServer()
            .On(
                HttpMethod.Get,
                EntryPath,
                WriteServer.Json(HttpStatusCode.OK, EntryBody(7)),
                WriteServer.Json(HttpStatusCode.OK, EntryBody(9)))
            .On(
                HttpMethod.Put,
                EntryPath,
                WriteServer.Problem(412, "version-conflict"),
                WriteServer.Json(HttpStatusCode.OK, $$"""{"id":"{{Entry}}","version":10}"""));

        CliRun run = await Run(server, Secret, "set", $"{Entry}/Password", "--stdin");

        Assert.Equal(0, run.ExitCode);
        Assert.Equal($"{{\"id\":\"{Entry}\",\"version\":10}}\n", run.StdoutText);
        Assert.Equal(
            ["GET ", "PUT \"7\"", "GET ", "PUT \"9\""],
            server.Requests.Select(request => $"{request.Method} {request.IfMatch}"));
    }

    [Theory]
    [InlineData("set", $"{Entry}/Password", "--stdin")]
    [InlineData("unset", $"{Entry}/Username")]
    [InlineData("delete", Entry)]
    public async Task AThird412Exits118AfterThreeAttemptsAndPrintsNothing(params string[] arguments)
    {
        WriteServer server = new WriteServer()
            .On(HttpMethod.Get, EntryPath, WriteServer.Json(HttpStatusCode.OK, EntryBody(7)))
            .On(HttpMethod.Put, EntryPath, WriteServer.Problem(412, "version-conflict"))
            .On(HttpMethod.Delete, EntryPath, WriteServer.Problem(412, "version-conflict"));

        CliRun run = await Run(server, Secret, arguments);

        Assert.Equal(118, run.ExitCode);
        Assert.Contains("the entry changed after it was read, so the write was refused", run.Stderr, StringComparison.Ordinal);
        Assert.Contains("changed again on each of 3 attempts, and nothing was written", run.Stderr, StringComparison.Ordinal);
        Assert.Contains("(HTTP 412)", run.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("may have been applied", run.Stderr, StringComparison.Ordinal);
        Assert.Equal(6, server.Requests.Count);
        Assert.Equal(3, server.Requests.Count(request => request.Method != HttpMethod.Get));
    }

    [Theory]
    [InlineData(409, "conflict", 108)]
    [InlineData(428, "precondition-required", 108)]
    [InlineData(400, "invalid-request", 111)]
    [InlineData(403, "forbidden", 105)]
    [InlineData(404, "not-found", 106)]
    public async Task AnyOtherRefusalOfTheWriteIsNotRetried(int status, string type, int expected)
    {
        WriteServer server = new WriteServer()
            .On(HttpMethod.Get, EntryPath, WriteServer.Json(HttpStatusCode.OK, EntryBody(7)))
            .On(HttpMethod.Put, EntryPath, WriteServer.Problem(status, type));

        CliRun run = await Run(server, Secret, "set", $"{Entry}/Password", "--stdin");

        Assert.Equal(expected, run.ExitCode);
        Assert.Equal(2, server.Requests.Count);
        Assert.DoesNotContain("may have been applied", run.Stderr, StringComparison.Ordinal);
    }

    /// <summary>
    /// Once a write is sent, a failure that does not settle whether the
    /// server applied it says that it may have been; a refusal before the
    /// write does not.
    /// </summary>
    [Theory]
    [InlineData(true, 102)]
    [InlineData(false, 110)]
    public async Task AWriteWhoseOutcomeIsUnknownSaysItMayHaveBeenApplied(bool connectionFails, int expected)
    {
        WriteServer server = new WriteServer()
            .On(HttpMethod.Get, EntryPath, WriteServer.Json(HttpStatusCode.OK, EntryBody(7)))
            .On(
                HttpMethod.Put,
                EntryPath,
                (_, _) => connectionFails
                    ? throw new HttpRequestException(HttpRequestError.ConnectionError, "reset")
                    : Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)));

        CliRun run = await Run(server, Secret, "set", $"{Entry}/Password", "--stdin");

        Assert.Equal(expected, run.ExitCode);
        Assert.EndsWith("; the write may have been applied, so check before retrying it\n", run.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFailedReadBeforeTheWriteDoesNotSayTheWriteMayHaveBeenApplied()
    {
        WriteServer server = new WriteServer().On(HttpMethod.Get, EntryPath, WriteServer.Empty(HttpStatusCode.BadGateway));

        CliRun run = await Run(server, Secret, "set", $"{Entry}/Password", "--stdin");

        Assert.Equal(110, run.ExitCode);
        Assert.DoesNotContain("may have been applied", run.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnInterruptWhileTheWriteIsInFlightExits115AndSaysItMayHaveBeenApplied()
    {
        using CliInterrupt interrupt = new();
        WriteServer server = new WriteServer()
            .On(HttpMethod.Get, EntryPath, WriteServer.Json(HttpStatusCode.OK, EntryBody(7)))
            .On(HttpMethod.Put, EntryPath, async (_, cancellationToken) =>
            {
                interrupt.Raise();
                await Task.Delay(Timeout.Infinite, cancellationToken);
                throw new InvalidOperationException("unreachable");
            });

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            _ => server,
            null,
            interrupt,
            null,
            null,
            ["set", $"{Entry}/Password", "--stdin"],
            stdin: new MemoryStream(Encoding.UTF8.GetBytes(Secret)));

        Assert.Equal(115, run.ExitCode);
        Assert.Equal(
            "vault: interrupted while a write was in flight; the write may have been applied, so check before retrying it\n",
            run.Stderr);
    }

    [Fact]
    public async Task AnInterruptBeforeTheWriteSaysNothingWasWritten()
    {
        using CliInterrupt interrupt = new();
        WriteServer server = new WriteServer().On(HttpMethod.Get, EntryPath, async (_, cancellationToken) =>
        {
            interrupt.Raise();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        });

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            _ => server,
            null,
            interrupt,
            null,
            null,
            ["set", $"{Entry}/Password", "--stdin"],
            stdin: new MemoryStream(Encoding.UTF8.GetBytes(Secret)));

        Assert.Equal(115, run.ExitCode);
        Assert.Equal("vault: interrupted before the value was written\n", run.Stderr);
        Assert.DoesNotContain(server.Requests, request => request.Method == HttpMethod.Put);
    }

    /// <summary>
    /// The name form resolves as <c>vault get</c> does, then the write reads
    /// the entry it resolved.
    /// </summary>
    [Fact]
    public async Task SetResolvesANameReferenceBeforeItReads()
    {
        WriteServer server = Revisions(EntryBody(7))
            .On(HttpMethod.Get, VaultsPath, WriteServer.Json(HttpStatusCode.OK, VaultsBody))
            .On(HttpMethod.Get, SearchPath, WriteServer.Json(
                HttpStatusCode.OK,
                $$"""{"items":[{"id":"{{Entry}}","vaultId":"{{Other}}","collectionId":"{{Copilot}}","template":"WebsiteLogin","title":"example.com"}],"limit":100,"truncated":false}"""));

        CliRun run = await Run(server, Secret, "set", "Agents/copilot/example.com/Password", "--stdin");

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(
            [VaultsPath, SearchPath, EntryPath, EntryPath, EntryPath],
            server.Requests.Select(request => request.PathAndQuery.Split('?')[0]));
        Assert.Equal(HttpMethod.Put, server.Requests[^1].Method);
    }

    [Fact]
    public async Task ARevisionReadMissingAMemberIs110AndNothingIsWritten()
    {
        WriteServer server = Revisions(
            $$"""{"id":"{{Entry}}","template":"WebsiteLogin","fields":[]}""");

        CliRun run = await Run(server, Secret, "set", $"{Entry}/Password", "--stdin");

        Assert.Equal(110, run.ExitCode);
        Assert.Single(server.Requests);
    }

    // unset

    [Fact]
    public async Task UnsetDropsTheNamedFieldAndKeepsEveryOtherByIdWithoutItsValue()
    {
        WriteServer server = Revisions(EntryBody(7));

        CliRun run = await Run(server, null, "unset", $"{Entry}/api KEY");

        Assert.Equal(0, run.ExitCode);
        Assert.Equal($"{{\"id\":\"{Entry}\",\"version\":8}}\n", run.StdoutText);
        SeenRequest write = server.Requests[^1];
        Assert.Equal("\"7\"", write.IfMatch);
        Assert.Equal(
            """{"template":"WebsiteLogin","fields":["""
                + Kept("Title", false, TitleId) + ","
                + Kept("Username", false, UsernameId) + ","
                + Kept("Password", true, PasswordId)
                + "]}",
            write.Body);
    }

    [Fact]
    public async Task UnsettingAFieldTheEntryDoesNotHaveIsAbsentAndWritesNothing()
    {
        WriteServer server = Revisions(EntryBody(7));

        CliRun run = await Run(server, null, "unset", $"{Entry}/Nothing");

        Assert.Equal(106, run.ExitCode);
        Assert.Contains("no field with that name", run.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("Nothing", run.Stderr, StringComparison.Ordinal);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task AnEntryWithTwoFieldsOfTheSameNameIs110AndNothingIsWritten()
    {
        WriteServer server = Revisions(
            $$"""{"id":"{{Entry}}","template":"SecureNote","version":3,"fields":[{"id":"{{TitleId}}","name":"Key","sensitive":true,"value":null},{"id":"{{CustomId}}","name":"key ","sensitive":true,"value":null}]}""");

        CliRun run = await Run(server, null, "unset", $"{Entry}/KEY");

        Assert.Equal(110, run.ExitCode);
        Assert.Single(server.Requests);
    }

    // delete

    [Fact]
    public async Task DeleteSendsTheVersionReadAndReportsTheEntryParked()
    {
        WriteServer server = Revisions(EntryBody(7))
            .On(HttpMethod.Delete, EntryPath, WriteServer.Empty(HttpStatusCode.NoContent));

        CliRun run = await Run(server, null, "delete", Entry);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal($"{{\"id\":\"{Entry}\",\"parked\":true}}\n", run.StdoutText);
        SeenRequest delete = server.Requests[^1];
        Assert.Equal(HttpMethod.Delete, delete.Method);
        Assert.Equal("\"7\"", delete.IfMatch);
        Assert.Null(delete.Body);
        Assert.Null(delete.IdempotencyKey);
    }

    [Fact]
    public async Task DeleteResolvesAnEntryByName()
    {
        WriteServer server = Revisions(EntryBody(7))
            .On(HttpMethod.Delete, EntryPath, WriteServer.Empty(HttpStatusCode.NoContent))
            .On(HttpMethod.Get, VaultsPath, WriteServer.Json(HttpStatusCode.OK, VaultsBody))
            .On(HttpMethod.Get, SearchPath, WriteServer.Json(
                HttpStatusCode.OK,
                $$"""{"items":[{"id":"{{Entry}}","vaultId":"{{Other}}","collectionId":"{{Copilot}}","template":"WebsiteLogin","title":"example.com"}],"limit":100,"truncated":false}"""));

        CliRun run = await Run(server, null, "delete", "Agents/copilot/example.com");

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(HttpMethod.Delete, server.Requests[^1].Method);
    }

    [Fact]
    public async Task ADeleteAnsweredWith200InsteadOf204Is110()
    {
        WriteServer server = Revisions(EntryBody(7))
            .On(HttpMethod.Delete, EntryPath, WriteServer.Json(HttpStatusCode.OK, "{}"));

        CliRun run = await Run(server, null, "delete", Entry);

        Assert.Equal(110, run.ExitCode);
        Assert.EndsWith("; the write may have been applied, so check before retrying it\n", run.Stderr, StringComparison.Ordinal);
    }

    /// <summary>
    /// A stdout that fails after a write succeeded exits 117 and says the
    /// write was applied, so the script does not run it again.
    /// </summary>
    [Fact]
    public async Task AStdoutThatFailsAfterTheWriteSaysTheWriteWasApplied()
    {
        using CliInterrupt interrupt = new();
        (int exitCode, string stderr) = await CliHarness.RunWithStdoutAsync(
            CliHarness.Environment(key),
            Created(),
            new FailingStdout(),
            interrupt,
            "create", "--vault", Vault, "--template", "SecureNote", "--title", "T");

        Assert.Equal(117, exitCode);
        Assert.EndsWith("; the write itself was applied\n", stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("set", $"{Entry}/Password", "--stdin")]
    [InlineData("create", "--vault", Vault, "--template", "SecureNote", "--title", "T", "--stdin")]
    public async Task StdinThatStartsWithAByteOrderMarkIsRefusedBeforeAnyRequest(params string[] arguments)
    {
        WriteServer server = Created();

        CliRun run = await RunBytes(server, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("""{"fields":[]}""")], arguments);

        Assert.Equal(100, run.ExitCode);
        Assert.Contains("byte order mark", run.Stderr, StringComparison.Ordinal);
        Assert.Empty(server.Requests);
    }

    /// <summary>
    /// A byte order mark anywhere but the start is part of the value.
    /// </summary>
    [Fact]
    public async Task AByteOrderMarkAfterTheStartIsPartOfTheValue()
    {
        WriteServer server = Revisions(EntryBody(7));

        CliRun run = await RunBytes(server, [0x61, 0xEF, 0xBB, 0xBF], "set", $"{Entry}/Password", "--stdin");

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("\"value\":\"a\\uFEFF\",", server.Requests[^1].Body, StringComparison.Ordinal);
    }

    /// <summary>
    /// The console's stdin ignores cancellation, so an interrupt while a
    /// writer holds stdin open and idle must abandon the read rather than
    /// wait for the writer.
    /// </summary>
    [Fact]
    public async Task AnInterruptWhileStdinIsIdleExits115WithoutWaitingForTheWriter()
    {
        using CliInterrupt interrupt = new();
        WriteServer server = Revisions(EntryBody(7));
        StalledStdin stdin = new(interrupt);

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            _ => server,
            null,
            interrupt,
            null,
            null,
            ["set", $"{Entry}/Password", "--stdin"],
            stdin: stdin).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(115, run.ExitCode);
        Assert.Equal("vault: interrupted before the value was written\n", run.Stderr);
        Assert.Empty(server.Requests);
    }

    /// <summary>
    /// After the server answered a write with its success status, a failure
    /// says the write was applied, so a script does not run it again.
    /// </summary>
    [Theory]
    [InlineData("{}")]
    [InlineData("""{"id":"44444444-4444-4444-8444-444444444444"}""")]
    [InlineData("not json")]
    public async Task ASuccessWhoseBodyCannotBeReadSaysTheWriteWasApplied(string body)
    {
        WriteServer server = new WriteServer().On(HttpMethod.Post, EntriesPath, WriteServer.Json(HttpStatusCode.Created, body));

        CliRun run = await Run(server, null, "create", "--vault", Vault, "--template", "SecureNote", "--title", "T");

        Assert.Equal(110, run.ExitCode);
        Assert.EndsWith(
            "; the server answered the write with its success status, so it was applied\n",
            run.Stderr,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnInterruptAfterTheWriteWasAnsweredSaysItWasApplied()
    {
        using CliInterrupt interrupt = new();
        WriteServer server = new WriteServer()
            .On(HttpMethod.Get, EntryPath, WriteServer.Json(HttpStatusCode.OK, EntryBody(7)))
            .On(HttpMethod.Put, EntryPath, (_, _) =>
            {
                interrupt.Raise();
                return Task.FromResult(WriteServer.Json(HttpStatusCode.OK, $$"""{"id":"{{Entry}}","version":8}""")());
            });

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            _ => server,
            null,
            interrupt,
            null,
            null,
            ["set", $"{Entry}/Password", "--stdin"],
            stdin: new MemoryStream(Encoding.UTF8.GetBytes(Secret)));

        Assert.Equal(115, run.ExitCode);
        Assert.Equal(
            "vault: interrupted before the result was written; the server answered the write with its success status, so it was applied\n",
            run.Stderr);
    }

    /// <summary>
    /// The retry rebuilds the whole field list from the fresh read: a field
    /// another writer added survives, a classification it changed is the one
    /// sent, and nothing from the first read is reused but the request shape.
    /// </summary>
    [Fact]
    public async Task A412RetryRebuildsTheFieldsFromTheFreshRead()
    {
        string changed = $$"""
            {"id":"{{Entry}}","vaultId":"{{Other}}","collectionId":"{{Copilot}}","template":"ApiCredential","version":9,
             "createdAtUtc":"{{Time}}","updatedAtUtc":"{{Time}}","fields":[
              {"id":"{{TitleId}}","name":"Title","sensitive":false,"value":"example.com"},
              {"id":"{{UsernameId}}","name":"Username","sensitive":false,"value":"robin"},
              {"id":"{{PasswordId}}","name":"Password","sensitive":true,"value":null},
              {"id":"{{CustomId}}","name":"API key","sensitive":false,"value":"now plain"},
              {"id":"{{NewEntry}}","name":"Added elsewhere","sensitive":true,"value":null}]}
            """;
        WriteServer server = new WriteServer()
            .On(
                HttpMethod.Get,
                EntryPath,
                WriteServer.Json(HttpStatusCode.OK, EntryBody(7)),
                WriteServer.Json(HttpStatusCode.OK, changed))
            .On(
                HttpMethod.Put,
                EntryPath,
                WriteServer.Problem(412, "version-conflict"),
                WriteServer.Json(HttpStatusCode.OK, $$"""{"id":"{{Entry}}","version":10}"""));

        CliRun run = await Run(server, Secret, "set", $"{Entry}/Password", "--stdin");

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(
            """{"template":"ApiCredential","fields":["""
                + Kept("Title", false, TitleId) + ","
                + Kept("Username", false, UsernameId) + ","
                + $$"""{"name":"Password","value":"{{Secret}}","sensitive":true,"existingFieldId":"{{PasswordId}}"},"""
                + Kept("API key", false, CustomId) + ","
                + Kept("Added elsewhere", true, NewEntry)
                + "]}",
            server.Requests[^1].Body);
    }

    /// <summary>
    /// A field that another writer removed between the 412 and the fresh read
    /// is absent, 106, and is not written a second time.
    /// </summary>
    [Fact]
    public async Task AnUnsetWhoseFieldVanishedBeforeTheRetryIsAbsentAndWritesNoMore()
    {
        string without = $$"""
            {"id":"{{Entry}}","template":"WebsiteLogin","version":9,"fields":[
              {"id":"{{TitleId}}","name":"Title","sensitive":false,"value":"example.com"}]}
            """;
        WriteServer server = new WriteServer()
            .On(
                HttpMethod.Get,
                EntryPath,
                WriteServer.Json(HttpStatusCode.OK, EntryBody(7)),
                WriteServer.Json(HttpStatusCode.OK, without))
            .On(HttpMethod.Put, EntryPath, WriteServer.Problem(412, "version-conflict"));

        CliRun run = await Run(server, null, "unset", $"{Entry}/API key");

        Assert.Equal(106, run.ExitCode);
        Assert.Single(server.Requests, request => request.Method == HttpMethod.Put);
        Assert.DoesNotContain("may have been applied", run.Stderr, StringComparison.Ordinal);
    }

    /// <summary>
    /// A 429 on a write is waited out and the same request sent again, with
    /// the same idempotency key and body, because the server did not act on
    /// it.
    /// </summary>
    [Fact]
    public async Task A429OnACreateResendsTheSameKeyAndBody()
    {
        WriteServer server = new WriteServer().On(
            HttpMethod.Post,
            EntriesPath,
            () =>
            {
                HttpResponseMessage response = WriteServer.Problem(429, "rate-limited")();
                response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(1));
                return response;
            },
            WriteServer.Json(HttpStatusCode.Created, $$"""{"id":"{{NewEntry}}","version":1}"""));

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            _ => server,
            null,
            null,
            null,
            new RecordingTimeProvider(),
            ["create", "--vault", Vault, "--template", "SecureNote", "--title", "T"],
            stdin: new UnreadableStdin());

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(2, server.Requests.Count);
        Assert.Equal(server.Requests[0].IdempotencyKey, server.Requests[1].IdempotencyKey);
        Assert.Equal(server.Requests[0].Body, server.Requests[1].Body);
    }

    [Fact]
    public async Task AnUnsetRetryRebuildsTheFieldsFromTheFreshRead()
    {
        string grown = $$"""
            {"id":"{{Entry}}","template":"WebsiteLogin","version":9,"fields":[
              {"id":"{{TitleId}}","name":"Title","sensitive":false,"value":"example.com"},
              {"id":"{{CustomId}}","name":"API key","sensitive":true,"value":null},
              {"id":"{{NewEntry}}","name":"Added elsewhere","sensitive":false,"value":"x"}]}
            """;
        WriteServer server = new WriteServer()
            .On(
                HttpMethod.Get,
                EntryPath,
                WriteServer.Json(HttpStatusCode.OK, EntryBody(7)),
                WriteServer.Json(HttpStatusCode.OK, grown))
            .On(
                HttpMethod.Put,
                EntryPath,
                WriteServer.Problem(412, "version-conflict"),
                WriteServer.Json(HttpStatusCode.OK, $$"""{"id":"{{Entry}}","version":10}"""));

        CliRun run = await Run(server, null, "unset", $"{Entry}/API key");

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("\"9\"", server.Requests[^1].IfMatch);
        Assert.Equal(
            """{"template":"WebsiteLogin","fields":["""
                + Kept("Title", false, TitleId) + ","
                + Kept("Added elsewhere", false, NewEntry)
                + "]}",
            server.Requests[^1].Body);
    }

    [Fact]
    public async Task ADeleteRetrySendsTheFreshVersion()
    {
        WriteServer server = new WriteServer()
            .On(
                HttpMethod.Get,
                EntryPath,
                WriteServer.Json(HttpStatusCode.OK, EntryBody(7)),
                WriteServer.Json(HttpStatusCode.OK, EntryBody(9)))
            .On(
                HttpMethod.Delete,
                EntryPath,
                WriteServer.Problem(412, "version-conflict"),
                WriteServer.Empty(HttpStatusCode.NoContent));

        CliRun run = await Run(server, null, "delete", Entry);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(
            ["GET ", "DELETE \"7\"", "GET ", "DELETE \"9\""],
            server.Requests.Select(request => $"{request.Method} {request.IfMatch}"));
    }

    /// <summary>
    /// The success status alone marks the write applied: a content type the
    /// CLI refuses, or a body that breaks while it is read, after it still
    /// says so.
    /// </summary>
    [Theory]
    [InlineData(false, 110)]
    [InlineData(true, 102)]
    public async Task ASuccessStatusMarksTheWriteAppliedWhateverFollows(bool bodyBreaks, int expected)
    {
        WriteServer server = new WriteServer()
            .On(HttpMethod.Get, EntryPath, WriteServer.Json(HttpStatusCode.OK, EntryBody(7)))
            .On(HttpMethod.Put, EntryPath, () =>
            {
                HttpResponseMessage response = new(HttpStatusCode.OK)
                {
                    Content = bodyBreaks
                        ? new StreamContent(new BreakingBody())
                        : new StringContent("<html></html>", Encoding.UTF8),
                };
                response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(
                    bodyBreaks ? "application/json" : "text/html");
                return response;
            });

        CliRun run = await Run(server, Secret, "set", $"{Entry}/Password", "--stdin");

        Assert.Equal(expected, run.ExitCode);
        Assert.EndsWith(
            "; the server answered the write with its success status, so it was applied\n",
            run.Stderr,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnInterruptAfterADeleteWasParkedSaysItWasApplied()
    {
        using CliInterrupt interrupt = new();
        WriteServer server = Revisions(EntryBody(7)).On(HttpMethod.Delete, EntryPath, (_, _) =>
        {
            interrupt.Raise();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        });

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            _ => server,
            null,
            interrupt,
            null,
            null,
            ["delete", Entry],
            stdin: new UnreadableStdin());

        Assert.Equal(115, run.ExitCode);
        Assert.Equal(
            "vault: interrupted before the result was written; the server answered the write with its success status, so it was applied\n",
            run.Stderr);
    }

    /// <summary>
    /// REST v1 names a field it refuses. A name the caller typed or piped may
    /// be a secret pasted into the wrong place, so a refusal never repeats it,
    /// whole or trimmed.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARefusalNeverRepeatsAFieldNameTheWriteSent(bool create)
    {
        string name = "PASTED-BY-MISTAKE-" + new string('k', 110);
        string detail = $"The field \\\"{name}\\\" is missing or not valid.";
        Func<HttpResponseMessage> refusal = () =>
        {
            HttpResponseMessage response = new(HttpStatusCode.BadRequest)
            {
                Content = new StringContent(
                    $$"""{"type":"https://vault.invalid/problems/invalid-request","title":"Invalid request","status":400,"detail":"{{detail}}"}""",
                    Encoding.UTF8),
            };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(WriteServer.ProblemMediaType);
            return response;
        };
        WriteServer server = new WriteServer()
            .On(HttpMethod.Get, EntryPath, WriteServer.Json(HttpStatusCode.OK, EntryBody(7)))
            .On(HttpMethod.Put, EntryPath, refusal)
            .On(HttpMethod.Post, EntriesPath, refusal);

        CliRun run = create
            ? await Run(
                server,
                $$"""{"fields":[{"name":"  {{name}} ","value":"x"}]}""",
                "create", "--vault", Vault, "--template", "SecureNote", "--title", "T", "--stdin")
            : await Run(server, Secret, "set", $"{Entry}/{name}", "--stdin");

        Assert.Equal(111, run.ExitCode);
        Assert.Contains("The field \"[redacted]", run.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("PASTED-BY-MISTAKE", run.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("kkkkkkkkkk", run.Stderr, StringComparison.Ordinal);
    }

    /// <summary>
    /// A pipe hands stdin over in pieces; the read goes on to the end, so the
    /// bound, the byte order mark, a character split across pieces, and the
    /// line ending are judged on the whole.
    /// </summary>
    [Theory]
    [InlineData(StdinInput.MaximumBytes, 0)]
    [InlineData(StdinInput.MaximumBytes + 1, 100)]
    public async Task StdinInPiecesIsBoundedOnTheWhole(int length, int expected)
    {
        WriteServer server = Revisions(EntryBody(7));

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            _ => server,
            null,
            null,
            null,
            null,
            ["set", $"{Entry}/Certificate", "--stdin"],
            stdin: new ChunkedStdin(Encoding.ASCII.GetBytes(new string('c', length))));

        Assert.Equal(expected, run.ExitCode);
        if (expected == 0)
        {
            Assert.Contains($"\"value\":\"{new string('c', length)}\",", server.Requests[^1].Body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task StdinInPiecesKeepsASplitCharacterAndLosesTheLineEnding()
    {
        WriteServer server = Revisions(EntryBody(7));

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            _ => server,
            null,
            null,
            null,
            null,
            ["set", $"{Entry}/Password", "--stdin"],
            stdin: new ChunkedStdin(Encoding.UTF8.GetBytes("caf\u00e9-\ud83d\udd11-value\r\n")));

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("\"value\":\"caf\\u00E9-\\uD83D\\uDD11-value\",", server.Requests[^1].Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StdinInPiecesThatStartsWithAByteOrderMarkIsRefused()
    {
        WriteServer server = Revisions(EntryBody(7));

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            _ => server,
            null,
            null,
            null,
            null,
            ["set", $"{Entry}/Password", "--stdin"],
            stdin: new ChunkedStdin([0xEF, 0xBB, 0xBF, 0x61, 0x62]));

        Assert.Equal(100, run.ExitCode);
        Assert.Empty(server.Requests);
    }

    /// <summary>
    /// A run without <c>--stdin</c> never opens stdin at all.
    /// </summary>
    [Theory]
    [InlineData("get", $"{Entry}/Password")]
    [InlineData("unset", $"{Entry}/Username")]
    [InlineData("delete", Entry)]
    [InlineData("create", "--vault", Vault, "--template", "SecureNote", "--title", "T")]
    public async Task StdinIsNeverOpenedWithoutTheStdinOption(params string[] arguments)
    {
        WriteServer server = Revisions(EntryBody(7))
            .On(HttpMethod.Delete, EntryPath, WriteServer.Empty(HttpStatusCode.NoContent))
            .On(HttpMethod.Post, EntriesPath, WriteServer.Json(HttpStatusCode.Created, $$"""{"id":"{{NewEntry}}","version":1}"""))
            .On(HttpMethod.Get, $"{EntryPath}/fields/Password", WriteServer.Json(HttpStatusCode.OK, """{"value":"v"}"""));
        int opened = 0;

        CliRun run = await CliHarness.RunAsync(
            CliHarness.Environment(key),
            _ => server,
            null,
            null,
            null,
            null,
            arguments,
            openStdin: () =>
            {
                opened++;
                return new UnreadableStdin();
            });

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(0, opened);
    }

    /// <summary>
    /// A stdout failure that is not an <see cref="IOException"/>, after an
    /// applied write, still says the write was applied.
    /// </summary>
    [Fact]
    public async Task AnyStdoutFailureAfterTheWriteSaysTheWriteWasApplied()
    {
        using CliInterrupt interrupt = new();
        (int exitCode, string stderr) = await CliHarness.RunWithStdoutAsync(
            CliHarness.Environment(key),
            Created(),
            new FailingStdout(new ObjectDisposedException("stdout")),
            interrupt,
            "create", "--vault", Vault, "--template", "SecureNote", "--title", "T");

        Assert.Equal(117, exitCode);
        Assert.Equal(
            "vault: internal error (ObjectDisposedException); the server answered the write with its success status, so it was applied\n",
            stderr);
    }

    /// <summary>
    /// A name past the 200-character cap on a problem member is replaced
    /// before the cap applies, and a sent name that contains another is
    /// replaced whole, so no run of either survives.
    /// </summary>
    [Fact]
    public async Task ARefusalNeverRepeatsALongNameOrOneThatContainsAnother()
    {
        string shorter = "SECRET-" + new string('q', 40);
        string longer = shorter + new string('z', 150);
        WriteServer server = new WriteServer().On(
            HttpMethod.Post,
            EntriesPath,
            InvalidField(longer, "Invalid request", "invalid-request"));

        CliRun run = await Run(
            server,
            $$"""{"fields":[{"name":"{{shorter}}","value":"x"},{"name":"{{longer}}","value":"y"}]}""",
            "create", "--vault", Vault, "--template", "SecureNote", "--title", "T", "--stdin");

        Assert.Equal(111, run.ExitCode);
        foreach (string name in new[] { shorter, longer })
        {
            for (int start = 0; start + 8 <= name.Length; start++)
            {
                Assert.DoesNotContain(name.Substring(start, 8), run.Stderr, StringComparison.Ordinal);
            }
        }
    }

    /// <summary>
    /// Only a quoted name is replaced, so a field named like an ordinary word
    /// or a single letter, and the title the CLI sends itself, leave the rest
    /// of the refusal, its type included, as the server wrote it.
    /// </summary>
    [Theory]
    [InlineData("key")]
    [InlineData("e")]
    [InlineData(" ")]
    public async Task ARefusalKeepsTheTextAroundAFieldName(string name)
    {
        WriteServer server = new WriteServer().On(
            HttpMethod.Post,
            EntriesPath,
            InvalidField("Title", "This key does not hold the request", "idempotency-key-conflict"));

        CliRun run = await Run(
            server,
            $$"""{"fields":[{"name":"{{name}}","value":"x"}]}""",
            "create", "--vault", Vault, "--template", "SecureNote", "--title", new string('t', 201), "--stdin");

        Assert.Equal(111, run.ExitCode);
        Assert.Contains(
            ": This key does not hold the request: The field \"Title\" is missing or not valid."
                + " (https://vault.invalid/problems/idempotency-key-conflict)",
            run.Stderr,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// Half a surrogate pair would be sent as U+FFFD: a different value, and
    /// a name the server would quote in a spelling the redaction does not
    /// know. It is refused, from stdin or from the command line.
    /// </summary>
    [Theory]
    [InlineData("""{"fields":[{"name":"a\ud800b","value":"x"}]}""", "create")]
    [InlineData("""{"fields":[{"name":"Key","value":"x\udc00"}]}""", "create")]
    [InlineData("""{"fields":[{"name":"Key","value":"x\ud800"}]}""", "create")]
    [InlineData(Secret, "set")]
    [InlineData(null, "title")]
    public async Task HalfASurrogatePairIsRefusedBeforeAnyRequest(string? stdin, string form)
    {
        WriteServer server = Revisions(EntryBody(7)).On(HttpMethod.Post, EntriesPath, WriteServer.Empty(HttpStatusCode.Created));
        string[] arguments = form switch
        {
            "create" => ["create", "--vault", Vault, "--template", "SecureNote", "--title", "T", "--stdin"],
            "set" => ["set", $"{Entry}/a\ud800b", "--stdin"],
            _ => ["create", "--vault", Vault, "--template", "SecureNote", "--title", "T\udfff"],
        };

        CliRun run = await Run(server, stdin, arguments);

        Assert.Equal(100, run.ExitCode);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task AWholeSurrogatePairIsSentAsItIs()
    {
        WriteServer server = Created();

        CliRun run = await Run(
            server,
            """{"fields":[{"name":"Key","value":"x\ud83d\udd11"}]}""",
            "create", "--vault", Vault, "--template", "SecureNote", "--title", "T", "--stdin");

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("\"value\":\"x\\uD83D\\uDD11\"", server.Requests[^1].Body, StringComparison.Ordinal);
    }

    /// <summary>
    /// A 400 problem as REST v1 writes one for a field it refuses.
    /// </summary>
    private static Func<HttpResponseMessage> InvalidField(string field, string title, string type)
    {
        return () =>
        {
            string body = System.Text.Json.JsonSerializer.Serialize(
                $"The field \"{field}\" is missing or not valid.",
                CliTestJsonContext.Default.String);
            HttpResponseMessage response = new(HttpStatusCode.BadRequest)
            {
                Content = new StringContent(
                    $$"""{"type":"https://vault.invalid/problems/{{type}}","title":"{{title}}","status":400,"detail":{{body}}}""",
                    Encoding.UTF8),
            };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(WriteServer.ProblemMediaType);
            return response;
        };
    }

    private static string Kept(string name, bool sensitive, string id)
    {
        return $$"""{"name":"{{name}}","value":null,"sensitive":{{(sensitive ? "true" : "false")}},"existingFieldId":"{{id}}"}""";
    }

    /// <summary>
    /// A website login as a redacted read returns it: two standard fields
    /// with their values, and two sensitive ones whose values are withheld.
    /// </summary>
    private static string EntryBody(long version)
    {
        return $$"""
            {"id":"{{Entry}}","vaultId":"{{Other}}","collectionId":"{{Copilot}}","template":"WebsiteLogin","version":{{version}},
             "createdAtUtc":"{{Time}}","updatedAtUtc":"{{Time}}","fields":[
              {"id":"{{TitleId}}","name":"Title","sensitive":false,"value":"example.com"},
              {"id":"{{UsernameId}}","name":"Username","sensitive":false,"value":"robin"},
              {"id":"{{PasswordId}}","name":"Password","sensitive":true,"value":null},
              {"id":"{{CustomId}}","name":"API key","sensitive":true,"value":null}]}
            """;
    }

    private static WriteServer Revisions(string entry)
    {
        return new WriteServer()
            .On(HttpMethod.Get, EntryPath, WriteServer.Json(HttpStatusCode.OK, entry))
            .On(HttpMethod.Put, EntryPath, WriteServer.Json(HttpStatusCode.OK, $$"""{"id":"{{Entry}}","version":8}"""));
    }

    private static WriteServer Created()
    {
        return new WriteServer()
            .On(HttpMethod.Get, VaultsPath, WriteServer.Json(HttpStatusCode.OK, VaultsBody))
            .On(HttpMethod.Post, EntriesPath, WriteServer.Json(
                HttpStatusCode.Created,
                $$"""{"id":"{{NewEntry}}","version":1}"""));
    }

    private Task<CliRun> Run(WriteServer server, string? stdin, params string[] arguments)
    {
        return RunBytes(server, stdin is null ? null : Encoding.UTF8.GetBytes(stdin), arguments);
    }

    private Task<CliRun> RunBytes(WriteServer server, byte[]? stdin, params string[] arguments)
    {
        return CliHarness.RunAsync(
            CliHarness.Environment(key),
            _ => server,
            null,
            null,
            null,
            null,
            arguments,
            stdin: stdin is null ? new UnreadableStdin() : new MemoryStream(stdin));
    }

    private static void AssertNoValue(CliRun run, string value)
    {
        Assert.DoesNotContain(value, run.StdoutText, StringComparison.Ordinal);
        Assert.DoesNotContain(value, run.Stderr, StringComparison.Ordinal);
    }

    /// <summary>
    /// A stdin whose read ignores its cancellation token and never completes,
    /// as the console's does while a writer holds the pipe open; the first
    /// read raises the interrupt.
    /// </summary>
    private sealed class StalledStdin(CliInterrupt interrupt) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            interrupt.Raise();
            return new ValueTask<int>(new TaskCompletionSource<int>().Task);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
            // Nothing is buffered.
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A response body whose read fails part way.</summary>
    private sealed class BreakingBody : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("connection reset");

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            throw new IOException("connection reset");
        }

        public override void Flush()
        {
            // Nothing is buffered.
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A stdin that hands over at most a few bytes per read.</summary>
    private sealed class ChunkedStdin(byte[] content) : Stream
    {
        private int position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int count = Math.Min(Math.Min(buffer.Length, (position % 7) + 1), content.Length - position);
            content.AsSpan(position, count).CopyTo(buffer.Span);
            position += count;
            return new ValueTask<int>(count);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
            // Nothing is buffered.
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class FailingStdout(Exception? failure = null) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count) => throw Failure();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            throw Failure();
        }

        private Exception Failure() => failure ?? new IOException("No space left on device.");

        public override void Flush()
        {
            // Nothing is buffered.
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
