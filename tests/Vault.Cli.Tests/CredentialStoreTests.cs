using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Vault.Cli.Tests;

/// <summary>
/// The fourth credential source of ADR 0015's note of 2026-11-13: an entry
/// in the operating system's credential store, named by
/// <c>VAULT_AGENT_KEY_CREDENTIAL</c> or <c>--key-credential</c>, against a
/// scripted store for every outcome of a read, and on Windows against
/// Credential Manager itself.
/// </summary>
/// <remarks>
/// Every refusal is 101 with no request sent and the handler never built,
/// and its one stderr line names neither the key nor the target, which the
/// caller typed or set and which a CI log keeps.
/// </remarks>
public sealed partial class CredentialStoreTests
{
    private const string Target = "vault.test/agent";

    /// <summary><c>ERROR_NOT_FOUND</c>.</summary>
    private const int NotFound = 1168;

    private const string MissingMessage = "names no generic credential in Windows Credential Manager";

    private const string UndecodableMessage = "is not UTF-16LE text, as cmdkey writes it";

    private const string ShapeMessage = "does not hold an agent key";

    /// <summary>The key the failed-read blobs are made from, held out of every stream.</summary>
    private static readonly string FailureKey = CliHarness.IssuedKey();

    private static readonly Dictionary<string, (StoredCredential Result, string Expected)> FailedReadsByName =
        FailedReadCases();

    private readonly string key = CliHarness.IssuedKey();

    public static TheoryData<string> StoreSources() =>
        [CliCredential.KeyCredentialVariable, CliArguments.KeyCredentialOption];

    [Theory]
    [MemberData(nameof(StoreSources))]
    public async Task AStoredKeyFromEitherSourceIsSentOnlyAsTheBearerToken(string source)
    {
        ScriptedCredentialStore store = ScriptedCredentialStore.Holding(Encoding.Unicode.GetBytes(key));
        StubHandler stub = StubHandler.Value("v");

        CliRun run = await Run(Sources(source, Target), stub, store);

        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Equal("v", run.StdoutText);
        RecordedRequest request = Assert.Single(stub.Requests);
        Assert.Equal("Bearer " + key, request.Authorization);
        Assert.DoesNotContain(key, request.Uri.AbsoluteUri, StringComparison.Ordinal);
        Assert.Equal([Target], store.Targets);
        Assert.All(store.Blob!, value => Assert.Equal(0, value));
    }

    [Fact]
    public async Task TheOptionTakesItsTargetAfterAnEqualsSignToo()
    {
        ScriptedCredentialStore store = ScriptedCredentialStore.Holding(Encoding.Unicode.GetBytes(key));
        StubHandler stub = StubHandler.Value("v");

        CliRun run = await Run(
            (Environment(), [$"{CliArguments.KeyCredentialOption}={Target}"]),
            stub,
            store);

        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Equal([Target], store.Targets);
    }

    private static Dictionary<string, (StoredCredential Result, string Expected)> FailedReadCases()
    {
        string issued = FailureKey;
        byte[] utf16 = Encoding.Unicode.GetBytes(issued);
        return new(StringComparer.Ordinal)
        {
            ["missing"] = (new StoredCredential(StoredCredentialStatus.Missing), MissingMessage),
            ["unsupported platform"] = (
                new StoredCredential(StoredCredentialStatus.Unsupported),
                "the credential-store source is supported on Windows in this release"),
            ["store error"] = (
                new StoredCredential(StoredCredentialStatus.Failed, Error: 1312),
                "could not be read from Windows Credential Manager (error 1312)"),
            ["empty blob"] = (Found([]), "is empty"),
            ["odd byte count"] = (Found([.. utf16, 0x41]), UndecodableMessage),
            ["one byte"] = (Found([0x41]), UndecodableMessage),
            ["lone high surrogate"] = (Found([.. utf16[..^2], 0x00, 0xD8]), UndecodableMessage),
            ["lone low surrogate"] = (Found([0x00, 0xDC, .. utf16[2..]]), UndecodableMessage),
            ["the key as UTF-8, an odd 65 bytes"] = (Found(Encoding.UTF8.GetBytes(issued)), UndecodableMessage),
            ["64 bytes of UTF-8, which decode as other text"] = (
                Found(Encoding.UTF8.GetBytes(issued[..^1])),
                ShapeMessage),
            ["UTF-16BE instead of UTF-16LE"] = (Found(Encoding.BigEndianUnicode.GetBytes(issued)), ShapeMessage),
            ["byte order mark"] = (Found([0xFF, 0xFE, .. utf16]), ShapeMessage),
            ["trailing NUL terminator"] = (Found([.. utf16, 0x00, 0x00]), ShapeMessage),
            ["trailing newline"] = (Found(Encoding.Unicode.GetBytes(issued + "\r\n")), ShapeMessage),
            ["64 characters"] = (Found(Encoding.Unicode.GetBytes(issued[..^1])), ShapeMessage),
            ["wrong marker"] = (Found(Encoding.Unicode.GetBytes("vlt_agnt_" + issued[9..])), ShapeMessage),
            ["a password, not a key"] = (Found(Encoding.Unicode.GetBytes("correct horse battery staple")), ShapeMessage),
        };
    }

    public static TheoryData<string> FailedReads() => [.. FailedReadsByName.Keys];

    /// <summary>
    /// Each failed read is refused for its own reason, from either source,
    /// and a blob the store did hand back is cleared afterwards whatever was
    /// wrong with it.
    /// </summary>
    [Theory]
    [MemberData(nameof(FailedReads))]
    public async Task AFailedReadIsRefusedBeforeAnyRequestForItsOwnReason(string name)
    {
        (StoredCredential result, string expected) = FailedReadsByName[name];
        foreach (string source in new[] { CliCredential.KeyCredentialVariable, CliArguments.KeyCredentialOption })
        {
            byte[]? blob = result.Blob is null ? null : [.. result.Blob];
            ScriptedCredentialStore store = new(result with { Blob = blob });

            CliRun run = await RunRefused(Sources(source, Target), store);

            Assert.Contains(expected, run.Stderr, StringComparison.Ordinal);
            Assert.Contains(source, run.Stderr, StringComparison.Ordinal);
            Assert.DoesNotContain(Target, run.Stderr, StringComparison.Ordinal);
            Assert.Equal([Target], store.Targets);
            if (blob is not null)
            {
                Assert.All(blob, value => Assert.Equal(0, value));
                Assert.DoesNotMatch($@"\b{blob.Length}\b", run.Stderr);
            }
        }
    }

    /// <summary>
    /// The adjacent case to the undecodable blobs: text outside ASCII that is
    /// valid UTF-16LE decodes, and is then refused for its shape, not its
    /// encoding.
    /// </summary>
    [Fact]
    public async Task ValidUtf16OutsideAsciiIsRefusedForItsShapeNotItsEncoding()
    {
        string lookalike = key[..^1] + "é";
        ScriptedCredentialStore store = ScriptedCredentialStore.Holding(Encoding.Unicode.GetBytes(lookalike));

        CliRun run = await RunRefused(Sources(CliArguments.KeyCredentialOption, Target), store);

        Assert.Contains(ShapeMessage, run.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(UndecodableMessage, run.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(lookalike, run.Stderr, StringComparison.Ordinal);
    }

    /// <summary>
    /// A key pasted where the target belongs is never repeated: the
    /// diagnostic names the source, not what it holds.
    /// </summary>
    [Theory]
    [MemberData(nameof(StoreSources))]
    public async Task AKeyGivenAsTheTargetIsNotRepeated(string source)
    {
        ScriptedCredentialStore store = new(new StoredCredential(StoredCredentialStatus.Missing));

        CliRun run = await RunRefused(Sources(source, key), store);

        Assert.DoesNotContain(key, run.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(key[..20], run.Stderr, StringComparison.Ordinal);
        Assert.Contains(MissingMessage, run.Stderr, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(StoreSources))]
    public async Task ASourceSetButEmptyIsRefusedWithoutReadingTheStore(string source)
    {
        ScriptedCredentialStore store = ScriptedCredentialStore.Holding(Encoding.Unicode.GetBytes(key));

        CliRun run = await RunRefused(Sources(source, string.Empty), store);

        Assert.Equal($"vault: {source} is set but empty\n", run.Stderr);
        Assert.Empty(store.Targets);
    }

    /// <summary>
    /// A NUL would end the target name where Windows reads it, so the store
    /// would be asked for a shorter name than the one given.
    /// </summary>
    [Fact]
    public async Task ATargetWithANulCharacterIsRefusedWithoutReadingTheStore()
    {
        ScriptedCredentialStore store = ScriptedCredentialStore.Holding(Encoding.Unicode.GetBytes(key));

        CliRun run = await RunRefused(Sources(CliArguments.KeyCredentialOption, Target + "\0suffix"), store);

        Assert.Contains("holds a NUL character", run.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(Target, run.Stderr, StringComparison.Ordinal);
        Assert.Empty(store.Targets);
    }

    public static TheoryData<string, string[]> MoreThanOneSource()
    {
        TheoryData<string, string[]> data = [];
        string[] others = [CliCredential.KeyVariable, CliCredential.KeyFileVariable, CliArguments.KeyFileOption];
        foreach (string store in new[] { CliCredential.KeyCredentialVariable, CliArguments.KeyCredentialOption })
        {
            foreach (string other in others)
            {
                data.Add($"{store} and {other}", [store, other]);
            }
        }

        data.Add("the variable and the option", [CliCredential.KeyCredentialVariable, CliArguments.KeyCredentialOption]);
        data.Add("all five", [.. others, CliCredential.KeyCredentialVariable, CliArguments.KeyCredentialOption]);
        return data;
    }

    /// <summary>
    /// Every source given is valid on its own and the store holds a valid
    /// key, so the refusal can only be the rule against more than one, and
    /// the store is never read.
    /// </summary>
    [Theory]
    [MemberData(nameof(MoreThanOneSource))]
    public async Task MoreThanOneSourceIsRefusedWithoutReadingTheStore(string name, string[] sources)
    {
        _ = name;
        ScriptedCredentialStore store = ScriptedCredentialStore.Holding(Encoding.Unicode.GetBytes(key));
        Dictionary<string, string?> environment = Environment();
        List<string> options = [];
        foreach (string source in sources)
        {
            string value = source switch
            {
                CliCredential.KeyVariable => key,
                CliCredential.KeyFileVariable or CliArguments.KeyFileOption => "/run/secrets/vault-key",
                _ => Target,
            };
            if (source.StartsWith("--", StringComparison.Ordinal))
            {
                options.AddRange([source, value]);
            }
            else
            {
                environment[source] = value;
            }
        }

        CliRun run = await RunRefused((environment, [.. options]), store);

        Assert.Contains("more than one credential source is set", run.Stderr, StringComparison.Ordinal);
        Assert.All(sources, source => Assert.Contains(source, run.Stderr, StringComparison.Ordinal));
        Assert.Empty(store.Targets);
    }

    [Fact]
    public async Task NoSourceNamesTheCredentialStoreSources()
    {
        CliRun run = await RunRefused((Environment(), []), new ScriptedCredentialStore(default));

        Assert.Contains(CliCredential.KeyCredentialVariable, run.Stderr, StringComparison.Ordinal);
        Assert.Contains(CliArguments.KeyCredentialOption, run.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheOptionIsGivenOnceAtMost()
    {
        ScriptedCredentialStore store = ScriptedCredentialStore.Holding(Encoding.Unicode.GetBytes(key));

        CliRun run = await RunRefused(
            (Environment(), [CliArguments.KeyCredentialOption, Target, CliArguments.KeyCredentialOption, Target]),
            store,
            expected: 100);

        Assert.Contains($"{CliArguments.KeyCredentialOption} is given more than once", run.Stderr, StringComparison.Ordinal);
        Assert.Empty(store.Targets);
    }

    /// <summary>
    /// The store is read only once the endpoint is known to be HTTPS, the
    /// same order as for every other source.
    /// </summary>
    [Fact]
    public async Task ThePlaintextEndpointIsRefusedBeforeTheStoreIsRead()
    {
        ScriptedCredentialStore store = ScriptedCredentialStore.Holding(Encoding.Unicode.GetBytes(key));
        Dictionary<string, string?> environment = Environment();
        environment[CliEndpoint.Variable] = "http://vault.test";

        await RunRefused((environment, [CliArguments.KeyCredentialOption, Target]), store, expected: 103);

        Assert.Empty(store.Targets);
    }

    [Theory]
    [InlineData("vaults")]
    [InlineData("list", "--vault", "Ops")]
    [InlineData("search", "deploy")]
    [InlineData("create", "--vault", "Ops", "--template", "SecureNote", "--title", "Note")]
    [InlineData("set", "Ops/Deploy/Token", "--stdin")]
    [InlineData("unset", "Ops/Deploy/Token")]
    [InlineData("delete", "Ops/Deploy")]
    public void EveryCommandTakesTheOption(params string[] command)
    {
        CliArguments arguments = CliArguments.Parse([.. command, CliArguments.KeyCredentialOption, Target]);

        Assert.Equal(Target, arguments.KeyCredential);
        Assert.Null(arguments.KeyFile);
    }

    /// <summary>
    /// Off Windows the platform's store is the unsupported one, so the source
    /// is recognised and refused, never ignored.
    /// </summary>
    [LinuxFact]
    public async Task OffWindowsTheSourceIsRecognisedAndRefused()
    {
        CliRun run = await RunRefused(
            Sources(CliCredential.KeyCredentialVariable, Target),
            CredentialStore.Platform);

        Assert.Contains("is supported on Windows in this release", run.Stderr, StringComparison.Ordinal);
    }

    [WindowsFact]
    public async Task OnWindowsAnAbsentCredentialIsMissing()
    {
        string target = $"vault-cli-test/{Guid.NewGuid():N}";

        CliRun run = await RunRefused(Sources(CliArguments.KeyCredentialOption, target), CredentialStore.Platform);

        Assert.Contains(MissingMessage, run.Stderr, StringComparison.Ordinal);
    }

    /// <summary>
    /// A throwaway generic credential written with <c>CredWriteW</c>, the
    /// way <c>cmdkey</c> writes one, read back through the CLI from
    /// Credential Manager itself, and deleted whatever happens.
    /// </summary>
    [WindowsFact]
    public async Task OnWindowsAGenericCredentialIsReadFromCredentialManager()
    {
        string target = $"vault-cli-test/{Guid.NewGuid():N}";
        WriteGenericCredential(target, Encoding.Unicode.GetBytes(key));
        try
        {
            StubHandler stub = StubHandler.Value("v");

            CliRun run = await Run(Sources(CliArguments.KeyCredentialOption, target), stub, CredentialStore.Platform);

            Assert.True(run.ExitCode == 0, run.Stderr);
            Assert.Equal("v", run.StdoutText);
            Assert.Equal("Bearer " + key, Assert.Single(stub.Requests).Authorization);
        }
        finally
        {
            DeleteGenericCredential(target);
        }
    }

    /// <summary>
    /// The same, with the entry made by <c>cmdkey</c> itself, so the
    /// encoding the CLI decodes is the one the operator's tool writes, not
    /// the one this test assumes it writes. The throwaway key is on
    /// <c>cmdkey</c>'s command line, which an operator's real key never is.
    /// </summary>
    [WindowsFact]
    public async Task OnWindowsACredentialMadeByCmdkeyIsRead()
    {
        string target = $"vault-cli-test/{Guid.NewGuid():N}";
        try
        {
            using (Process cmdkey = Process.Start(new ProcessStartInfo(
                "cmdkey.exe",
                [$"/generic:{target}", "/user:vault-cli-test", $"/pass:{key}"])
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
            })!)
            {
                _ = await cmdkey.StandardOutput.ReadToEndAsync();
                await cmdkey.WaitForExitAsync();
                Assert.Equal(0, cmdkey.ExitCode);
            }

            StubHandler stub = StubHandler.Value("v");

            CliRun run = await Run(Sources(CliCredential.KeyCredentialVariable, target), stub, CredentialStore.Platform);

            Assert.True(run.ExitCode == 0, run.Stderr);
            Assert.Equal("Bearer " + key, Assert.Single(stub.Requests).Authorization);
        }
        finally
        {
            DeleteGenericCredential(target);
        }
    }

    [WindowsFact]
    public async Task OnWindowsAStoredValueOfTheWrongShapeIsRefused()
    {
        string target = $"vault-cli-test/{Guid.NewGuid():N}";
        WriteGenericCredential(target, Encoding.Unicode.GetBytes(key + "\n"));
        try
        {
            CliRun run = await RunRefused(Sources(CliArguments.KeyCredentialOption, target), CredentialStore.Platform);

            Assert.Contains(ShapeMessage, run.Stderr, StringComparison.Ordinal);
        }
        finally
        {
            DeleteGenericCredential(target);
        }
    }

    private static StoredCredential Found(byte[] blob)
    {
        return new StoredCredential(StoredCredentialStatus.Found, blob);
    }

    private static Dictionary<string, string?> Environment()
    {
        Dictionary<string, string?> environment = CliHarness.Environment(string.Empty);
        environment.Remove(CliCredential.KeyVariable);
        return environment;
    }

    private static (Dictionary<string, string?> Environment, string[] Options) Sources(string source, string value)
    {
        Dictionary<string, string?> environment = Environment();
        if (source == CliArguments.KeyCredentialOption)
        {
            return (environment, [source, value]);
        }

        environment[source] = value;
        return (environment, []);
    }

    private Task<CliRun> Run(
        (Dictionary<string, string?> Environment, string[] Options) sources,
        StubHandler stub,
        CredentialStore store)
    {
        return CliHarness.RunAsync(
            sources.Environment,
            _ => stub,
            null,
            null,
            null,
            null,
            [.. CliHarness.Get(), .. sources.Options],
            credentials: store,
            secrets: [key, FailureKey]);
    }

    private async Task<CliRun> RunRefused(
        (Dictionary<string, string?> Environment, string[] Options) sources,
        CredentialStore store,
        int expected = 101)
    {
        int created = 0;
        StubHandler stub = StubHandler.Value("v");

        CliRun run = await CliHarness.RunAsync(
            sources.Environment,
            _ =>
            {
                created++;
                return stub;
            },
            null,
            null,
            null,
            null,
            [.. CliHarness.Get(), .. sources.Options],
            credentials: store,
            secrets: [key, FailureKey]);

        Assert.Equal(expected, run.ExitCode);
        Assert.Empty(stub.Requests);
        Assert.Equal(0, created);
        return run;
    }

    private static void WriteGenericCredential(string target, byte[] value)
    {
        nint targetName = Marshal.StringToHGlobalUni(target);
        nint userName = Marshal.StringToHGlobalUni("vault-cli-test");
        nint blob = Marshal.AllocHGlobal(value.Length);
        try
        {
            Marshal.Copy(value, 0, blob, value.Length);
            NativeCredential credential = new()
            {
                Type = 1,
                TargetName = targetName,
                CredentialBlobSize = (uint)value.Length,
                CredentialBlob = blob,
                Persist = 1,
                UserName = userName,
            };
            Assert.True(CredWrite(in credential, 0), $"CredWriteW failed: {Marshal.GetLastPInvokeError()}");
        }
        finally
        {
            Marshal.FreeHGlobal(blob);
            Marshal.FreeHGlobal(userName);
            Marshal.FreeHGlobal(targetName);
        }
    }

    private static void DeleteGenericCredential(string target)
    {
        bool deleted = CredDelete(target, 1, 0);
        int error = Marshal.GetLastPInvokeError();
        Assert.True(deleted || error == NotFound, $"CredDeleteW failed: {error}");
        Assert.Equal(StoredCredentialStatus.Missing, CredentialStore.Platform.ReadGeneric(target).Status);
    }

    [LibraryImport("advapi32.dll", EntryPoint = "CredWriteW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredWrite(in NativeCredential credential, uint flags);

    [LibraryImport("advapi32.dll", EntryPoint = "CredDeleteW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredDelete(string target, uint type, uint flags);

    /// <summary><c>CREDENTIALW</c>, for the test's own writes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        public nint TargetName;
        public nint Comment;
        public uint LastWrittenLow;
        public uint LastWrittenHigh;
        public uint CredentialBlobSize;
        public nint CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public nint Attributes;
        public nint TargetAlias;
        public nint UserName;
    }
}
