using System.Text.RegularExpressions;

namespace Vault.Cli;

/// <summary>
/// The command line, parsed by hand (ADR 0015, "Packaging and distribution":
/// no parser package in a binary whose job is holding a bearer token).
/// </summary>
/// <remarks>
/// <para>
/// <c>vault get &lt;reference&gt; [--totp] [--newline] [--url &lt;url&gt;]</c>.
/// Options may come before or after the command, <c>--url</c> takes its value
/// as the next argument or after <c>=</c>, and <c>--</c> ends the options so a
/// reference that starts with <c>-</c> can still be given.
/// </para>
/// <para>
/// An unknown command or option, a missing value, an option given twice, and
/// a missing or extra argument are each a usage error, 100. No diagnostic
/// repeats an argument's value: something typed in the wrong place may be a
/// secret, and stderr is what a CI log keeps. A command or option name is
/// named back only when it has the shape of one.
/// </para>
/// </remarks>
internal sealed partial record CliArguments(
    string Reference,
    bool Totp,
    bool Newline,
    string? Url)
{
    public const string GetCommand = "get";

    public const string TotpOption = "--totp";

    public const string NewlineOption = "--newline";

    public const string Usage =
        "usage: vault get <reference> [--totp] [--newline] [--url <https-url>]";

    private const string EndOfOptions = "--";

    public static CliArguments Parse(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        List<string> positional = [];
        string? url = null;
        bool totp = false;
        bool newline = false;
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
            switch (name)
            {
                case CliEndpoint.Option:
                    Once(url is null, name);
                    if (equals >= 0)
                    {
                        url = argument[(equals + 1)..];
                    }
                    else if (index + 1 < arguments.Count)
                    {
                        url = arguments[++index];
                    }
                    else
                    {
                        throw Failure($"{name} needs a value");
                    }

                    break;

                case TotpOption:
                    Flag(equals, name);
                    Once(!totp, name);
                    totp = true;
                    break;

                case NewlineOption:
                    Flag(equals, name);
                    Once(!newline, name);
                    newline = true;
                    break;

                default:
                    throw Failure(OptionName().IsMatch(name)
                        ? $"unknown option {name}"
                        : "unknown option");
            }
        }

        if (positional.Count == 0)
        {
            throw Failure("no command");
        }

        if (positional[0] != GetCommand)
        {
            throw Failure(CommandName().IsMatch(positional[0])
                ? $"unknown command {positional[0]}"
                : "unknown command");
        }

        return positional.Count switch
        {
            1 => throw Failure("vault get needs a reference"),
            2 => new CliArguments(positional[1], totp, newline, url),
            _ => throw Failure("vault get takes exactly one reference"),
        };
    }

    private static void Flag(int equals, string name)
    {
        if (equals >= 0)
        {
            throw Failure($"{name} takes no value");
        }
    }

    private static void Once(bool first, string name)
    {
        if (!first)
        {
            throw Failure($"{name} is given more than once");
        }
    }

    private static CliFailure Failure(string message)
    {
        return new CliFailure(CliExitCode.Usage, $"{message}; {Usage}");
    }

    [GeneratedRegex("^--?[a-z][a-z0-9-]{0,30}$", RegexOptions.CultureInvariant)]
    private static partial Regex OptionName();

    [GeneratedRegex("^[a-z][a-z0-9-]{0,30}$", RegexOptions.CultureInvariant)]
    private static partial Regex CommandName();
}
