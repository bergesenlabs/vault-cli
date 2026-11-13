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

    /// <summary><c>vault create</c>: a new entry, its values from stdin or the server's generator.</summary>
    Create,

    /// <summary><c>vault set</c>: add or change one field from stdin, keeping every other field.</summary>
    Set,

    /// <summary><c>vault unset</c>: drop one field, keeping every other field.</summary>
    Unset,

    /// <summary><c>vault delete</c>: park an entry for the owner to decide on.</summary>
    Delete,

    /// <summary><c>vault run</c>: a child process with resolved values in its environment.</summary>
    Run,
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
/// <c>vault search &lt;query&gt;</c>, <c>vault create</c>,
/// <c>vault set &lt;reference&gt;</c>, <c>vault unset &lt;reference&gt;</c>,
/// <c>vault delete &lt;reference&gt;</c>, and
/// <c>vault run --secret NAME=&lt;reference&gt;... -- &lt;command&gt;</c>, each with the options its usage
/// line names. No option takes a field's value: a value comes on stdin or from
/// the server's generator (ADR 0015, note of 2026-11-13, "Writes"). Options may come before or after the command, an option that takes
/// a value takes it as the next argument or after <c>=</c>, and <c>--</c> ends
/// the options so a reference or a query that starts with <c>-</c> can still
/// be given. For <c>vault run</c> the first <c>--</c> after the command ends
/// the CLI's own arguments instead, and everything after it is the child's
/// command line, passed on unread.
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
    CliOutputMode Output,
    CreateOptions? Create = null,
    bool Stdin = false,
    bool? Sensitive = null,
    IReadOnlyList<RunSecret>? Secrets = null,
    IReadOnlyList<string>? ChildCommand = null,
    bool AllowInteractiveShell = false)
{
    public const string GetCommand = "get";

    public const string VaultsCommand = "vaults";

    public const string ListCommand = "list";

    public const string SearchCommand = "search";

    public const string CreateCommand = "create";

    public const string SetCommand = "set";

    public const string UnsetCommand = "unset";

    public const string DeleteCommand = "delete";

    public const string RunCommand = "run";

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

    public const string TemplateOption = "--template";

    public const string TitleOption = "--title";

    public const string StdinOption = "--stdin";

    public const string GenerateOption = "--generate";

    public const string StyleOption = "--style";

    public const string LengthOption = "--length";

    public const string WordCountOption = "--word-count";

    public const string CharacterSetsOption = "--character-sets";

    public const string AvoidAmbiguousOption = "--avoid-ambiguous";

    public const string SensitiveOption = "--sensitive";

    public const string PlainOption = "--plain";

    public const string SecretOption = "--secret";

    public const string AllowInteractiveShellOption = "--allow-interactive-shell";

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

    public const string CreateUsage =
        "usage: vault create (--vault <vault> [--collection <collection>] | --collection <collection>)"
        + " --template <template> --title <title> [--stdin]"
        + " [--generate [--style <style>] [--length <n>] [--word-count <n>]"
        + " [--character-sets <set,...>] [--avoid-ambiguous]] [--url <https-url>]"
        + " [--key-file <path> | --key-credential <target>]";

    public const string SetUsage =
        "usage: vault set <reference> --stdin [--sensitive | --plain] [--url <https-url>]"
        + " [--key-file <path> | --key-credential <target>]";

    public const string UnsetUsage =
        "usage: vault unset <reference> [--url <https-url>]"
        + " [--key-file <path> | --key-credential <target>]";

    public const string DeleteUsage =
        "usage: vault delete <entry-reference> [--url <https-url>]"
        + " [--key-file <path> | --key-credential <target>]";

    public const string RunUsage =
        "usage: vault run --secret NAME=<reference> [--secret NAME=<reference>]... [--allow-interactive-shell]"
        + " [--url <https-url>] [--key-file <path> | --key-credential <target>] -- <command> [args...]";

    /// <summary>
    /// The usage line for a failure that cannot be pinned to one command: no
    /// command, an unknown one, or a malformed or unknown option.
    /// </summary>
    public const string Usage =
        "usage: vault <get|vaults|list|search|create|set|unset|delete|run> ...: vault get <reference>,"
        + " vault vaults, vault list --vault <vault>, vault search <query>,"
        + " vault create --template <template> --title <title>, vault set <reference> --stdin,"
        + " vault unset <reference>, vault delete <entry-reference>,"
        + " vault run --secret NAME=<reference> -- <command> [args...]";

    private const string EndOfOptions = "--";

    private static readonly string[] GetOptions = [TotpOption, NewlineOption];

    private static readonly string[] VaultsOptions = [JsonOption, TableOption];

    private static readonly string[] ListingOptions =
        [VaultOption, CollectionOption, LimitOption, CompleteOption, JsonOption, TableOption];

    private static readonly string[] GenerationOptions =
        [StyleOption, LengthOption, WordCountOption, CharacterSetsOption, AvoidAmbiguousOption];

    private static readonly string[] CreateOptionNames =
        [VaultOption, CollectionOption, TemplateOption, TitleOption, StdinOption, GenerateOption, .. GenerationOptions];

    private static readonly string[] SetOptions = [StdinOption, SensitiveOption, PlainOption];

    private static readonly string[] RunOptions = [SecretOption, AllowInteractiveShellOption];

    public static CliArguments Parse(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        List<string> positional = [];
        Dictionary<string, string?> options = new(StringComparer.Ordinal);
        List<string> secrets = [];
        List<string>? childCommand = null;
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
                if (positional is [RunCommand])
                {
                    childCommand = [.. arguments.Skip(index + 1)];
                    break;
                }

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
                case TemplateOption:
                case TitleOption:
                case StyleOption:
                case LengthOption:
                case WordCountOption:
                case CharacterSetsOption:
                    if (options.ContainsKey(name))
                    {
                        throw Failure($"{name} is given more than once", Usage);
                    }

                    value = Value(arguments, ref index, equals, name);
                    break;

                case SecretOption:
                    // The one option given once per value, so it is gathered
                    // rather than refused when repeated.
                    secrets.Add(Value(arguments, ref index, equals, name));
                    options.TryAdd(name, null);
                    continue;

                case TotpOption:
                case NewlineOption:
                case CompleteOption:
                case JsonOption:
                case TableOption:
                case StdinOption:
                case GenerateOption:
                case AvoidAmbiguousOption:
                case SensitiveOption:
                case PlainOption:
                case AllowInteractiveShellOption:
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
            CreateCommand => (CliCommand.Create, CreateUsage, CreateOptionNames, null),
            SetCommand => (CliCommand.Set, SetUsage, SetOptions, "reference"),
            UnsetCommand => (CliCommand.Unset, UnsetUsage, [], "reference"),
            DeleteCommand => (CliCommand.Delete, DeleteUsage, [], "reference"),
            RunCommand => (CliCommand.Run, RunUsage, RunOptions, null),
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

        if (options.ContainsKey(SensitiveOption) && options.ContainsKey(PlainOption))
        {
            throw Failure($"{SensitiveOption} and {PlainOption} cannot be combined", usage);
        }

        if (command == CliCommand.Set && !options.ContainsKey(StdinOption))
        {
            throw Failure($"vault set needs {StdinOption}, because a value never comes on the command line", usage);
        }

        if (command == CliCommand.Run)
        {
            return ParseRun(positional, options, secrets, childCommand);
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
            command == CliCommand.Search ? null : argumentValue,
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
                : CliOutputMode.Automatic,
            command == CliCommand.Create ? ParseCreate(options, usage) : null,
            options.ContainsKey(StdinOption),
            options.ContainsKey(SensitiveOption) ? true
                : options.ContainsKey(PlainOption) ? false
                : null);
    }

    /// <summary>
    /// <c>vault run</c>: at least one <c>--secret</c>, each a portable
    /// environment variable name and a reference, then <c>--</c> and a
    /// command. Whether two names are the same variable, and whether one is
    /// already set, depends on the platform and on the environment, so those
    /// checks are <see cref="ChildEnvironment"/>'s; both still run before any
    /// request.
    /// </summary>
    private static CliArguments ParseRun(
        List<string> positional,
        Dictionary<string, string?> options,
        List<string> secrets,
        List<string>? childCommand)
    {
        if (positional.Count > 1)
        {
            throw Failure($"vault run takes no argument before {EndOfOptions}; the command comes after it", RunUsage);
        }

        if (childCommand is null)
        {
            throw Failure($"vault run needs {EndOfOptions} and then the command to run", RunUsage);
        }

        if (childCommand.Count == 0 || childCommand[0].Length == 0)
        {
            throw Failure($"vault run needs a command after {EndOfOptions}", RunUsage);
        }

        if (secrets.Count == 0)
        {
            throw Failure($"vault run needs at least one {SecretOption}", RunUsage);
        }

        List<RunSecret> parsed = [];
        for (int index = 0; index < secrets.Count; index++)
        {
            string secret = secrets[index];
            int equals = secret.IndexOf('=', StringComparison.Ordinal);
            if (equals < 0 || !RunSecret.IsPortableName(secret[..equals]))
            {
                throw Failure(
                    $"{SecretOption} {index + 1} needs NAME=<reference>, with a NAME of ASCII letters, digits, and"
                        + " underscores that does not start with a digit",
                    RunUsage);
            }

            parsed.Add(new RunSecret(index + 1, secret[..equals], secret[(equals + 1)..]));
        }

        return new CliArguments(
            CliCommand.Run,
            null,
            null,
            false,
            false,
            options.GetValueOrDefault(CliEndpoint.Option),
            options.GetValueOrDefault(KeyFileOption),
            options.GetValueOrDefault(KeyCredentialOption),
            null,
            null,
            null,
            false,
            CliOutputMode.Automatic,
            Secrets: parsed,
            ChildCommand: childCommand,
            AllowInteractiveShell: options.ContainsKey(AllowInteractiveShellOption));
    }

    /// <summary>
    /// What <c>vault create</c> needs beyond its containers: the template and
    /// the title, each required and never only whitespace, and the generation
    /// constraints, which are refused without <c>--generate</c> rather than
    /// sent for the server to refuse. Whether a template, a style, or a set
    /// name exists, and whether a constraint is inside the policy, is the
    /// server's to judge, so each is sent as given.
    /// </summary>
    private static CreateOptions ParseCreate(Dictionary<string, string?> options, string usage)
    {
        if (!options.ContainsKey(VaultOption) && !options.ContainsKey(CollectionOption))
        {
            throw Failure($"vault create needs {VaultOption}, {CollectionOption}, or both", usage);
        }

        string template = Required(options, TemplateOption, "a template", usage);
        string title = Required(options, TitleOption, "a title", usage);
        bool generate = options.ContainsKey(GenerateOption);
        if (!generate && GenerationOptions.FirstOrDefault(options.ContainsKey) is string constraint)
        {
            throw Failure($"{constraint} needs {GenerateOption}", usage);
        }

        string? style = null;
        if (options.TryGetValue(StyleOption, out string? givenStyle))
        {
            style = string.IsNullOrWhiteSpace(givenStyle)
                ? throw Failure($"{StyleOption} needs a style", usage)
                : givenStyle;
        }

        return new CreateOptions(
            template,
            title,
            generate,
            style,
            WholeNumber(options, LengthOption, usage),
            WholeNumber(options, WordCountOption, usage),
            CharacterSets(options, usage),
            options.ContainsKey(AvoidAmbiguousOption));
    }

    private static string Required(Dictionary<string, string?> options, string name, string what, string usage)
    {
        return options.TryGetValue(name, out string? value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw Failure($"vault create needs {name} with {what}", usage);
    }

    /// <summary>
    /// The character sets, separated by commas. An empty name between commas
    /// is refused, because it could only be a typing mistake.
    /// </summary>
    private static string[]? CharacterSets(Dictionary<string, string?> options, string usage)
    {
        if (!options.TryGetValue(CharacterSetsOption, out string? value))
        {
            return null;
        }

        string[] names = [.. (value ?? string.Empty).Split(',').Select(name => name.Trim())];
        return names.Any(name => name.Length == 0)
            ? throw Failure($"{CharacterSetsOption} needs set names separated by commas", usage)
            : names;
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
        return WholeNumber(options, LimitOption, usage);
    }

    /// <summary>
    /// A whole-number option, <c>--limit</c>, <c>--length</c>, or
    /// <c>--word-count</c>, whose range is the server's to judge.
    /// </summary>
    private static int? WholeNumber(Dictionary<string, string?> options, string name, string usage)
    {
        if (!options.TryGetValue(name, out string? value))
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
            ? throw Failure($"{name} is out of range", usage)
            : throw Failure($"{name} needs a whole number", usage);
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

/// <summary>
/// The options of <c>vault create</c> other than its containers.
/// </summary>
internal sealed record CreateOptions(
    string Template,
    string Title,
    bool Generate,
    string? Style,
    int? Length,
    int? WordCount,
    IReadOnlyList<string>? CharacterSets,
    bool AvoidAmbiguous);

/// <summary>
/// One <c>--secret NAME=&lt;reference&gt;</c> of <c>vault run</c>, with its
/// 1-based position, which is how a diagnostic names it: never by its name or
/// its reference, which were typed on the command line.
/// </summary>
internal sealed record RunSecret(int Position, string Name, string Reference)
{
    /// <summary>
    /// A portable environment variable name, <c>[A-Za-z_][A-Za-z0-9_]*</c>,
    /// which every shell can name and every platform can hold.
    /// </summary>
    public static bool IsPortableName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.Length == 0 || char.IsAsciiDigit(name[0]))
        {
            return false;
        }

        foreach (char character in name)
        {
            if (!char.IsAsciiLetterOrDigit(character) && character != '_')
            {
                return false;
            }
        }

        return true;
    }
}
