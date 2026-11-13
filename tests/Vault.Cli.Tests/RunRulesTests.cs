using System.Runtime.InteropServices;

namespace Vault.Cli.Tests;

/// <summary>
/// The rules <c>vault run</c> decides without starting anything: its command
/// line, the order the child's environment is built in, the interactive-shell
/// rule for each shell family, the exit-status fold, and where a signal goes
/// before and after the start.
/// </summary>
public sealed class RunRulesTests
{
    private static readonly RunSecret[] OneSecret = [new(1, "TOKEN", RunHarness.Reference())];

    [Theory]
    [InlineData("run --secret A=x", "vault run needs -- and then the command to run")]
    [InlineData("run --secret A=x --", "vault run needs a command after --")]
    [InlineData("run -- tool", "vault run needs at least one --secret")]
    [InlineData("run extra --secret A=x -- tool", "vault run takes no argument before --; the command comes after it")]
    [InlineData("run --secret A -- tool", "--secret 1 needs NAME=<reference>")]
    [InlineData("run --secret A=x --secret =y -- tool", "--secret 2 needs NAME=<reference>")]
    [InlineData("run --secret A-B=x -- tool", "--secret 1 needs NAME=<reference>")]
    [InlineData("run --secret 9A=x -- tool", "--secret 1 needs NAME=<reference>")]
    [InlineData("run --secret É=x -- tool", "--secret 1 needs NAME=<reference>")]
    [InlineData("run --allow-interactive-shell=yes --secret A=x -- tool", "--allow-interactive-shell takes no value")]
    [InlineData("run --secret A=x --totp -- tool", "vault run does not take --totp")]
    [InlineData("get x/y --secret A=x", "vault get does not take --secret")]
    [InlineData("get x/y --allow-interactive-shell", "vault get does not take --allow-interactive-shell")]
    public void AMalformedRunIsAUsageError(string line, string expected)
    {
        CliFailure failure = Assert.Throws<CliFailure>(() => CliArguments.Parse(line.Split(' ')));

        Assert.Equal(CliExitCode.Usage, failure.Code);
        Assert.StartsWith(expected, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EverythingAfterTheFirstSeparatorIsTheChildsUnread()
    {
        CliArguments arguments = CliArguments.Parse(
        [
            "--url", "https://vault.test", "run", "--secret", "A=x/y", "--secret=B=p/q/r", "--allow-interactive-shell",
            "--", "tool", "--secret", "C=z", "--", "--url", "-",
        ]);

        Assert.Equal(CliCommand.Run, arguments.Command);
        Assert.Equal("https://vault.test", arguments.Url);
        Assert.True(arguments.AllowInteractiveShell);
        Assert.Equal([new RunSecret(1, "A", "x/y"), new RunSecret(2, "B", "p/q/r")], arguments.Secrets!);
        Assert.Equal(["tool", "--secret", "C=z", "--", "--url", "-"], arguments.ChildCommand!);
    }

    [Theory]
    [InlineData("A", true)]
    [InlineData("_", true)]
    [InlineData("_9", true)]
    [InlineData("a_Z9", true)]
    [InlineData("", false)]
    [InlineData("9", false)]
    [InlineData("A-B", false)]
    [InlineData("A B", false)]
    [InlineData("A.B", false)]
    [InlineData("Ä", false)]
    [InlineData("A\u0660", false)]
    public void ANameIsPortable(string name, bool portable)
    {
        Assert.Equal(portable, RunSecret.IsPortableName(name));
    }

    /// <summary>
    /// The fixed order: the credential variables leave first, the collision
    /// check runs on what is left, and the values go in last.
    /// </summary>
    [Fact]
    public void TheEnvironmentIsBuiltInTheFixedOrder()
    {
        Dictionary<string, string> parent = new(StringComparer.Ordinal)
        {
            ["PATH"] = "/usr/bin",
            [CliCredential.KeyVariable] = "parent-key",
            [CliCredential.KeyFileVariable] = "/run/key",
            [CliCredential.KeyCredentialVariable] = "target",
            ["vault_agent_key"] = "another variable on POSIX",
        };
        RunSecret[] secrets = [new(1, CliCredential.KeyVariable, "a/b"), new(2, "DB", "c/d")];

        Dictionary<string, string> inherited = ChildEnvironment.Inherited(parent, secrets, StringComparer.Ordinal);
        ChildEnvironment.Place(inherited, secrets, ["child-key", "db-value"]);

        Assert.Equal(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["PATH"] = "/usr/bin",
                ["vault_agent_key"] = "another variable on POSIX",
                [CliCredential.KeyVariable] = "child-key",
                ["DB"] = "db-value",
            },
            inherited);
        Assert.Equal(5, parent.Count);
    }

    /// <summary>
    /// On Windows a name is not case-sensitive, so a credential variable in
    /// any case is stripped, two names differing in case are one, and a name
    /// collides with a variable spelled in another case.
    /// </summary>
    [Fact]
    public void OnWindowsNamesCompareWithoutCase()
    {
        Dictionary<string, string> parent = new(StringComparer.Ordinal)
        {
            ["Path"] = @"C:\Windows",
            ["vault_agent_key"] = "parent-key",
            ["Vault_Agent_Key_Credential"] = "target",
        };

        Dictionary<string, string> inherited = ChildEnvironment.Inherited(parent, OneSecret, StringComparer.OrdinalIgnoreCase);
        CliFailure duplicate = Assert.Throws<CliFailure>(() => ChildEnvironment.Inherited(
            parent,
            [new RunSecret(1, "Token", "a/b"), new RunSecret(2, "TOKEN", "c/d")],
            StringComparer.OrdinalIgnoreCase));
        CliFailure collision = Assert.Throws<CliFailure>(() => ChildEnvironment.Inherited(
            parent,
            [new RunSecret(1, "PATH", "a/b")],
            StringComparer.OrdinalIgnoreCase));
        Dictionary<string, string> posix = ChildEnvironment.Inherited(
            parent,
            [new RunSecret(1, "Token", "a/b"), new RunSecret(2, "TOKEN", "c/d"), new RunSecret(3, "PATH", "e/f")],
            StringComparer.Ordinal);

        Assert.Equal(["Path"], inherited.Keys);
        Assert.Equal(CliExitCode.Usage, duplicate.Code);
        Assert.Equal(
            "--secret 2 names the same variable as --secret 1, and names differing only in case are one variable here",
            duplicate.Message);
        Assert.Equal(CliExitCode.Usage, collision.Code);
        Assert.Equal(
            "--secret 1 names a variable the environment already has, and vault run never replaces one;"
                + " unset it first or choose another name",
            collision.Message);
        Assert.Equal(["Path", "vault_agent_key", "Vault_Agent_Key_Credential"], posix.Keys);
    }

    [Fact]
    public void ADuplicateOnPosixNamesBothPositions()
    {
        CliFailure failure = Assert.Throws<CliFailure>(() => ChildEnvironment.Inherited(
            new Dictionary<string, string>(),
            [new RunSecret(1, "A", "a/b"), new RunSecret(2, "B", "c/d"), new RunSecret(3, "A", "e/f")],
            StringComparer.Ordinal));

        Assert.Equal("--secret 3 names the same variable as --secret 1", failure.Message);
    }

    [Fact]
    public void PlacingFewerValuesThanNamesIsAnInternalError()
    {
        CliFailure failure = Assert.Throws<CliFailure>(() => ChildEnvironment.Place([], OneSecret, []));

        Assert.Equal(CliExitCode.Internal, failure.Code);
    }

    /// <summary>
    /// The POSIX family is an allowlist: leading <c>-</c> clusters of
    /// <c>e</c>, <c>u</c>, <c>x</c>, and <c>v</c>, and <c>-o</c> or <c>+o</c>
    /// with a safe name as a separate argument, then <c>-c</c> and a command,
    /// or a script after an optional <c>--</c>. Everything else is refused,
    /// including forms that would run and exit.
    /// </summary>
    [Theory]
    [InlineData("bash", "-c true", false)]
    [InlineData("bash", "-c 'x'", false)]
    [InlineData("bash", "script.sh", false)]
    [InlineData("bash", "-x script.sh", false)]
    [InlineData("bash", "-eu script.sh", false)]
    [InlineData("bash", "-e -u -x -v script.sh", false)]
    [InlineData("bash", "-o errexit script.sh", false)]
    [InlineData("bash", "-o pipefail -c 'x' a b", false)]
    [InlineData("bash", "+o xtrace -eux -c true", false)]
    [InlineData("bash", "-- script.sh", false)]
    [InlineData("sh", "script.sh", false)]
    [InlineData("sh", "-c 'exit 0' -s", false)]
    [InlineData("zsh", "-- script.zsh", false)]
    [InlineData("zsh", "-o errexit x", false)]
    [InlineData("csh", "-c true", false)]
    [InlineData("yash", "-o nounset -c true", false)]
    [InlineData("bash", "", true)]
    [InlineData("bash", "-i", true)]
    [InlineData("bash", "-s", true)]
    [InlineData("bash", "-s script.sh", true)]
    [InlineData("bash", "-l", true)]
    [InlineData("bash", "--login", true)]
    [InlineData("bash", "--norc --noprofile", true)]
    [InlineData("bash", "-x", true)]
    [InlineData("bash", "-xi -c true", true)]
    [InlineData("bash", "-c -i", true)]
    [InlineData("bash", "-c", true)]
    [InlineData("bash", "-o errexit", true)]
    [InlineData("bash", "-o errexit -- -script.sh", true)]
    [InlineData("bash", "+o posix", true)]
    [InlineData("bash", "-o Errexit script.sh", true)]
    [InlineData("bash", "--rcfile x", true)]
    [InlineData("bash", "--rcfile=x", true)]
    [InlineData("bash", "--", true)]
    [InlineData("bash", "+i", true)]
    [InlineData("zsh", "", true)]
    [InlineData("dash", "-i script.sh", true)]
    [InlineData("bash", "--interactive", true)]
    [InlineData("bash", "--interactive script.sh", true)]
    [InlineData("bash", "--unknown script.sh", true)]
    [InlineData("zsh", "--shin-stdin x", true)]
    [InlineData("zsh", "--shinstdin x", true)]
    [InlineData("zsh", "--SHIN_STDIN x", true)]
    [InlineData("zsh", "-o shinstdin x", true)]
    [InlineData("zsh", "-o SHIN_STDIN x", true)]
    [InlineData("zsh", "-o Interactive -c true", true)]
    [InlineData("zsh", "+o noshinstdin x", true)]
    [InlineData("zsh", "+o nointeractive -c true", true)]
    [InlineData("zsh", "+o NO_SHIN_STDIN x", true)]
    [InlineData("zsh", "+onoshinstdin x", true)]
    [InlineData("zsh", "+xonoshinstdin x", true)]
    [InlineData("zsh", "+oNO_INTERACTIVE -c true", true)]
    [InlineData("yash", "+o nostdin x", true)]
    [InlineData("bash", "-oi emacs", true)]
    [InlineData("bash", "-oi emacs script.sh", true)]
    [InlineData("bash", "-ox errexit", true)]
    [InlineData("bash", "-Os extglob", true)]
    [InlineData("bash", "-Os extglob script.sh", true)]
    [InlineData("bash", "-oo errexit shinstdin script.sh", true)]
    [InlineData("dash", "-oi errexit", true)]
    [InlineData("sh", "-oi errexit", true)]
    [InlineData("sh", "-ox errexit", true)]
    [InlineData("sh", "-oerrexit script.sh", true)]
    [InlineData("yash", "--stdin x", true)]
    [InlineData("yash", "-o stdin x", true)]
    [InlineData("zsh", "-ocorrect", true)]
    [InlineData("zsh", "-onoclobber", true)]
    [InlineData("zsh", "-oSHINSTDIN -- x", true)]
    [InlineData("ksh", "-onoclobber", true)]
    [InlineData("zsh", "-oInteractive -c true", true)]
    [InlineData("zsh", "--emulate sh", true)]
    [InlineData("zsh", "--emulate=sh", true)]
    [InlineData("mksh", "-T 3", true)]
    [InlineData("lksh", "-T 3", true)]
    [InlineData("tcsh", "", true)]
    [InlineData("pwsh", "", true)]

    // Review round 8: bypasses of the grammar-reading rule.
    [InlineData("bash", "-norc", true)]
    [InlineData("bash", "-norc script.sh", true)]
    [InlineData("rbash", "-protected", true)]
    [InlineData("bash", "+s foo", true)]
    [InlineData("sh", "+s foo", true)]
    [InlineData("ash", "+i x", true)]
    [InlineData("ash", "-x-c true", true)]
    [InlineData("zsh", "-O -s x", true)]
    [InlineData("zsh", "-Os x", true)]
    [InlineData("zsh", "-Oi script.zsh", true)]
    [InlineData("yash", "-o st x", true)]
    [InlineData("yash", "-o inte x", true)]
    [InlineData("yash", "+o nost x", true)]
    [InlineData("yash", "-o s.t.d.i.n x", true)]

    // Allowed by the grammar-reading rule, outside the allowlist since round 8.
    [InlineData("bash", "-ec true", true)]
    [InlineData("bash", "-O extglob -c true", true)]
    [InlineData("bash", "--rcfile x script.sh", true)]
    [InlineData("bash", "--init-file x script.sh", true)]
    [InlineData("bash", "- script.sh", true)]
    [InlineData("bash", "+x script.sh", true)]
    [InlineData("bash", "-C script.sh", true)]
    [InlineData("bash", "--norc --noprofile script.sh", true)]
    [InlineData("bash", "--login -c true", true)]
    [InlineData("zsh", "+o shinstdin x", true)]
    [InlineData("zsh", "-o noshinstdin x", true)]
    [InlineData("zsh", "-onointeractive x", true)]
    [InlineData("zsh", "+o noerrexit x", true)]
    [InlineData("bash", "-ox errexit script.sh", true)]
    [InlineData("bash", "-oo errexit nounset script.sh", true)]
    [InlineData("ksh", "-oerrexit script.ksh", true)]
    [InlineData("zsh", "-oerrexit script.zsh", true)]
    [InlineData("zsh", "-xoerrexit script.zsh", true)]
    [InlineData("zsh", "--emulate sh script.zsh", true)]
    [InlineData("mksh", "-T 3 script.sh", true)]
    [InlineData("python3", "", false)]
    [InlineData("notashell", "", false)]
    public void TheShellRuleOnPosix(string name, string arguments, bool refused)
    {
        string? refusal = InteractiveShell.Refusal(name, name, Split(arguments), windows: false);

        Assert.Equal(refused ? name : null, refusal);
    }

    /// <summary>
    /// fish, nu, xonsh, and elvish run only as <c>-c</c> and a command, or a
    /// script, first; every other option is refused.
    /// </summary>
    [Theory]
    [InlineData("fish", "-c true", false)]
    [InlineData("fish", "-c x", false)]
    [InlineData("fish", "-c true a b", false)]
    [InlineData("fish", "script.fish", false)]
    [InlineData("nu", "-c ls", false)]
    [InlineData("nu", "script.nu", false)]
    [InlineData("elvish", "-c echo", false)]
    [InlineData("xonsh", "script.xsh", false)]
    [InlineData("fish", "", true)]
    [InlineData("fish", "-c", true)]
    [InlineData("fish", "-c -i", true)]
    [InlineData("fish", "-C setup", true)]
    [InlineData("fish", "-C setup script.fish", true)]
    [InlineData("fish", "--init-command setup", true)]
    [InlineData("fish", "--interactive -c true", true)]
    [InlineData("fish", "--no-config -c true", true)]
    [InlineData("nu", "-e ls", true)]
    [InlineData("nu", "--execute ls", true)]
    [InlineData("elvish", "-rc x", true)]
    [InlineData("elvish", "--rc x", true)]
    [InlineData("xonsh", "--rc x", true)]
    [InlineData("xonsh", "-D A=1", true)]
    [InlineData("xonsh", "--shell-type readline", true)]

    // Allowed by the grammar-reading rule, outside the allowlist since round 8.
    [InlineData("fish", "--command true", true)]
    [InlineData("fish", "--command=true", true)]
    [InlineData("nu", "--commands ls", true)]
    [InlineData("nu", "--commands=ls", true)]
    public void TheShellRuleForShellsWithTheirOwnGrammar(string name, string arguments, bool refused)
    {
        Assert.Equal(refused ? name : null, InteractiveShell.Refusal(name, name, Split(arguments), windows: false));
    }

    /// <summary>
    /// Either name decides: a link named like something else that resolves
    /// to a shell, and a shell's name that resolves to something else.
    /// </summary>
    [Theory]
    [InlineData("notashell", "bash", "", "bash")]
    [InlineData("sh", "dash", "", "sh")]
    [InlineData("sh", "toybox", "", "sh")]
    [InlineData("python3", "python3.12", "", null)]
    [InlineData("notashell", "bash", "-c true", null)]
    [InlineData("busybox", "busybox", "", "busybox")]
    [InlineData("busybox", "busybox", "sh", "sh")]
    [InlineData("busybox", "busybox", "/bin/ash -i", "ash")]
    [InlineData("busybox", "busybox", "sh -c true", null)]
    [InlineData("busybox", "busybox", "ls", null)]
    [InlineData("sh", "busybox", "", "sh")]
    [InlineData("sh", "busybox", "script.sh", null)]
    [InlineData("ls", "busybox", "", null)]
    [InlineData("busybox64", "busybox64", "", "busybox")]
    [InlineData("busybox64u", "busybox64u", "sh", "sh")]
    [InlineData("sh", "busybox64", "", "sh")]
    [InlineData("busybox", "busybox", "sh -oi errexit", "sh")]
    [InlineData("busybox", "busybox", "ash -ox errexit", "ash")]
    [InlineData("sh", "busybox", "-oi errexit", "sh")]

    // Review round 10: BusyBox sends a busybox* applet back to its own
    // dispatcher, and busybox-w32 skips --busybox.
    [InlineData("busybox", "busybox", "busybox sh", "busybox")]
    [InlineData("busybox", "busybox", "busybox sh -c true", "busybox")]
    [InlineData("busybox64", "busybox64", "--busybox sh", "busybox")]
    [InlineData("busybox64", "busybox64", "--busybox SH.EXE", "busybox")]
    [InlineData("busybox", "busybox", "BusyBox64 sh", "busybox")]
    [InlineData("busybox", "busybox", "/bin/busybox sh", "busybox")]
    [InlineData("busybox", "busybox", "--help", "busybox")]
    public void EitherNameMakesItAShell(string started, string canonical, string arguments, string? refusal)
    {
        Assert.Equal(refusal, InteractiveShell.Refusal(started, canonical, Split(arguments), windows: false));
    }

    /// <summary>
    /// On Windows busybox-w32 reads its applet in lower case and without
    /// <c>.exe</c>, so <c>SH.EXE</c> is the shell and <c>BUSYBOX64.EXE</c>
    /// its dispatcher.
    /// </summary>
    [Fact]
    public void OnWindowsBusyBoxReadsItsAppletAsBusyBoxW32Does()
    {
        Assert.Equal("sh", InteractiveShell.Refusal("busybox64", "busybox64", ["SH.EXE"], windows: true));
        Assert.Null(InteractiveShell.Refusal("busybox64", "busybox64", ["SH.EXE", "-c", "exit"], windows: true));
        Assert.Equal("busybox", InteractiveShell.Refusal("busybox64", "busybox64", ["BUSYBOX64.EXE", "sh"], windows: true));
        Assert.Equal("busybox", InteractiveShell.Refusal("busybox64", "busybox64", ["--busybox", "SH.EXE"], windows: true));
    }

    /// <summary>
    /// <c>cmd</c> runs only with switches from the safe set, each an argument
    /// of its own, before <c>/c</c> or <c>/r</c> as an argument of its own;
    /// it is a shell only on Windows.
    /// </summary>
    [Theory]
    [InlineData("/c dir", false)]
    [InlineData("/C dir", false)]
    [InlineData("/r dir", false)]
    [InlineData("/d /c echo hi", false)]
    [InlineData("/q /d /c dir", false)]
    [InlineData("/c /k dir", false)]
    [InlineData("/e:on /v:on /s /c dir", false)]
    [InlineData("/D /Q /E:OFF /c dir", false)]
    [InlineData("", true)]
    [InlineData("/q", true)]
    [InlineData("/k dir", true)]
    [InlineData("/K dir", true)]
    [InlineData("/k /c dir", true)]
    [InlineData("/t:0a /c dir", true)]
    [InlineData("script.cmd", true)]
    [InlineData("/", true)]

    // Allowed by the grammar-reading rule, outside the allowlist since round 8.
    [InlineData("/q/c dir", true)]
    [InlineData("/q/c echo", true)]
    [InlineData("/cdir", true)]
    public void TheShellRuleForCmd(string arguments, bool refused)
    {
        Assert.Equal(refused ? "cmd" : null, InteractiveShell.Refusal("cmd", "cmd", Split(arguments), windows: true));
        Assert.Null(InteractiveShell.Refusal("cmd", "cmd", Split(arguments), windows: false));
    }

    /// <summary>
    /// PowerShell runs only with <c>-NoProfile</c>, <c>-NonInteractive</c>,
    /// <c>-NoLogo</c>, and <c>-ExecutionPolicy</c> with its value, by their
    /// full names or <c>-nop</c>, <c>-noni</c>, <c>-nol</c>, <c>-ep</c>, and
    /// <c>-ex</c>, before <c>-Command</c> or <c>-File</c> (or <c>-c</c>,
    /// <c>-f</c>) with a value other than <c>-</c>, or a script.
    /// </summary>
    [Theory]
    [InlineData("-Command exit", false)]
    [InlineData("-command exit", false)]
    [InlineData("-c exit", false)]
    [InlineData("-File script.ps1", false)]
    [InlineData("-f script.ps1", false)]
    [InlineData("-NoProfile -File s.ps1", false)]
    [InlineData("-NoProfile -File script.ps1 arg", false)]
    [InlineData("-c /x", true)]
    [InlineData("-File /tmp/s.ps1", true)]
    [InlineData("-ep Bogus -c exit", true)]
    [InlineData("-ep -nop -c exit", true)]
    [InlineData("-nop -c \"x\"", false)]
    [InlineData("-NoLogo -NoProfile -NonInteractive -c exit", false)]
    [InlineData("-noni -nol -ex Bypass -File s.ps1", false)]
    [InlineData("-ExecutionPolicy Bypass -File script.ps1", false)]
    [InlineData("-ep Bypass -c exit", false)]
    [InlineData("-c exit -NoExit", false)]
    [InlineData("", true)]
    [InlineData("-NoProfile", true)]
    [InlineData("-nop", true)]
    [InlineData("-NoLogo -NoProfile -NonInteractive", true)]
    [InlineData("-Command", true)]
    [InlineData("-Command -", true)]
    [InlineData("-File -", true)]
    [InlineData("-", true)]
    [InlineData("-enc ZQB4AGkAdAA=", true)]
    [InlineData("-NoExit -Command exit", true)]
    [InlineData("-noe -c exit", true)]
    [InlineData("-Interactive -c exit", true)]
    [InlineData("-i script.ps1", true)]
    [InlineData("-ExecutionPolicy Bypass", true)]
    [InlineData("-ep", true)]
    [InlineData("-wd script.ps1", true)]
    [InlineData("-ConfigurationName x", true)]

    // Allowed by the grammar-reading rule, outside the allowlist since round 8.
    [InlineData("-com exit", true)]
    [InlineData("--command exit", true)]
    [InlineData("/Command exit", true)]
    [InlineData("-Command:exit", true)]
    [InlineData("-EncodedCommand ZQB4AGkAdAA=", true)]
    [InlineData("-e ZQB4AGkAdAA=", true)]
    [InlineData("-ec ZQB4AGkAdAA=", true)]
    [InlineData("-encodedc ZQB4AGkAdAA=", true)]
    [InlineData("-cwa exit", true)]
    [InlineData("-CommandWithArgs exit", true)]
    [InlineData("-ExecutionPolicy:Bypass -c exit", true)]
    [InlineData("-WorkingDirectory C:\\x -c exit", true)]
    [InlineData("-OutputFormat Text -c exit", true)]
    [InlineData("-WindowStyle Hidden script.ps1", true)]
    [InlineData("-Version 5.1 -c exit", true)]

    // Allowed by the allowlist of round 8, refused since round 9: no bare script.
    [InlineData("script.ps1", true)]
    [InlineData("-NoProfile script.ps1 arg", true)]
    public void TheShellRuleForPowerShell(string arguments, bool refused)
    {
        foreach (string name in new[] { "pwsh", "powershell" })
        {
            foreach (bool windows in new[] { true, false })
            {
                Assert.Equal(refused ? name : null, InteractiveShell.Refusal(name, name, Split(arguments), windows));
            }
        }
    }

    /// <summary>
    /// PowerShell reads <c>/</c> as a parameter prefix on every platform, so
    /// a word starting with it is refused off Windows too, as a bare script
    /// is everywhere.
    /// </summary>
    [Fact]
    public void ASlashIsAParameterToPowerShellOnEveryPlatform()
    {
        foreach (bool windows in new[] { true, false })
        {
            Assert.Equal("pwsh", InteractiveShell.Refusal("pwsh", "pwsh", ["/tmp/script.ps1"], windows));
            Assert.Equal("pwsh", InteractiveShell.Refusal("pwsh", "pwsh", ["/NoExit"], windows));
            Assert.Equal("pwsh", InteractiveShell.Refusal("pwsh", "pwsh", ["/c", "-"], windows));
        }
    }

    /// <summary>
    /// A command or a script that a shell could read as an option, or as
    /// nothing, is refused: empty, padded with whitespace (PowerShell trims
    /// each argument), or starting with a Unicode hyphen, dash, or minus
    /// sign, which PowerShell reads as <c>-</c>. The arguments are separated
    /// by <c>|</c>, so an empty one can be written.
    /// </summary>
    [Theory]
    [InlineData("pwsh", " -NoProfile")]
    [InlineData("pwsh", "\u2013NoProfile")]
    [InlineData("pwsh", "\u2014nop")]
    [InlineData("pwsh", "\u2015nop|-c|exit")]
    [InlineData("pwsh", "\t-NoExit|-c|Write-Output ran")]
    [InlineData("pwsh", "\u2013c|-")]
    [InlineData("pwsh", "-nop| -c|exit")]
    [InlineData("pwsh", "-c| exit")]
    [InlineData("pwsh", "-c|\u2013")]
    [InlineData("pwsh", "-File|")]
    [InlineData("pwsh", "-File| s.ps1")]
    [InlineData("pwsh", "-ep| Bypass|-c|exit")]
    [InlineData("powershell", " -NoProfile")]
    [InlineData("powershell", "\u2013NoProfile")]
    [InlineData("powershell", "")]
    [InlineData("powershell", "-nop|")]
    [InlineData("powershell", "-nop|-c|")]
    [InlineData("nu", "")]
    [InlineData("nu", "-c|")]
    [InlineData("fish", " script.fish")]
    [InlineData("fish", "-c|\u2010i")]
    [InlineData("bash", "")]
    [InlineData("bash", " ")]
    [InlineData("bash", " script.sh")]
    [InlineData("bash", "script.sh ")]
    [InlineData("bash", "\u2013i")]
    [InlineData("bash", "\u2212i")]
    [InlineData("bash", "-c|")]
    [InlineData("bash", "-c| exit")]
    [InlineData("bash", "-c|\u2014i")]
    [InlineData("bash", "--| ")]
    [InlineData("sh", "-e|\u2011x")]
    public void AWordAShellCouldReadAsAnOptionIsRefused(string name, string arguments)
    {
        string[] words = arguments.Split('|');
        foreach (bool windows in new[] { true, false })
        {
            Assert.Equal(name, InteractiveShell.Refusal(name, name, words, windows));
        }
    }

    [Theory]
    [InlineData("x", false, true)]
    [InlineData("script.sh", false, true)]
    [InlineData("/tmp/s.sh", false, true)]
    [InlineData("/tmp/s.ps1", true, false)]
    [InlineData("", false, false)]
    [InlineData(" ", false, false)]
    [InlineData(" x", false, false)]
    [InlineData("x\n", false, false)]
    [InlineData("-x", false, false)]
    [InlineData("+x", false, false)]
    [InlineData("\u2010x", false, false)]
    [InlineData("\u2015x", false, false)]
    [InlineData("\u2212x", false, false)]
    [InlineData("\u2016x", false, true)]
    public void TheOperandTest(string word, bool powerShell, bool operand)
    {
        Assert.Equal(operand, InteractiveShell.IsOperand(word, powerShell));
    }

    /// <summary>
    /// A script is checked with the file system: one the check refuses is
    /// refused in every family that takes a script, and <c>-c</c> with a
    /// command is not a script and is not checked.
    /// </summary>
    [Fact]
    public void AScriptTheFileCheckRefusesIsRefused()
    {
        static bool NoFile(string script) => false;

        Assert.Equal("bash", InteractiveShell.Refusal("bash", "bash", ["/dev/stdin"], windows: false, NoFile));
        Assert.Equal("bash", InteractiveShell.Refusal("bash", "bash", ["-e", "--", "/dev/fd/0"], windows: false, NoFile));
        Assert.Equal("fish", InteractiveShell.Refusal("fish", "fish", ["/dev/stdin"], windows: false, NoFile));
        Assert.Equal("pwsh", InteractiveShell.Refusal("pwsh", "pwsh", ["-File", "CON"], windows: true, NoFile));
        Assert.Equal("sh", InteractiveShell.Refusal("busybox", "busybox", ["sh", "/dev/stdin"], windows: false, NoFile));
        Assert.Null(InteractiveShell.Refusal("bash", "bash", ["-c", "exit 0"], windows: false, NoFile));
        Assert.Null(InteractiveShell.Refusal("pwsh", "pwsh", ["-c", "exit"], windows: true, NoFile));
    }

    [Theory]
    [InlineData("CON", true)]
    [InlineData("con", true)]
    [InlineData("NUL", true)]
    [InlineData("nul.txt", true)]
    [InlineData("CON:", true)]
    [InlineData("NUL ", true)]
    [InlineData("CONIN$", true)]
    [InlineData("conout$", true)]
    [InlineData("COM1", true)]
    [InlineData("LPT9.ps1", true)]
    [InlineData("COM\u00B9", true)]
    [InlineData(@"C:\work\NUL", true)]
    [InlineData("dir/aux.sh", true)]
    [InlineData(@"\\.\CON", true)]
    [InlineData(@"\\?\C:\x.ps1", true)]
    [InlineData("//./pipe/x", true)]
    [InlineData("console.ps1", false)]
    [InlineData("nul_check.ps1", false)]
    [InlineData("COM10", false)]
    [InlineData(@"C:\work\deploy.ps1", false)]
    public void WindowsDeviceNames(string path, bool device)
    {
        Assert.Equal(device, InteractiveShell.NamesWindowsDevice(path));
    }

    /// <summary>
    /// The first bytes of a link Git Bash, MSYS2, or Cygwin stores as a
    /// file: the <c>!&lt;symlink&gt;</c> cookie in ASCII or after a UTF-16LE
    /// byte order mark, and a shell link's header; a script is neither.
    /// </summary>
    [Theory]
    [InlineData("!<symlink>/dev/tty", true)]
    [InlineData("!<symlink>ÿþ/\0d\0e\0v\0", true)]
    [InlineData("ÿþ!\0<\0s\0y\0m\0l\0i\0n\0k\0>\0/\0", true)]
    [InlineData("L\0\0\0\u0001\u0014\u0002\0", true)]
    [InlineData("#!/bin/sh\nexit 0\n", false)]
    [InlineData("exit 0", false)]
    [InlineData("ÿþe\0x\0i\0t\0", false)]
    [InlineData("ÿþ!\0<\0s\0y\0m\0", false)]
    [InlineData("!<symlin", false)]
    [InlineData("L\0\0", false)]
    [InlineData("", false)]
    public void APosixLayerLinkIsKnownByItsFirstBytes(string latin1, bool link)
    {
        Assert.Equal(link, InteractiveShell.StartsLikeAPosixLayerLink(System.Text.Encoding.Latin1.GetBytes(latin1)));
    }

    [Theory]
    [InlineData(@"C:\Windows\System32\cmd.exe", true, "cmd")]
    [InlineData(@"C:\Program Files\PowerShell\7\PWSH.EXE", true, "pwsh")]
    [InlineData(@"C:\Program Files\Git\bin\bash.exe", true, "bash")]
    [InlineData(@"C:\tools\sh.com", true, "sh")]
    [InlineData(@"C:\tools\bash.bat", true, "bash.bat")]
    [InlineData("/usr/bin/Bash", false, "Bash")]
    [InlineData("/usr/bin/bash.exe", false, "bash.exe")]
    public void ANameIsComparedAsThePlatformSpellsIt(string path, bool windows, string expected)
    {
        if (!windows && OperatingSystem.IsWindows())
        {
            path = path.Replace('/', '\\');
        }

        if (windows && !OperatingSystem.IsWindows())
        {
            // Windows paths split on '\' only on Windows; the rule on the name
            // itself is what this case holds.
            path = path[(path.LastIndexOf('\\') + 1)..];
        }

        Assert.Equal(expected, InteractiveShell.Name(path, windows));
    }

    /// <summary>
    /// The fold, as a pure function, on both platforms' rules: the range
    /// folds everywhere, and on Windows a status whose low byte is in it.
    /// </summary>
    [Theory]
    [InlineData(0, false, false)]
    [InlineData(99, false, false)]
    [InlineData(100, false, true)]
    [InlineData(116, false, true)]
    [InlineData(125, false, true)]
    [InlineData(126, false, false)]
    [InlineData(137, false, false)]
    [InlineData(255, false, false)]
    [InlineData(99, true, false)]
    [InlineData(100, true, true)]
    [InlineData(125, true, true)]
    [InlineData(126, true, false)]
    [InlineData(356, true, true)]
    [InlineData(356, false, false)]
    [InlineData(355, true, false)]
    [InlineData(unchecked((int)0xC0000374), true, true)]
    [InlineData(unchecked((int)0xC0000005), true, false)]
    [InlineData(unchecked((int)0xC0000409), true, false)]
    [InlineData(-1, true, false)]
    [InlineData(unchecked((int)0xC0000374), false, false)]
    public void TheFoldIsAPureFunction(int status, bool windows, bool folds)
    {
        Assert.Equal(folds, ChildRun.Folds(status, windows));
    }

    [Fact]
    public void TheFoldMessageCarriesTheActualStatus()
    {
        Assert.Equal(
            "the child exited with status 117, which vault run reports as 125 because the CLI reserves 100 to 125",
            ChildRun.FoldMessage(117, windows: false));
        Assert.StartsWith(
            "the child exited with status -1073740940 (0xC0000374), which",
            ChildRun.FoldMessage(unchecked((int)0xC0000374), windows: true),
            StringComparison.Ordinal);
        Assert.StartsWith(
            "the child exited with status 356 (0x00000164), which",
            ChildRun.FoldMessage(356, windows: true),
            StringComparison.Ordinal);
        Assert.StartsWith(
            "the child exited with status 116, which",
            ChildRun.FoldMessage(116, windows: true),
            StringComparison.Ordinal);
    }

    /// <summary>
    /// A signal before the start cancels the run and nothing starts; after
    /// the start it is passed to the child and the run is not cancelled;
    /// after the child exited it is neither, so a late signal cannot turn a
    /// child's status, or a 117, into 115.
    /// </summary>
    [Fact]
    public void ASignalLandsOnOneSideOfTheStart()
    {
        using CliInterrupt before = new();
        before.Raise(PosixSignal.SIGINT);
        int started = 0;
        Assert.Null(before.StartChild(() =>
        {
            started++;
            return new RecordingChild();
        }));
        Assert.Equal(0, started);

        using CliInterrupt after = new();
        RecordingChild child = (RecordingChild)after.StartChild(() => new RecordingChild())!;
        after.Raise(PosixSignal.SIGTERM);
        after.Raise(PosixSignal.SIGINT);
        after.Raise();
        Assert.False(after.IsRaised);
        Assert.Equal([PosixSignal.SIGTERM, PosixSignal.SIGINT], child.Forwarded);

        after.ChildExited();
        after.Raise(PosixSignal.SIGTERM);
        Assert.False(after.IsRaised);
        Assert.Equal(2, child.Forwarded.Count);
    }

    /// <summary>
    /// A signal raised on another thread while the start is under way waits
    /// for the start, and then counts as before it: the child it made is
    /// killed and disposed, nothing is forwarded to it, and the run is
    /// cancelled.
    /// </summary>
    [Fact]
    public void ASignalDuringTheStartKillsTheChild()
    {
        using CliInterrupt interrupt = new();
        RecordingChild child = new();
        Thread? signaller = null;
        bool counted = false;

        ChildProcess? started = interrupt.StartChild(() =>
        {
            signaller = new Thread(() => interrupt.Raise(PosixSignal.SIGINT));
            signaller.Start();
            counted = SpinWait.SpinUntil(() => interrupt.Received == 1, TimeSpan.FromSeconds(10));
            return child;
        });
        signaller!.Join();

        Assert.True(counted, "The signal was never raised.");
        Assert.Null(started);
        Assert.True(interrupt.IsRaised);
        Assert.True(child.Terminated);
        Assert.True(child.Disposed);
        Assert.Empty(child.Forwarded);
    }

    private static string[] Split(string arguments)
    {
        return arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    private sealed class RecordingChild : ChildProcess
    {
        public List<PosixSignal> Forwarded { get; } = [];

        public bool Terminated { get; private set; }

        public bool Disposed { get; private set; }

        public override int Id => 0;

        public override Task<int> WaitForExitAsync()
        {
            return Task.FromResult(0);
        }

        public override void Forward(PosixSignal signal)
        {
            Forwarded.Add(signal);
        }

        public override void TerminateAndWait()
        {
            Terminated = true;
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
        }
    }
}
