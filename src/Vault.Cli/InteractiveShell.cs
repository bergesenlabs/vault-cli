using System.Collections.Frozen;

namespace Vault.Cli;

/// <summary>
/// Whether <c>vault run</c>'s target is a shell in a form other than one that
/// runs a command or a script and exits. ADR 0015 refuses an interactive shell
/// (113) because it would hand the values to every later command and to shell
/// history.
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
/// The rule is an allowlist. A shell is let through only in a few forms that
/// run something and exit by construction, and every other form is refused,
/// including many that would in fact run and exit. An earlier rule read each
/// shell's option grammar to find the interactive forms, and four review
/// rounds each found a spelling one shell reads differently from the rest:
/// glued option names, <c>no</c> prefixes, single-dash long options, option
/// name prefixes. A list of what is allowed has no such gap, and
/// <c>--allow-interactive-shell</c> is there for a form it does not list.
/// </para>
/// <list type="bullet">
/// <item>POSIX shells: leading <c>-</c> clusters of <c>e</c>, <c>u</c>,
/// <c>x</c>, and <c>v</c> only, and <c>-o name</c> or <c>+o name</c> as two
/// arguments with a name from <see cref="SafeOptionNames"/>; then
/// <c>-c</c> and a command, or a script, after an optional <c>--</c>.</item>
/// <item>fish, nu, xonsh, elvish: <c>-c</c> and a command, or a script,
/// first.</item>
/// <item><c>cmd</c>, on Windows: switches from <see cref="SafeCmdSwitches"/>,
/// then <c>/c</c> or <c>/r</c> as an argument of its own.</item>
/// <item>PowerShell: <c>-NoProfile</c>, <c>-NonInteractive</c>,
/// <c>-NoLogo</c>, and <c>-ExecutionPolicy</c> with its value, by the
/// spellings in <see cref="PowerShellSwitches"/>; then <c>-Command</c> or
/// <c>-File</c> with a value other than <c>-</c>, or a script.</item>
/// </list>
/// <para>
/// A command or a script never starts with <c>-</c> or <c>+</c> (for
/// PowerShell on Windows, <c>/</c>), so it cannot be an option read another
/// way. Arguments after the command or the script are the child's own.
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

    private static readonly FrozenSet<string> StrictShells = FrozenSet.Create(
        StringComparer.Ordinal,
        "fish", "nu", "xonsh", "elvish");

    private static readonly FrozenSet<string> PowerShells = FrozenSet.Create(
        StringComparer.Ordinal,
        "pwsh", "pwsh-preview", "powershell");

    /// <summary>
    /// The option names a POSIX shell may be given with <c>-o</c> or
    /// <c>+o</c>, compared exactly.
    /// </summary>
    private static readonly FrozenSet<string> SafeOptionNames = FrozenSet.Create(
        StringComparer.Ordinal,
        "errexit", "nounset", "pipefail", "xtrace", "verbose");

    /// <summary>The <c>cmd</c> switches allowed before <c>/c</c> or <c>/r</c>, compared without case.</summary>
    private static readonly FrozenSet<string> SafeCmdSwitches = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase,
        "/d", "/q", "/s", "/a", "/u", "/e:on", "/e:off", "/v:on", "/v:off", "/f:on", "/f:off");

    /// <summary>
    /// The PowerShell parameters allowed before the command or the file,
    /// compared without case, each with whether it takes a value.
    /// </summary>
    private static readonly FrozenDictionary<string, bool> PowerShellSwitches = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
    {
        ["-NoProfile"] = false,
        ["-nop"] = false,
        ["-NonInteractive"] = false,
        ["-noni"] = false,
        ["-NoLogo"] = false,
        ["-nol"] = false,
        ["-ExecutionPolicy"] = true,
        ["-ep"] = true,
        ["-ex"] = true,
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The shell's name when the command is a shell in a form the rule does
    /// not allow, and <see langword="null"/> when it may run.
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
            bool refused = (PosixShells.Contains(name) && !PosixAllows(arguments))
                || (StrictShells.Contains(name) && !StrictAllows(arguments))
                || (PowerShells.Contains(name) && !PowerShellAllows(arguments, windows))
                || (windows && name == Cmd && !CmdAllows(arguments));
            if (refused)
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
            return PosixShells.Contains(startedName) && !PosixAllows(arguments) ? startedName : null;
        }

        if (arguments.Count == 0)
        {
            return BusyBox;
        }

        string applet = Path.GetFileName(arguments[0]);
        return PosixShells.Contains(applet) && !PosixAllows([.. arguments.Skip(1)]) ? applet : null;
    }

    /// <summary>
    /// A POSIX shell: leading <c>-</c> clusters of <c>e</c>, <c>u</c>,
    /// <c>x</c>, and <c>v</c>, and <c>-o name</c> or <c>+o name</c> with a
    /// safe name, then <c>-c</c> and a command, or a script, after an
    /// optional <c>--</c>.
    /// </summary>
    private static bool PosixAllows(IReadOnlyList<string> arguments)
    {
        int index = 0;
        while (index < arguments.Count)
        {
            string argument = arguments[index];
            if (argument is "-o" or "+o" && index + 1 < arguments.Count && SafeOptionNames.Contains(arguments[index + 1]))
            {
                index += 2;
            }
            else if (argument.Length > 1 && argument[0] == '-' && argument.AsSpan(1).IndexOfAnyExcept("euxv") < 0)
            {
                index++;
            }
            else
            {
                break;
            }
        }

        if (index < arguments.Count && arguments[index] == "-c")
        {
            return IsOperand(arguments, index + 1);
        }

        if (index < arguments.Count && arguments[index] == "--")
        {
            index++;
        }

        return IsOperand(arguments, index);
    }

    /// <summary>
    /// fish, nu, xonsh, and elvish: <c>-c</c> and a command, or a script,
    /// first.
    /// </summary>
    private static bool StrictAllows(IReadOnlyList<string> arguments)
    {
        return arguments.Count > 0 && arguments[0] == "-c"
            ? IsOperand(arguments, 1)
            : IsOperand(arguments, 0);
    }

    /// <summary>
    /// <c>cmd</c>: switches from the safe set, each an argument of its own,
    /// then <c>/c</c> or <c>/r</c> as an argument of its own.
    /// </summary>
    private static bool CmdAllows(IReadOnlyList<string> arguments)
    {
        foreach (string argument in arguments)
        {
            if (argument.Equals("/c", StringComparison.OrdinalIgnoreCase)
                || argument.Equals("/r", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!SafeCmdSwitches.Contains(argument))
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// PowerShell: parameters from the safe set, then <c>-Command</c> or
    /// <c>-File</c> with a value other than <c>-</c>, or a script.
    /// </summary>
    private static bool PowerShellAllows(IReadOnlyList<string> arguments, bool windows)
    {
        int index = 0;
        while (index < arguments.Count && PowerShellSwitches.TryGetValue(arguments[index], out bool takesValue))
        {
            index += takesValue ? 2 : 1;
        }

        if (index >= arguments.Count)
        {
            return false;
        }

        string argument = arguments[index];
        if (argument.Equals("-Command", StringComparison.OrdinalIgnoreCase)
            || argument.Equals("-c", StringComparison.OrdinalIgnoreCase)
            || argument.Equals("-File", StringComparison.OrdinalIgnoreCase)
            || argument.Equals("-f", StringComparison.OrdinalIgnoreCase))
        {
            return index + 1 < arguments.Count && arguments[index + 1] != "-";
        }

        return !argument.StartsWith('-') && !(windows && argument.StartsWith('/'));
    }

    /// <summary>
    /// Whether the argument at <paramref name="index"/> is there and cannot
    /// be read as an option: a command string or a script.
    /// </summary>
    private static bool IsOperand(IReadOnlyList<string> arguments, int index)
    {
        return index < arguments.Count
            && !arguments[index].StartsWith('-')
            && !arguments[index].StartsWith('+');
    }
}
