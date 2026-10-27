namespace Vault.Cli.Tests;

/// <summary>
/// Reads files from the checkout rather than the build output, for the
/// tests that hold the CLI to <c>docs/cli.md</c> and to its own project file.
/// </summary>
internal static class RepositoryFiles
{
    private const string SolutionFile = "Vault.Cli.slnx";

    public static string Root { get; } = Locate();

    public static string ReadAllText(string relativePath)
    {
        return File.ReadAllText(Path.Combine(Root, relativePath));
    }

    /// <summary>
    /// The rows of the one Markdown table whose header row is exactly
    /// <paramref name="header"/>, each cell trimmed. The header must appear
    /// once, outside any fenced block or HTML comment, so a copy in an example
    /// or a table commented out cannot stand in for the live one. The tables
    /// this reads hold no escaped pipe, so a row splits on every one.
    /// </summary>
    public static IReadOnlyList<string[]> TableRows(string relativePath, string header)
    {
        string[] lines = ReadAllText(relativePath).Split('\n');
        int start = Assert.Single(
            Enumerable.Range(0, lines.Length),
            index => lines[index].TrimEnd() == header);
        bool fenced = false;
        bool commented = false;
        for (int index = 0; index < start; index++)
        {
            string line = lines[index].TrimStart();
            fenced ^= line.StartsWith("```", StringComparison.Ordinal);
            commented = line.Contains("<!--", StringComparison.Ordinal)
                ? !line.Contains("-->", StringComparison.Ordinal)
                : commented && !line.Contains("-->", StringComparison.Ordinal);
        }

        Assert.False(fenced, $"The table headed {header} in {relativePath} is inside a fenced block.");
        Assert.False(commented, $"The table headed {header} in {relativePath} is inside an HTML comment.");

        List<string[]> rows = [];
        for (int index = start + 2; index < lines.Length && lines[index].StartsWith('|'); index++)
        {
            string line = lines[index].TrimEnd();
            rows.Add([.. line[1..^1].Split('|').Select(cell => cell.Trim())]);
        }

        Assert.NotEmpty(rows);
        return rows;
    }

    private static string Locate()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, SolutionFile)))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException(
            $"Could not find {SolutionFile} above {AppContext.BaseDirectory}.");
    }
}
