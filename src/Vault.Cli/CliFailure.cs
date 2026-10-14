namespace Vault.Cli;

/// <summary>
/// A failure the CLI anticipated, carrying the exit code it is reported with
/// and the one line written to stderr.
/// </summary>
/// <remarks>
/// The message is composed by the CLI from fixed text. It never carries the
/// token, a value, a response body, or anything typed on the command line,
/// because stderr is what a CI log keeps.
/// </remarks>
internal sealed class CliFailure : Exception
{
    public CliFailure()
        : this(CliExitCode.Internal, "internal error")
    {
    }

    public CliFailure(string message)
        : this(CliExitCode.Internal, message)
    {
    }

    public CliFailure(string message, Exception innerException)
        : base(message, innerException)
    {
        Code = CliExitCode.Internal;
    }

    public CliFailure(CliExitCode code, string message)
        : base(message)
    {
        Code = code;
    }

    public CliExitCode Code { get; }
}
