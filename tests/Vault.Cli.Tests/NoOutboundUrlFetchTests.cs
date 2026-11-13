using System.Text.RegularExpressions;

namespace Vault.Cli.Tests;

/// <summary>
/// The client sends its request to the one origin the operator names, and
/// nowhere else. That is enforced by inventory rather than by inspection: the
/// files allowed to reach the network are listed here, and any other file
/// that reaches for an outbound client fails until it is removed or added
/// deliberately.
/// </summary>
/// <remarks>
/// Ported from <c>NoOutboundUrlFetchTests</c> in bergesenlabs/vault, which
/// held these same three files while the client lived there.
/// </remarks>
public sealed partial class NoOutboundUrlFetchTests
{
    /// <summary>
    /// The complete set of files permitted to originate a network request.
    /// The client's whole job is reads and writes to the Vault origin the
    /// operator names in VAULT_URL or --url (docs/cli.md). No response, stored value,
    /// or reference can move it elsewhere, because it follows no redirect, and
    /// the only proxy it uses is the HTTPS_PROXY the operator names, through
    /// which it opens a CONNECT tunnel to that same origin.
    /// </summary>
    private static readonly Dictionary<string, string> Permitted = new(
        StringComparer.Ordinal)
    {
        ["Vault.Cli/CliTransport.cs"] =
            "Builds the CLI's handler: the operator's HTTPS proxy or none, no redirect, no trust override.",
        ["Vault.Cli/RestRequest.cs"] =
            "Sends the CLI's reads and writes to the operator-named origin, under fixed REST v1 paths, again only after a 429.",
        ["Vault.Cli/RestSession.cs"] =
            "Holds the run's handler and sends each of its requests through RestRequest to the operator-named origin.",
        ["Vault.Cli/VaultCli.cs"] =
            "Names the handler factory every request of the run is sent through.",
        ["Vault.Cli/ChildLauncher.cs"] =
            "Starts the one child vault run is given on its command line, after every request; the CLI itself sends nothing through it.",
    };

    /// <summary>
    /// Symbols that originate an outbound request, or hand something else the
    /// ability to. A subprocess can reach the network on this process's
    /// behalf, so it belongs in an egress inventory too.
    /// </summary>
    private static readonly string[] OutboundSymbols =
    [
        "HttpClient",
        "IHttpClientFactory",
        "HttpRequestMessage",
        "HttpMessageHandler",
        "SocketsHttpHandler",
        "WebRequest",
        "WebClient",
        "SmtpClient",
        "TcpClient",
        "UdpClient",
        "ClientWebSocket",
        "Socket",
        "ProcessStartInfo",

        // Process.Start(string, ...) spawns a child without naming
        // ProcessStartInfo, so a file that ran curl that way would otherwise
        // pass. `vault run` spawns its child in ChildLauncher, which is in
        // the list on purpose.
        "Process",
        "AddHttpClient",
    ];

    [Fact]
    public void OnlyTheDocumentedFilesReachTheNetwork()
    {
        string[] offenders = SourceFiles()
            .Where(file => OutboundSymbols.Any(symbol =>
                Mentions(File.ReadAllText(file.FullPath), symbol)))
            .Select(file => file.RelativePath)
            .Where(path => !Permitted.ContainsKey(path))
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.True(
            offenders.Length == 0,
            "These files reach the network but are not in the documented "
                + "allowlist. The client's request goes only to the origin the "
                + "operator names:"
                + Environment.NewLine
                + string.Join(Environment.NewLine, offenders));
    }

    /// <summary>
    /// The inventory has to stay honest in both directions. An entry for a
    /// file that no longer reaches the network would quietly license a future
    /// one at the same path.
    /// </summary>
    [Fact]
    public void EveryAllowlistEntryStillReachesTheNetwork()
    {
        Dictionary<string, string> byPath = SourceFiles()
            .ToDictionary(
                file => file.RelativePath,
                file => File.ReadAllText(file.FullPath),
                StringComparer.Ordinal);

        foreach (string permitted in Permitted.Keys)
        {
            Assert.True(
                byPath.TryGetValue(permitted, out string? content),
                $"The allowlist names {permitted}, which no longer exists.");
            Assert.True(
                OutboundSymbols.Any(symbol => Mentions(content!, symbol)),
                $"{permitted} no longer reaches the network; remove it from the allowlist.");
        }
    }

    /// <summary>
    /// The negative control. A scan over an empty file set would report a
    /// clean bill of health, and the allowlist is only meaningful if the files
    /// it names were actually read.
    /// </summary>
    [Fact]
    public void TheScanReadsARealSourceTree()
    {
        SourceFile[] files = SourceFiles().ToArray();

        Assert.True(
            files.Length > 10,
            $"Only {files.Length} source files were scanned.");
        Assert.Contains(files, file => file.RelativePath == "Vault.Cli/Program.cs");
        Assert.All(
            Permitted.Keys,
            permitted => Assert.Contains(files, file => file.RelativePath == permitted));
    }

    /// <summary>
    /// The negative control on the detector: a symbol in code is seen, the
    /// same text inside a string literal or as part of a longer name is not.
    /// </summary>
    [Fact]
    public void TheDetectorSeesCodeAndIgnoresStringsAndLongerNames()
    {
        Assert.True(Mentions("var client = new HttpClient();", "HttpClient"));
        Assert.False(Mentions("var category = \"System.Net.Http.HttpClient\";", "HttpClient"));
        Assert.False(Mentions("class MyHttpClientOptions { }", "HttpClient"));
        Assert.True(Mentions("Process.Start(\"curl\", arguments);", "Process"));
        Assert.False(Mentions("var info = new ProcessStartInfo();", "Process"));
    }

    /// <summary>
    /// Matches the symbol as a whole word, after removing string contents,
    /// because a log-category name is text, not a call.
    /// </summary>
    private static bool Mentions(string content, string symbol)
    {
        return Regex.IsMatch(
            StringLiteralPattern().Replace(content, "\"\""),
            $@"\b{Regex.Escape(symbol)}\b",
            RegexOptions.None,
            TimeSpan.FromSeconds(5));
    }

    private static IEnumerable<SourceFile> SourceFiles()
    {
        string root = Path.Combine(RepositoryFiles.Root, "src");
        foreach (string path in Directory.EnumerateFiles(
            root,
            "*.cs",
            SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(root, path)
                .Replace('\\', '/');
            if (relative.Contains("/obj/", StringComparison.Ordinal)
                || relative.Contains("/bin/", StringComparison.Ordinal))
            {
                continue;
            }

            yield return new SourceFile(path, relative);
        }
    }

    private sealed record SourceFile(string FullPath, string RelativePath);

    [GeneratedRegex(
        "\"\"\"(?s:.*?)\"\"\"|@\"(?:[^\"]|\"\")*\"|\"(?:[^\"\\\\\\r\\n]|\\\\.)*\"",
        RegexOptions.None,
        matchTimeoutMilliseconds: 5000)]
    private static partial Regex StringLiteralPattern();
}
