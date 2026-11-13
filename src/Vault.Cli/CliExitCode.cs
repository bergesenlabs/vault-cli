namespace Vault.Cli;

/// <summary>
/// The exit codes ADR 0015 publishes, under "Exit codes".
/// </summary>
/// <remarks>
/// A script branches on these from the first release, so a number never
/// changes meaning once released and a new condition takes the lowest spare,
/// 119 to 124. Every failure exits with one of these, and every failure
/// before the value is written leaves stdout empty; stdout itself failing
/// during the write is the one case that cannot, and it exits 117. The codes
/// only later commands raise are listed too, because the
/// table in <c>docs/cli.md</c> is held equal to this enum and to the ADR.
/// </remarks>
internal enum CliExitCode
{
    Success = 0,

    /// <summary>Unknown command or option, malformed reference, conflicting options, no endpoint, or a malformed endpoint.</summary>
    Usage = 100,

    /// <summary>No credential source, an empty one, more than one, or one that fails its checks.</summary>
    Credential = 101,

    /// <summary>Connection refused, DNS failure, TLS handshake or certificate failure, timeout.</summary>
    Transport = 102,

    /// <summary>A plaintext endpoint, or any redirect.</summary>
    TransportPolicy = 103,

    /// <summary>The server answered 401.</summary>
    Authentication = 104,

    /// <summary>The server answered 403.</summary>
    Forbidden = 105,

    /// <summary>The server answered 404, or a field held no value.</summary>
    Absent = 106,

    /// <summary>A reference or container name matched more than one candidate (#254).</summary>
    Ambiguous = 107,

    /// <summary>
    /// The server answered 409 or 428, mapped by the status alone on every
    /// request; Vault answers them only to writes.
    /// </summary>
    Conflict = 108,

    /// <summary>The server answered 429.</summary>
    RateLimited = 109,

    /// <summary>5xx, an undocumented 1xx or success status, or a response the CLI cannot parse.</summary>
    ServerOrProtocol = 110,

    /// <summary>Any other 4xx.</summary>
    RequestRefused = 111,

    /// <summary>A truncated result where a complete one was required (#254).</summary>
    Incomplete = 112,

    /// <summary>An interactive shell refused as the target (#256).</summary>
    InteractiveShellRefused = 113,

    /// <summary>The child could not be started (#256).</summary>
    ChildNotStarted = 114,

    /// <summary>
    /// Interrupted before the value was written or any child was started, or
    /// as a child started, which was then killed and reaped.
    /// </summary>
    Interrupted = 115,

    /// <summary>Delivery to a started child failed (#256).</summary>
    DeliveryFailed = 116,

    /// <summary>A failure the CLI did not anticipate.</summary>
    Internal = 117,

    /// <summary>
    /// The server answered 412, mapped by the status alone on every request
    /// and sent once unless the command retries it. Vault answers 412 only to
    /// a write that sent <c>If-Match</c>, and <c>vault set</c>,
    /// <c>vault unset</c>, and <c>vault delete</c> retry it from a fresh read
    /// up to three tries, so from them it means the entry changed between the
    /// read and the write every time (vault-cli#12).
    /// </summary>
    VersionConflict = 118,

    /// <summary>A child exited with a status from 100 to 125 (#256).</summary>
    ChildStatusFolded = 125,
}
