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
/// run something and exit, and every other form is refused, including many
/// that would in fact run and exit. An earlier rule read each shell's option
/// grammar to find the interactive forms, and four review rounds each found a
/// spelling one shell reads differently from the rest: glued option names,
/// <c>no</c> prefixes, single-dash long options, option name prefixes. What
/// the allowlist guarantees is narrower than "closed": every option it lets
/// through is one of a few spellings compared exactly, so a spelling a shell
/// reads some other way is refused rather than matched, and every command or
/// script it lets through is checked by <see cref="IsOperand"/> and, for a
/// script, by <see cref="IsScriptFile"/>. That each listed spelling means
/// what the shell's documentation says is taken from that documentation.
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
/// <c>-NoLogo</c>, and <c>-ExecutionPolicy</c> with a policy, by the
/// spellings in <see cref="PowerShellSwitches"/>; then <c>-Command</c> or
/// <c>-File</c> with a command or a script. A bare script is not accepted,
/// because PowerShell trims its arguments, reads several dashes and, on every
/// platform, <c>/</c> as a parameter prefix, and Windows PowerShell skips an
/// empty argument, so a bare word is too easily read as something
/// else.</item>
/// </list>
/// <para>
/// Arguments after the command or the script are the child's own.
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
    /// compared without case, each with whether it takes a policy.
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

    /// <summary>The execution policies <c>-ExecutionPolicy</c> may name, compared without case.</summary>
    private static readonly FrozenSet<string> ExecutionPolicies = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase,
        "AllSigned", "Bypass", "Default", "RemoteSigned", "Restricted", "Undefined", "Unrestricted");

    /// <summary>
    /// Windows device names, which name a device in any directory and with
    /// any extension: <c>NUL</c>, <c>CON</c>, <c>nul.txt</c>.
    /// </summary>
    private static readonly FrozenSet<string> WindowsDevices = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase,
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", "CLOCK$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM\u00B9", "COM\u00B2", "COM\u00B3",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT\u00B9", "LPT\u00B2", "LPT\u00B3");

    /// <summary>
    /// The shell's name when the command is a shell in a form the rule does
    /// not allow, and <see langword="null"/> when it may run. A script is
    /// looked up from <paramref name="workingDirectory"/>, the child's.
    /// </summary>
    public static string? Refusal(ResolvedCommand command, IReadOnlyList<string> arguments, string workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(command);
        bool windows = OperatingSystem.IsWindows();
        return Refusal(
            Name(command.Path, windows),
            Name(command.Canonical, windows),
            arguments,
            windows,
            script => IsScriptFile(script, workingDirectory));
    }

    /// <summary>
    /// The rule on the two file names, for each platform's spelling, with
    /// every script taken to be a script file unless
    /// <paramref name="isScript"/> says otherwise.
    /// </summary>
    public static string? Refusal(
        string startedName,
        string canonicalName,
        IReadOnlyList<string> arguments,
        bool windows,
        Func<string, bool>? isScript = null)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        Func<string, bool> script = isScript ?? (_ => true);
        if (IsBusyBox(startedName) || IsBusyBox(canonicalName))
        {
            return BusyBoxRefusal(startedName, arguments, script);
        }

        foreach (string name in new[] { startedName, canonicalName }.Distinct(StringComparer.Ordinal))
        {
            bool refused = (PosixShells.Contains(name) && !PosixAllows(arguments, script))
                || (StrictShells.Contains(name) && !StrictAllows(arguments, script))
                || (PowerShells.Contains(name) && !PowerShellAllows(arguments, script))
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
    /// Whether a word can be a command string or a script without any shell
    /// reading it as an option or as nothing: not empty, no whitespace at
    /// either end (PowerShell trims each argument), and not starting with
    /// <c>-</c>, <c>+</c>, a Unicode hyphen or dash (U+2010 to U+2015, which
    /// PowerShell reads as <c>-</c>), the minus sign U+2212, or, for
    /// PowerShell on every platform, <c>/</c>.
    /// </summary>
    public static bool IsOperand(string word, bool powerShell)
    {
        ArgumentNullException.ThrowIfNull(word);
        if (word.Length == 0 || !string.Equals(word, word.Trim(), StringComparison.Ordinal))
        {
            return false;
        }

        char first = word[0];
        return first is not ('-' or '+' or (>= '\u2010' and <= '\u2015') or '\u2212')
            && !(powerShell && first == '/');
    }

    /// <summary>
    /// Whether a script names, from <paramref name="workingDirectory"/>, a
    /// file a shell reads as a script rather than as a terminal or a stream:
    /// an existing, non-empty file that is not a directory. On Linux and
    /// macOS every link is resolved first, and nothing under <c>/dev</c>,
    /// <c>/proc</c>, or <c>/sys</c> qualifies, which is where
    /// <c>/dev/stdin</c>, <c>/dev/fd/0</c>, and <c>/dev/tty</c> lead. A FIFO,
    /// a socket, or a device node elsewhere has no size, so the non-empty
    /// test refuses it too, and an empty script, which would do nothing, is
    /// refused with it. On Windows a device name such as <c>NUL</c> or
    /// <c>CON</c>, or a <c>\\.\</c> or <c>\\?\</c> path, is refused.
    /// </summary>
    public static bool IsScriptFile(string script, string workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(workingDirectory);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (NamesWindowsDevice(script))
                {
                    return false;
                }

                string full = Path.GetFullPath(Path.Combine(workingDirectory, script));
                if (NamesWindowsDevice(full))
                {
                    return false;
                }

                string target = File.ResolveLinkTarget(full, returnFinalTarget: true)?.FullName ?? full;
                return !NamesWindowsDevice(target) && IsNonEmptyFile(target);
            }

            string? real = ChildCommand.RealPath(Path.Combine(workingDirectory, script));
            return real is not null && !UnderPseudoFileSystem(real) && IsNonEmptyFile(real);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether a Windows path names a device: a <c>\\.\</c> or <c>\\?\</c>
    /// path, in either slash, or a last component that is a device name,
    /// with or without an extension, a colon, or trailing spaces.
    /// </summary>
    public static bool NamesWindowsDevice(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        string slashed = path.Replace('/', '\\');
        if (slashed.StartsWith(@"\\.\", StringComparison.Ordinal) || slashed.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return true;
        }

        string name = slashed[(slashed.LastIndexOf('\\') + 1)..];
        int end = name.IndexOfAny(['.', ':']);
        string stem = (end < 0 ? name : name[..end]).TrimEnd(' ');
        return WindowsDevices.Contains(stem);
    }

    private static bool IsNonEmptyFile(string path)
    {
        FileInfo file = new(path);
        return file.Exists && !file.Attributes.HasFlag(FileAttributes.Directory) && file.Length > 0;
    }

    private static bool UnderPseudoFileSystem(string real)
    {
        foreach (string root in new[] { "/dev", "/proc", "/sys" })
        {
            if (real == root || real.StartsWith(root + "/", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// BusyBox by any of its release names, such as busybox-w32's
    /// <c>busybox64</c> and <c>busybox64u</c>.
    /// </summary>
    private static bool IsBusyBox(string name)
    {
        return name.StartsWith(BusyBox, StringComparison.Ordinal);
    }

    private static string? BusyBoxRefusal(string startedName, IReadOnlyList<string> arguments, Func<string, bool> script)
    {
        if (!IsBusyBox(startedName))
        {
            // Started through a link, BusyBox runs the applet the link names.
            return PosixShells.Contains(startedName) && !PosixAllows(arguments, script) ? startedName : null;
        }

        if (arguments.Count == 0)
        {
            return BusyBox;
        }

        string applet = Path.GetFileName(arguments[0]);
        return PosixShells.Contains(applet) && !PosixAllows([.. arguments.Skip(1)], script) ? applet : null;
    }

    /// <summary>
    /// A POSIX shell: leading <c>-</c> clusters of <c>e</c>, <c>u</c>,
    /// <c>x</c>, and <c>v</c>, and <c>-o name</c> or <c>+o name</c> with a
    /// safe name, then <c>-c</c> and a command, or a script after an
    /// optional <c>--</c>.
    /// </summary>
    private static bool PosixAllows(IReadOnlyList<string> arguments, Func<string, bool> script)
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
            return Command(arguments, index + 1, powerShell: false);
        }

        if (index < arguments.Count && arguments[index] == "--")
        {
            index++;
        }

        return Script(arguments, index, powerShell: false, script);
    }

    /// <summary>
    /// fish, nu, xonsh, and elvish: <c>-c</c> and a command, or a script,
    /// first.
    /// </summary>
    private static bool StrictAllows(IReadOnlyList<string> arguments, Func<string, bool> script)
    {
        return arguments.Count > 0 && arguments[0] == "-c"
            ? Command(arguments, 1, powerShell: false)
            : Script(arguments, 0, powerShell: false, script);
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
    /// <c>-File</c> with a command or a script. Every token is compared
    /// exactly, so a parameter spelt with another dash, with <c>/</c>, or
    /// with whitespace around it is not one of these and is refused.
    /// </summary>
    private static bool PowerShellAllows(IReadOnlyList<string> arguments, Func<string, bool> script)
    {
        int index = 0;
        while (index < arguments.Count && PowerShellSwitches.TryGetValue(arguments[index], out bool takesPolicy))
        {
            if (takesPolicy && (index + 1 >= arguments.Count || !ExecutionPolicies.Contains(arguments[index + 1])))
            {
                return false;
            }

            index += takesPolicy ? 2 : 1;
        }

        if (index >= arguments.Count)
        {
            return false;
        }

        string argument = arguments[index];
        if (argument.Equals("-Command", StringComparison.OrdinalIgnoreCase) || argument.Equals("-c", StringComparison.OrdinalIgnoreCase))
        {
            return Command(arguments, index + 1, powerShell: true);
        }

        if (argument.Equals("-File", StringComparison.OrdinalIgnoreCase) || argument.Equals("-f", StringComparison.OrdinalIgnoreCase))
        {
            return Script(arguments, index + 1, powerShell: true, script);
        }

        return false;
    }

    /// <summary>Whether the argument at <paramref name="index"/> is there and can be a command string.</summary>
    private static bool Command(IReadOnlyList<string> arguments, int index, bool powerShell)
    {
        return index < arguments.Count && IsOperand(arguments[index], powerShell);
    }

    /// <summary>
    /// Whether the argument at <paramref name="index"/> is there, can be a
    /// script's name, and names a script file.
    /// </summary>
    private static bool Script(IReadOnlyList<string> arguments, int index, bool powerShell, Func<string, bool> script)
    {
        return Command(arguments, index, powerShell) && script(arguments[index]);
    }
}
