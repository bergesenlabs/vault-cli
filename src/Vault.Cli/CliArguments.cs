using System.Globalization;

namespace Vault.Cli;

/// <summary>The commands the CLI defines.</summary>
internal enum CliCommand
{
    /// <summary><c>vault get</c>: one field's value, or one TOTP code.</summary>
    Get,

    /// <summary><c>vault vaults</c>: the vaults and collections the key may see.</summary>
    Vaults,

    /// <summary><c>vault list</c>: the entries in a vault or collection, up to a limit.</summary>
    List,

    /// <summary><c>vault search</c>: the entries matching a query, up to a limit.</summary>
    Search,
}

/// <summary>Which form a listing is written in.</summary>
internal enum CliOutputMode
{
    /// <summary>JSON when stdout is not a terminal, and the table when it is.</summary>
    Automatic,

    /// <summary><c>--json</c>.</summary>
    Json,

    /// <summary><c>--table</c>.</summary>
    Table,
}

/// <summary>
/// The command line, parsed by hand (ADR 0015, "Packaging and distribution":
/// no parser package in a binary whose job is holding a bearer token).
/// </summary>
/// <remarks>
/// <para>
/// <c>vault get &lt;reference&gt;</c>, <c>vault vaults</c>, <c>vault list</c>,
/// and <c>vault search &lt;query&gt;</c>, each with the options its usage line
/// names. Options may come before or after the command, an option that takes
/// a value takes it as the next argument or after <c>=</c>, and <c>--</c> ends
/// the options so a reference or a query that starts with <c>-</c> can still
/// be given.
/// </para>
/// <para>
/// An unknown command or option, an option the command does not take, a
/// missing value, an option given twice, conflicting options, and a missing or
/// extra argument are each a usage error, 100. No diagnostic repeats anything
/// typed on the command line, not even an unknown word that looks like a
/// command or an option name, because a generated passphrase looks exactly
/// like one, and stderr is what a CI log keeps. A diagnostic names only the
/// options and the commands the CLI itself defines.
/// </para>
/// </remarks>
internal sealed record CliArguments(
    CliCommand Command,
    string? Reference,
    string? Query,
    bool Totp,
    bool Newline,
    string? Url,
    string? KeyFile,
    string? KeyCredential,
    string? Vault,
    string? Collection,
    int? Limit,
    bool Complete,
    CliOutputMode Output)
{
    public const string GetCommand = "get";

    public const string VaultsCommand = "vaults";

    public const string ListCommand = "list";

    public const string SearchCommand = "search";

    public const string TotpOption = "--totp";

    public const string NewlineOption = "--newline";

    public const string KeyFileOption = "--key-file";

    public const string KeyCredentialOption = "--key-credential";

    public const string VaultOption = "--vault";

    public const string CollectionOption = "--collection";

    public const string LimitOption = "--limit";

    public const string CompleteOption = "--complete";

    public const string JsonOption = "--json";

    public const string TableOption = "--table";

    public const string GetUsage =
        "usage: vault get <reference> [--totp] [--newline] [--url <https-url>]"
        + " [--key-file <path> | --key-credential <target>]";

    public const string VaultsUsage =
        "usage: vault vaults [--json | --table] [--url <https-url>]"
        + " [--key-file <path> | --key-credential <target>]";

    public const string ListUsage =
        "usage: vault list --vault <vault> [--collection <collection>] [--limit <n>] [--complete]"
        + " [--json | --table] [--url <https-url>]"
        + " [--key-file <path> | --key-credential <target>]";

    public const string SearchUsage =
        "usage: vault search <query> [--vault <vault>] [--collection <collection>] [--limit <n>]"
        + " [--complete] [--json | --table] [--url <https-url>]"
        + " [--key-file <path> | --key-credential <target>]";

    /// <summary>
    /// The usage line for a failure that cannot be pinned to one command: no
    /// command, an unknown one, or a malformed or unknown option.
    /// </summary>
    public const string Usage =
        "usage: vault <get|vaults|list|search> ...: vault get <reference>, vault vaults,"
        + " vault list --vault <vault>, vault search <query>";

    private const string EndOfOptions = "--";

    private static readonly string[] GetOptions = [TotpOption, NewlineOption];

    private static readonly string[] VaultsOptions = [JsonOption, TableOption];

    private static readonly string[] ListingOptions =
        [VaultOption, CollectionOption, LimitOption, CompleteOption, JsonOption, TableOption];

    public static CliArguments Parse(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        List<string> positional = [];
        Dictionary<string, string?> options = new(StringComparer.Ordinal);
        bool optionsEnded = false;

        for (int index = 0; index < arguments.Count; index++)
        {
            string argument = arguments[index];
            if (optionsEnded || argument.Length < 2 || argument[0] != '-')
            {
                positional.Add(argument);
                continue;
            }

            if (argument == EndOfOptions)
            {
                optionsEnded = true;
                continue;
            }

            int equals = argument.IndexOf('=', StringComparison.Ordinal);
            string name = equals < 0 ? argument : argument[..equals];
            string? value;
            switch (name)
            {
                case CliEndpoint.Option:
                case KeyFileOption:
                case KeyCredentialOption:
                case VaultOption:
                case CollectionOption:
                case LimitOption:
                    if (options.ContainsKey(name))
                    {
                        throw Failure($"{name} is given more than once", Usage);
                    }

                    value = Value(arguments, ref index, equals, name);
                    break;

                case TotpOption:
                case NewlineOption:
                case CompleteOption:
                case JsonOption:
                case TableOption:
                    if (equals >= 0)
                    {
                        throw Failure($"{name} takes no value", Usage);
                    }

                    value = null;
                    break;

                default:
                    throw Failure("unknown option", Usage);
            }

            if (!options.TryAdd(name, value))
            {
                throw Failure($"{name} is given more than once", Usage);
            }
        }

        if (positional.Count == 0)
        {
            throw Failure("no command", Usage);
        }

        string commandName = positional[0];
        (CliCommand command, string usage, string[] accepted, string? argumentName) = commandName switch
        {
            GetCommand => (CliCommand.Get, GetUsage, GetOptions, "reference"),
            VaultsCommand => (CliCommand.Vaults, VaultsUsage, VaultsOptions, null),
            ListCommand => (CliCommand.List, ListUsage, ListingOptions, null),
            SearchCommand => (CliCommand.Search, SearchUsage, ListingOptions, "query"),
            _ => throw Failure("unknown command", Usage),
        };

        foreach (string option in options.Keys)
        {
            if (option is not CliEndpoint.Option and not KeyFileOption and not KeyCredentialOption
                && !accepted.Contains(option))
            {
                throw Failure($"vault {commandName} does not take {option}", usage);
            }
        }

        if (options.ContainsKey(JsonOption) && options.ContainsKey(TableOption))
        {
            throw Failure($"{JsonOption} and {TableOption} cannot be combined", usage);
        }

        int expected = argumentName is null ? 1 : 2;
        if (positional.Count < expected)
        {
            throw Failure($"vault {commandName} needs a {argumentName}", usage);
        }

        if (positional.Count > expected)
        {
            throw Failure(
                argumentName is null
                    ? $"vault {commandName} takes no argument"
                    : $"vault {commandName} takes exactly one {argumentName}",
                usage);
        }

        string? argumentValue = argumentName is null ? null : positional[1];
        return new CliArguments(
            command,
            command == CliCommand.Get ? argumentValue : null,
            command == CliCommand.Search ? argumentValue : null,
            options.ContainsKey(TotpOption),
            options.ContainsKey(NewlineOption),
            options.GetValueOrDefault(CliEndpoint.Option),
            options.GetValueOrDefault(KeyFileOption),
            options.GetValueOrDefault(KeyCredentialOption),
            ContainerName(options, VaultOption, usage),
            ContainerName(options, CollectionOption, usage),
            ParseLimit(options, usage),
            options.ContainsKey(CompleteOption),
            options.ContainsKey(JsonOption) ? CliOutputMode.Json
                : options.ContainsKey(TableOption) ? CliOutputMode.Table
                : CliOutputMode.Automatic);
    }

    /// <summary>
    /// A vault or collection, by id or name. One that is empty or only
    /// whitespace can name nothing, so it is refused before any request.
    /// </summary>
    private static string? ContainerName(Dictionary<string, string?> options, string name, string usage)
    {
        if (!options.TryGetValue(name, out string? value))
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(value)
            ? throw Failure($"{name} needs an id or a name", usage)
            : value;
    }

    /// <summary>
    /// The limit, as a whole number. Its range is the server's to judge, so a
    /// limit below 1 or above the endpoint's maximum is sent as given and the
    /// server's refusal is reported. Only text that is not a whole number in
    /// the 32-bit range is refused here: the server's parameter could not
    /// bind it either, so it could not be sent as a limit.
    /// </summary>
    private static int? ParseLimit(Dictionary<string, string?> options, string usage)
    {
        if (!options.TryGetValue(LimitOption, out string? value))
        {
            return null;
        }

        if (int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int limit))
        {
            return limit;
        }

        return System.Numerics.BigInteger.TryParse(
                value,
                NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture,
                out _)
            ? throw Failure($"{LimitOption} is out of range", usage)
            : throw Failure($"{LimitOption} needs a whole number", usage);
    }

    /// <summary>
    /// An option's value, after <c>=</c> or as the next argument. A value
    /// after <c>=</c> may be empty, which the option's own rule then judges.
    /// </summary>
    private static string Value(IReadOnlyList<string> arguments, ref int index, int equals, string name)
    {
        string argument = arguments[index];
        if (equals >= 0)
        {
            return argument[(equals + 1)..];
        }

        if (index + 1 < arguments.Count)
        {
            return arguments[++index];
        }

        throw Failure($"{name} needs a value", Usage);
    }

    private static CliFailure Failure(string message, string usage)
    {
        return new CliFailure(CliExitCode.Usage, $"{message}; {usage}");
    }
}
