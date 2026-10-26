using System.Security.Cryptography;
using System.Text;

namespace Vault.Cli;

/// <summary>
/// Reads an agent key from a file, in the order ADR 0015 gives under
/// "Key-file preconditions", and refuses the file with 101 at the first
/// precondition it fails.
/// </summary>
/// <remarks>
/// <para>
/// A symbolic link is followed and every check applies to its target. The
/// target is inspected before it is opened, so a FIFO found there is refused
/// without being opened. On Linux the open itself does not wait, so a FIFO
/// swapped in after the inspection cannot block the CLI either: it opens at
/// once and is a different file from the one inspected. The next attempt's
/// inspection then refuses it, or, when the swap lands on the last attempt,
/// the replaced-file refusal below does. One that kept the inspected file's
/// identity would be refused by the same check on the handle. The opened file is inspected again
/// and must be the same file: an atomic replacement landing between the two
/// costs a retry from the start, and a file swapped under every one of
/// <see cref="Attempts"/> attempts is refused rather than read.
/// </para>
/// <para>
/// On POSIX the opened file must be owned by the effective user and carry no
/// group or other permission bits. On Windows no ACL is checked, which
/// <c>docs/cli.md</c> says; the file is still required to be a regular file of
/// at most <see cref="MaximumBytes"/> holding exactly one key.
/// </para>
/// <para>
/// No diagnostic names the path, because it was typed on the command line or
/// set in the environment, and no diagnostic carries any byte of the file.
/// The CLI never writes, creates, or changes the permissions of a key file:
/// a precondition that fails is a refusal, never a warning or a repair.
/// </para>
/// </remarks>
internal static class KeyFile
{
    /// <summary>The most a key file may hold. An issued key is 65 characters.</summary>
    public const int MaximumBytes = 1024;

    /// <summary>How many times an opened file that is not the inspected one is retried.</summary>
    public const int Attempts = 3;

    /// <summary>The permission bits for group and other, none of which may be set.</summary>
    public const uint GroupOrOtherBits = 0b000_111_111;

    public static string Read(string path, string source, KeyFileSystem files)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(files);

        try
        {
            return ReadChecked(path, source, files);
        }
        catch (PlatformNotSupportedException)
        {
            throw Failure(
                $"this platform gives vault no way to check a key file's owner and mode;"
                    + $" set {CliCredential.KeyVariable} instead of {source}");
        }
    }

    private static string ReadChecked(string path, string source, KeyFileSystem files)
    {
        for (int attempt = 1; attempt <= Attempts; attempt++)
        {
            KeyFileStatus inspected = Inspect(source, () => files.Stat(path));
            RequireRegular(inspected, source);

            using KeyFileHandle handle = Open(source, () => files.Open(path));
            KeyFileStatus opened = Inspect(source, handle.Stat);
            if (!opened.IsSameFile(inspected))
            {
                continue;
            }

            RequireRegular(opened, source);
            if (files.ChecksOwnership)
            {
                RequireOwnership(opened, files.EffectiveUserId, source);
            }

            return Token(handle, source);
        }

        throw Failure(
            $"the key file named by {source} was replaced while it was being opened,"
                + $" {Attempts} times in a row; nothing was read");
    }

    private static KeyFileStatus Inspect(string source, Func<KeyFileStatus> stat)
    {
        try
        {
            return stat();
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw Failure($"the key file named by {source} does not exist");
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            throw Failure($"the key file named by {source} cannot be inspected");
        }
    }

    private static KeyFileHandle Open(string source, Func<KeyFileHandle> open)
    {
        try
        {
            return open();
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw Failure($"the key file named by {source} does not exist");
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            throw Failure($"the key file named by {source} cannot be opened for reading");
        }
    }

    private static void RequireRegular(KeyFileStatus status, string source)
    {
        if (status.Kind != KeyFileKind.Regular)
        {
            throw Failure(
                $"the key file named by {source} is {Describe(status.Kind)}, not a regular file");
        }
    }

    private static void RequireOwnership(KeyFileStatus status, uint effectiveUserId, string source)
    {
        if (status.OwnerId != effectiveUserId)
        {
            throw Failure(
                $"the key file named by {source} is not owned by the user vault runs as");
        }

        if ((status.Mode & GroupOrOtherBits) != 0)
        {
            throw Failure(
                $"the key file named by {source} grants access to group or other;"
                    + " vault reads a key file only with no group or other permission, such as mode 600");
        }
    }

    /// <summary>
    /// Reads at most one byte past the bound, so an oversized or endless file
    /// is refused without being held whole, then trims ASCII whitespace and
    /// requires exactly one key of the issued shape.
    /// </summary>
    /// <remarks>
    /// The bytes are cleared once the key string exists. That is hygiene and
    /// not a control (ADR 0015 "Key-file preconditions"): .NET strings are
    /// immutable, so the key string, the <c>Authorization</c> header built
    /// from it, and any copy the HTTP stack makes cannot be cleared.
    /// </remarks>
    private static string Token(KeyFileHandle handle, string source)
    {
        byte[] buffer = new byte[MaximumBytes + 1];
        try
        {
            int length = ReadAll(handle, buffer, source);
            if (length > MaximumBytes)
            {
                throw Failure(
                    $"the key file named by {source} is larger than {MaximumBytes} bytes");
            }

            ReadOnlySpan<byte> content = buffer.AsSpan(0, length).Trim(" \t\n\v\f\r"u8);
            if (content.IndexOfAny("\n\r"u8) >= 0)
            {
                throw Failure(
                    $"the key file named by {source} holds more than one line; it must hold the key alone");
            }

            string token = Encoding.ASCII.GetString(content);
            if (!Ascii.IsValid(content) || !AgentKeyShape.Matches(token))
            {
                throw Failure(
                    $"the key file named by {source} does not hold an agent key: expected {AgentKeyShape.Marker}"
                        + $" and {AgentKeyShape.Length} characters in all, exactly as Vault issued it");
            }

            return token;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    private static int ReadAll(KeyFileHandle handle, byte[] buffer, string source)
    {
        int length = 0;
        try
        {
            int read;
            while (length < buffer.Length
                && (read = handle.Read(buffer.AsSpan(length), length)) > 0)
            {
                length += read;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw Failure($"the key file named by {source} could not be read");
        }

        return length;
    }

    private static string Describe(KeyFileKind kind)
    {
        return kind switch
        {
            KeyFileKind.Directory => "a directory",
            KeyFileKind.Fifo => "a FIFO",
            KeyFileKind.Device => "a device",
            KeyFileKind.SocketFile => "a socket",
            _ => "something other than a file",
        };
    }

    private static CliFailure Failure(string message)
    {
        return new CliFailure(CliExitCode.Credential, message);
    }
}
