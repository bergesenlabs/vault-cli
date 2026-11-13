using System.Security.Cryptography;
using System.Text;

namespace Vault.Cli;

/// <summary>
/// Reads what a write was given on stdin: one field's value for
/// <c>vault set --stdin</c>, or the fields of <c>vault create --stdin</c>.
/// </summary>
/// <remarks>
/// <para>
/// Stdin is read to its end, in memory only, and at most
/// <see cref="MaximumBytes"/> of it: more is refused, 100, before any request,
/// rather than cut short. A stdin that is a terminal is refused too, because a
/// value typed there would be echoed to the screen, and a run waiting on one
/// would hang an unattended caller.
/// </para>
/// <para>
/// The read is abandoned when the run is interrupted, even when the stream
/// itself ignores cancellation, as the console's does, so Ctrl+C or
/// <c>SIGTERM</c> exits 115 while a writer holds stdin open and idle.
/// </para>
/// <para>
/// Stdin that starts with a UTF-8 byte order mark is refused, for a value and
/// for <c>vault create</c>'s JSON alike, because the mark would otherwise
/// become the first character of a secret. Windows PowerShell 5.1 writes one
/// with <c>Out-File -Encoding utf8</c>.
/// </para>
/// <para>
/// A diagnostic never repeats anything read, because what is read is a
/// secret. The buffer the bytes were read into is cleared once they are
/// decoded; the decoded string is immutable, so it lives until the run ends.
/// </para>
/// </remarks>
internal static class StdinInput
{
    /// <summary>
    /// The most stdin may hold: 64 KiB, enough for a certificate encoded in
    /// base64 several times over, and far below what an accident such as
    /// piping a whole file would send.
    /// </summary>
    public const int MaximumBytes = 64 * 1024;

    private static readonly byte[] ByteOrderMark = [0xEF, 0xBB, 0xBF];

    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    /// <summary>
    /// Everything on stdin, up to <see cref="MaximumBytes"/>. The caller
    /// clears the array once it has used it.
    /// </summary>
    public static async Task<byte[]> ReadAsync(
        Func<Stream>? openStdin,
        bool isTerminal,
        CancellationToken cancellationToken)
    {
        if (openStdin is null || isTerminal)
        {
            throw new CliFailure(
                CliExitCode.Usage,
                $"{CliArguments.StdinOption} reads what is piped or redirected to vault, and stdin is a terminal,"
                    + " where a typed value would be echoed");
        }

        // Not disposed: a read abandoned on an interrupt may still be blocked
        // in the stream, and closing the console handle under it can block
        // in turn. The process ends right after, which releases it.
        Stream stdin = openStdin();
        byte[] buffer = new byte[MaximumBytes + 1];
        int length = 0;
        try
        {
            int read;
            while (length < buffer.Length
                && (read = await stdin.ReadAsync(buffer.AsMemory(length), cancellationToken)
                    .AsTask()
                    .WaitAsync(cancellationToken)) > 0)
            {
                length += read;
            }

            if (length > MaximumBytes)
            {
                throw new CliFailure(
                    CliExitCode.Usage,
                    $"stdin holds more than the {MaximumBytes / 1024} KiB {CliArguments.StdinOption} accepts");
            }

            if (buffer.AsSpan(0, length).StartsWith(ByteOrderMark))
            {
                throw new CliFailure(
                    CliExitCode.Usage,
                    "stdin starts with a UTF-8 byte order mark, which would become part of the value;"
                        + " write it without one");
            }

            return buffer[..length];
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    /// <summary>
    /// One value: the bytes as UTF-8 text with exactly one trailing line
    /// ending removed, a line feed or a carriage return and line feed, which
    /// is what <c>echo</c>, a here-string, or PowerShell's pipeline adds. A
    /// value that should itself end in a line ending is given with two. Text
    /// that is not UTF-8, and a value that is empty or only whitespace once
    /// the line ending is removed, are refused, 100: the server stores a
    /// value that is only whitespace as an empty one (Vault's
    /// <c>EntryFieldValueValidator</c>), which would quietly clear the field.
    /// </summary>
    public static string Value(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        string text;
        try
        {
            text = StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw new CliFailure(CliExitCode.Usage, "stdin is not UTF-8 text");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }

        if (text.EndsWith("\r\n", StringComparison.Ordinal))
        {
            text = text[..^2];
        }
        else if (text.EndsWith('\n'))
        {
            text = text[..^1];
        }

        return string.IsNullOrWhiteSpace(text)
            ? throw new CliFailure(
                CliExitCode.Usage,
                "stdin is empty or only whitespace, which the server would store as an empty value")
            : text;
    }
}
