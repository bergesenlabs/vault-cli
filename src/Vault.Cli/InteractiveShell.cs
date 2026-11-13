using System.Collections.Frozen;

namespace Vault.Cli;

/// <summary>
/// Whether <c>vault run</c>'s target is a shell that would read commands
/// from a terminal or from stdin, which ADR 0015 refuses (113) because it
/// would hand the values to every later command and to shell history.
/// </summary>
/// <remarks>
/// <para>
/// It is decided on the resolved executable, not on the word typed: the file
/// <c>PATH</c> found, and that file with its links resolved, so neither a
/// symbolic link with another name nor a path through <c>..</c> gets a shell
/// past it. Either name being a shell's is enough. On Windows a name is
/// compared without case and without its <c>.exe</c> or <c>.com</c>.
/// </para>
/// <para>
/// Each family has its own grammar for "run this and exit". A POSIX shell
/// is interactive with no operand, or with <c>-i</c> or <c>-s</c>; given
/// <c>-c</c> or a script it is not, and an option the rule does not know is
/// taken to take no value. fish, nu, xonsh, and elvish, whose options are
/// their own, run only with <c>-c</c> and a command, or a script, first.
/// <c>cmd</c> is interactive unless
/// <c>/c</c> or <c>/r</c> comes before any <c>/k</c>. PowerShell is
/// interactive without <c>-Command</c>, <c>-File</c>,
/// <c>-EncodedCommand</c>, <c>-CommandWithArgs</c>, or a positional script
/// or command, with <c>-Command -</c> or <c>-File -</c>, which read stdin,
/// and with <c>-NoExit</c> or <c>-Interactive</c>. A name BusyBox runs as a
/// shell, through a link or as <c>busybox sh</c>, takes the POSIX rule, and
/// <c>busybox</c> alone is refused. Where the PowerShell grammar is in doubt
/// the rule refuses, because <c>--allow-interactive-shell</c> is there for a
/// target that is not what it looks like.
/// </para>
/// </remarks>
internal static class InteractiveShell
{
    private const string BusyBox = "busybox";

    private const string Cmd = "cmd";

    private static readonly FrozenSet<string> PosixShells = FrozenSet.Create(
        StringComparer.Ordinal,
        "sh", "bash", "rbash", "dash", "zsh", "ksh", "ksh93", "mksh", "lksh", "oksh", "pdksh", "yash", "posh",
        "ash", "hush", "csh", "tcsh");

    /// <summary>
    /// Shells that read text glued after <c>-o</c> as the option's name:
    /// zsh and the Korn shells, whose option parsers are <c>getopt</c>'s.
    /// </summary>
    private static readonly FrozenSet<string> GluedNameShells = FrozenSet.Create(
        StringComparer.Ordinal,
        "zsh", "ksh", "ksh93", "mksh", "lksh", "oksh", "pdksh", "posh");

    /// <summary>
    /// Shells that take <c>-o</c>'s value from the next argument and read
    /// text glued after it as more flags, as bash's own source shows with
    /// <c>bash -abouo emacs ignoreeof -hP</c>.
    /// </summary>
    private static readonly FrozenSet<string> GluedFlagsShells = FrozenSet.Create(
        StringComparer.Ordinal,
        "bash", "rbash", "dash", "ash");

    /// <summary>
    /// Shells whose options are their own rather than the POSIX family's,
    /// several of them taking a value and then staying interactive, so only
    /// the two forms that run and exit are let through.
    /// </summary>
    private static readonly FrozenSet<string> StrictShells = FrozenSet.Create(
        StringComparer.Ordinal,
        "fish", "nu", "xonsh", "elvish");

    private static readonly FrozenSet<string> PowerShells = FrozenSet.Create(
        StringComparer.Ordinal,
        "pwsh", "pwsh-preview", "powershell");

    /// <summary>
    /// The shell's name when the command would be an interactive shell, and
    /// <see langword="null"/> when it may run.
    /// </summary>
    public static string? Refusal(ResolvedCommand command, IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(command);
        bool windows = OperatingSystem.IsWindows();
        return Refusal(Name(command.Path, windows), Name(command.Canonical, windows), arguments, windows);
    }

    /// <summary>
    /// The rule on the two file names, for each platform's spelling.
    /// </summary>
    public static string? Refusal(string startedName, string canonicalName, IReadOnlyList<string> arguments, bool windows)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        if (IsBusyBox(startedName) || IsBusyBox(canonicalName))
        {
            return BusyBoxRefusal(startedName, arguments);
        }

        foreach (string name in new[] { startedName, canonicalName }.Distinct(StringComparer.Ordinal))
        {
            bool interactive = (PosixShells.Contains(name) && IsInteractivePosix(arguments, name))
                || (StrictShells.Contains(name) && IsInteractiveStrict(arguments))
                || (PowerShells.Contains(name) && IsInteractivePowerShell(arguments, windows))
                || (windows && name == Cmd && IsInteractiveCmd(arguments));
            if (interactive)
            {
                return name;
            }
        }

        return null;
    }

    /// <summary>
    /// A file name as the rule compares it: as it is on POSIX, and on
    /// Windows in lower case without an <c>.exe</c> or <c>.com</c>.
    /// </summary>
    public static string Name(string path, bool windows)
    {
        string name = Path.GetFileName(path);
        if (!windows)
        {
            return name;
        }

        string extension = Path.GetExtension(name);
        if (extension.Equals(".exe", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".com", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^extension.Length];
        }

        return name.ToLowerInvariant();
    }

    /// <summary>
    /// BusyBox by any of its release names, such as busybox-w32's
    /// <c>busybox64</c> and <c>busybox64u</c>.
    /// </summary>
    private static bool IsBusyBox(string name)
    {
        return name.StartsWith(BusyBox, StringComparison.Ordinal);
    }

    private static string? BusyBoxRefusal(string startedName, IReadOnlyList<string> arguments)
    {
        if (!IsBusyBox(startedName))
        {
            // Started through a link, BusyBox runs the applet the link names.
            return PosixShells.Contains(startedName) && IsInteractivePosix(arguments, startedName) ? startedName : null;
        }

        if (arguments.Count == 0)
        {
            return BusyBox;
        }

        string applet = Path.GetFileName(arguments[0]);
        return PosixShells.Contains(applet) && IsInteractivePosix([.. arguments.Skip(1)], applet) ? applet : null;
    }

    /// <summary>
    /// A POSIX shell's options, up to the first operand: <c>-i</c> or
    /// <c>-s</c> anywhere in a cluster is interactive, <c>-c</c> is a command
    /// string, and an operand is a script. <c>-o</c> and <c>-O</c> take the
    /// next argument, as do bash's <c>--rcfile</c> and <c>--init-file</c>,
    /// zsh's <c>--emulate</c>, and mksh's <c>-T</c>, which names a terminal to
    /// be interactive on. An option named in words, as <c>-o name</c>,
    /// <c>+o noname</c>, or <c>--name</c>, separate or glued, is interactive
    /// when the name is one of zsh's and yash's for <c>-i</c> or <c>-s</c>
    /// (compared as zsh compares them: without case, <c>_</c>, or <c>-</c>),
    /// and any other long option the rule does not know
    /// is refused, because one of those shells may read it as either.
    /// </summary>
    /// <remarks>
    /// Text glued after <c>-o</c> or <c>-O</c> is read two ways. zsh and the
    /// Korn shells take it as the option's name. bash, dash, and BusyBox ash
    /// take the option's value from the next argument and go on reading the
    /// glued letters as more flags, so <c>bash -oi emacs</c> is
    /// <c>-o emacs -i</c>. A shell known to be in one family is read its
    /// way; any other, <c>sh</c> above all, which may be either, is refused
    /// when either reading is interactive.
    /// </remarks>
    private static bool IsInteractivePosix(IReadOnlyList<string> arguments, string shell)
    {
        return (!GluedFlagsShells.Contains(shell) && IsInteractivePosix(arguments, shell, gluedIsName: true))
            || (!GluedNameShells.Contains(shell) && IsInteractivePosix(arguments, shell, gluedIsName: false));
    }

    private static bool IsInteractivePosix(IReadOnlyList<string> arguments, string shell, bool gluedIsName)
    {
        bool terminalOption = shell is "mksh" or "lksh";
        bool command = false;
        int index = 0;
        while (index < arguments.Count)
        {
            string argument = arguments[index];
            if (argument is "--" or "-")
            {
                index++;
                break;
            }

            if (argument.StartsWith("--", StringComparison.Ordinal))
            {
                string name = argument.Split('=', 2)[0];
                switch (name)
                {
                    case "--rcfile" or "--init-file" or "--emulate":
                        index += argument.Contains('=', StringComparison.Ordinal) ? 1 : 2;
                        continue;
                    case "--norc" or "--noprofile" or "--login" or "--posix" or "--restricted" or "--verbose"
                        or "--noediting" or "--debugger":
                        index++;
                        continue;
                    default:
                        return true;
                }
            }

            if (argument.Length < 2 || (argument[0] != '-' && argument[0] != '+'))
            {
                break;
            }

            int values = 0;
            for (int position = 1; position < argument.Length; position++)
            {
                char flag = argument[position];
                if (argument[0] == '-' && flag is 'i' or 's')
                {
                    return true;
                }

                command |= argument[0] == '-' && flag == 'c';
                if (flag is 'o' or 'O' || (terminalOption && flag == 'T'))
                {
                    string glued = argument[(position + 1)..];
                    if (glued.Length > 0 && gluedIsName)
                    {
                        // zsh, ksh93, and mksh read the rest of the cluster as
                        // the option's name, so it is read as that and not
                        // as more flags: a "c" in it is not -c.
                        if (NamesInteractive(glued, argument[0]))
                        {
                            return true;
                        }

                        break;
                    }

                    int value = index + 1 + values;
                    if (flag == 'o' && value < arguments.Count && NamesInteractive(arguments[value], argument[0]))
                    {
                        return true;
                    }

                    values++;
                }
            }

            index += 1 + values;
        }

        return !command && index >= arguments.Count;
    }

    /// <summary>
    /// Whether an option name, given after <c>-o</c> or <c>+o</c> (the
    /// <paramref name="sign"/>), turns on reading commands interactively or
    /// from stdin, as zsh and yash compare names. <c>-o</c> sets the option it
    /// names and <c>+o</c> unsets it, and a <c>no</c> in front of the name
    /// inverts either, so <c>-o shinstdin</c> and <c>+o noshinstdin</c> both
    /// set it, and <c>-o noshinstdin</c> and <c>+o shinstdin</c> both unset it.
    /// </summary>
    private static bool NamesInteractive(string name, char sign)
    {
        string normalized = name.Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .ToLowerInvariant();
        if (sign == '+')
        {
            if (!normalized.StartsWith("no", StringComparison.Ordinal))
            {
                return false;
            }

            normalized = normalized[2..];
        }

        return normalized is "interactive" or "shinstdin" or "stdin";
    }

    /// <summary>
    /// fish, nu, xonsh, and elvish run and exit only when the first argument
    /// is <c>-c</c> (or fish's <c>--command</c>, nu's <c>--commands</c>) with a
    /// command after it, or a script. Every other option is refused, because
    /// several of theirs take a value and then stay, such as fish's
    /// <c>-C</c>, nu's <c>-e</c>, and elvish's <c>-rc</c>.
    /// </summary>
    private static bool IsInteractiveStrict(IReadOnlyList<string> arguments)
    {
        if (arguments.Count == 0)
        {
            return true;
        }

        string first = arguments[0];
        if (first is "-c" or "--command" or "--commands")
        {
            return arguments.Count < 2;
        }

        if (first.StartsWith("--command=", StringComparison.Ordinal)
            || first.StartsWith("--commands=", StringComparison.Ordinal))
        {
            return false;
        }

        return first.StartsWith('-');
    }

    /// <summary>
    /// <c>cmd</c> runs a command and exits after <c>/c</c> or <c>/r</c>, and
    /// stays after <c>/k</c>, whichever comes first, switches being allowed
    /// to run together as in <c>/q/c</c>. Without either it is a prompt.
    /// </summary>
    private static bool IsInteractiveCmd(IReadOnlyList<string> arguments)
    {
        foreach (string argument in arguments)
        {
            for (int slash = argument.IndexOf('/', StringComparison.Ordinal);
                slash >= 0 && slash + 1 < argument.Length;
                slash = argument.IndexOf('/', slash + 1))
            {
                switch (char.ToLowerInvariant(argument[slash + 1]))
                {
                    case 'c' or 'r':
                        return false;
                    case 'k':
                        return true;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// PowerShell's parameters, by the names and the shortest forms
    /// <c>pwsh</c> and <c>powershell</c> accept, written with <c>-</c> or
    /// <c>--</c>, or on Windows with <c>/</c>, with a value as the next
    /// argument or after <c>:</c>.
    /// </summary>
    private static bool IsInteractivePowerShell(IReadOnlyList<string> arguments, bool windows)
    {
        bool stays = false;
        for (int index = 0; index < arguments.Count; index++)
        {
            string argument = arguments[index];
            if (argument == "-")
            {
                return true;
            }

            bool parameter = argument.Length > 1
                && (argument[0] == '-' || (windows && argument[0] == '/'));
            if (!parameter)
            {
                // A positional script for pwsh, a command for powershell.
                return stays;
            }

            string name = argument[0] == '/' ? argument[1..] : argument.TrimStart('-');
            string? inline = null;
            int colon = name.IndexOf(':', StringComparison.Ordinal);
            if (colon >= 0)
            {
                inline = name[(colon + 1)..];
                name = name[..colon];
            }

            name = name.ToLowerInvariant();
            if (Abbreviates(name, "noexit", 3) || name == "i" || Abbreviates(name, "interactive", 3))
            {
                stays = true;
                continue;
            }

            bool readsStdin = name == "c" || Abbreviates(name, "command", 3) || Abbreviates(name, "file", 1);
            bool source = readsStdin
                || name is "cwa" or "e" or "ec"
                || Abbreviates(name, "commandwithargs", 8)
                || Abbreviates(name, "encodedcommand", 8);
            if (source)
            {
                string? value = inline ?? (index + 1 < arguments.Count ? arguments[index + 1] : null);
                return value is null || (readsStdin && value == "-") || stays;
            }

            if (TakesValue(name) && inline is null)
            {
                index++;
            }
        }

        return true;
    }

    private static bool TakesValue(string name)
    {
        return name is "ex" or "ep" or "wd" or "config" or "inp" or "if" or "o" or "of" or "w" or "v" or "ea"
            || Abbreviates(name, "executionpolicy", 2)
            || Abbreviates(name, "workingdirectory", 2)
            || Abbreviates(name, "configurationname", 2)
            || Abbreviates(name, "configurationfile", 2)
            || Abbreviates(name, "custompipename", 2)
            || Abbreviates(name, "inputformat", 2)
            || Abbreviates(name, "outputformat", 1)
            || Abbreviates(name, "windowstyle", 1)
            || Abbreviates(name, "settingsfile", 2)
            || Abbreviates(name, "version", 1)
            || Abbreviates(name, "psconsolefile", 2)
            || Abbreviates(name, "encodedarguments", 3);
    }

    private static bool Abbreviates(string name, string parameter, int shortest)
    {
        return name.Length >= shortest && parameter.StartsWith(name, StringComparison.Ordinal);
    }
}
