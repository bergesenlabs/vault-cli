using System.Runtime.InteropServices;

using Microsoft.Win32.SafeHandles;

namespace Vault.Cli;

/// <summary>What kind of file a path or an open handle names.</summary>
internal enum KeyFileKind
{
    Regular,
    Directory,
    Fifo,
    Device,
    SocketFile,
    Other,
}

/// <summary>
/// What an inspection of a key file returned. <see cref="Device"/> and
/// <see cref="Inode"/> identify the file; on Windows, where nothing is
/// compared, both are zero.
/// </summary>
internal readonly record struct KeyFileStatus(
    KeyFileKind Kind,
    ulong Device,
    ulong Inode,
    uint OwnerId,
    uint Mode)
{
    public bool IsSameFile(KeyFileStatus other)
    {
        return Device == other.Device && Inode == other.Inode;
    }
}

/// <summary>An opened key file: inspected again through the handle, then read.</summary>
internal abstract class KeyFileHandle : IDisposable
{
    public abstract KeyFileStatus Stat();

    public abstract int Read(Span<byte> buffer, long offset);

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected abstract void Dispose(bool disposing);
}

/// <summary>
/// The calls <see cref="KeyFile"/> makes on the file system, behind one seam
/// so a test can drive the owner-mismatch and replaced-file branches without
/// root, and count the inspections each makes.
/// </summary>
internal abstract class KeyFileSystem
{
    /// <summary>The file system the process runs on.</summary>
    public static KeyFileSystem Platform { get; } = OperatingSystem.IsWindows()
        ? new WindowsKeyFileSystem()
        : new PosixKeyFileSystem();

    /// <summary>Whether owner and mode are checked; true on POSIX, false on Windows.</summary>
    public abstract bool ChecksOwnership { get; }

    public abstract uint EffectiveUserId { get; }

    /// <summary>Inspects the path's target, following symbolic links, without opening it.</summary>
    public abstract KeyFileStatus Stat(string path);

    public abstract KeyFileHandle Open(string path);
}

/// <summary>
/// Linux, through <c>statx</c> and <c>geteuid</c>. <c>statx</c> lays its
/// result out the same way on every architecture, unlike <c>struct stat</c>,
/// which is what lets one declaration serve <c>linux-x64</c> and anything
/// else that runs this build. A platform without it, such as macOS, refuses a
/// key file rather than reading one unchecked.
/// </summary>
internal sealed partial class PosixKeyFileSystem : KeyFileSystem
{
    private const string LibC = "libc";

    private const int CurrentDirectory = -100;

    private const int EmptyPath = 0x1000;

    private const uint TypeModeOwnerAndInode = 0x1 | 0x2 | 0x8 | 0x100;

    private const int StatxBytes = 256;

    private const int NoSuchFile = 2;

    private const int NotADirectory = 20;

    private const int PermissionDenied = 13;

    private const int NotPermitted = 1;

    /// <summary>
    /// <c>O_RDONLY | O_NOCTTY | O_NONBLOCK | O_CLOEXEC</c>, with the values
    /// Linux gives them on x64, Arm64, and Arm. <c>O_NONBLOCK</c> is the one
    /// that matters: a FIFO swapped in after the inspection opens at once
    /// instead of waiting for a writer. It is then a different file from the
    /// one inspected, so <see cref="KeyFile"/> starts the attempt again from
    /// the inspection, which finds the FIFO and refuses it, or refuses the
    /// file as replaced when that was the last attempt. On a regular file the
    /// flag changes nothing.
    /// </summary>
    private const int ReadOnlyNonBlocking = 0x0 | 0x100 | 0x800 | 0x80000;

    public override bool ChecksOwnership => true;

    public override uint EffectiveUserId => Unsupported(GetEffectiveUserId);

    public override KeyFileStatus Stat(string path)
    {
        byte[] buffer = new byte[StatxBytes];
        int result = Unsupported(() => StatxPath(CurrentDirectory, path, 0, TypeModeOwnerAndInode, ref buffer[0]));
        return Parse(result, buffer);
    }

    public override KeyFileHandle Open(string path)
    {
        int descriptor = Unsupported(() => OpenPath(path, ReadOnlyNonBlocking));
        if (descriptor < 0)
        {
            throw Error(Marshal.GetLastPInvokeError());
        }

        return new PosixKeyFileHandle(new SafeFileHandle(descriptor, ownsHandle: true));
    }

    private static KeyFileStatus Stat(SafeFileHandle handle)
    {
        byte[] buffer = new byte[StatxBytes];
        int result = StatxHandle(handle, string.Empty, EmptyPath, TypeModeOwnerAndInode, ref buffer[0]);
        return Parse(result, buffer);
    }

    /// <summary>
    /// Reads <c>struct statx</c> by its fixed offsets: <c>stx_mask</c> at 0,
    /// <c>stx_uid</c> at 20, <c>stx_mode</c> at 28, <c>stx_ino</c> at 32, and
    /// <c>stx_dev_major</c> and <c>stx_dev_minor</c> at 136 and 140, each in
    /// the machine's own byte order.
    /// </summary>
    private static KeyFileStatus Parse(int result, byte[] buffer)
    {
        if (result != 0)
        {
            throw Error(Marshal.GetLastPInvokeError());
        }

        uint mask = MemoryMarshal.Read<uint>(buffer);
        if ((mask & TypeModeOwnerAndInode) != TypeModeOwnerAndInode)
        {
            throw new IOException();
        }

        uint mode = MemoryMarshal.Read<ushort>(buffer.AsSpan(28));
        ulong inode = MemoryMarshal.Read<ulong>(buffer.AsSpan(32));
        ulong device = ((ulong)MemoryMarshal.Read<uint>(buffer.AsSpan(136)) << 32)
            | MemoryMarshal.Read<uint>(buffer.AsSpan(140));
        uint owner = MemoryMarshal.Read<uint>(buffer.AsSpan(20));
        return new KeyFileStatus(Kind(mode), device, inode, owner, mode & 0xFFF);
    }

    private static KeyFileKind Kind(uint mode)
    {
        return (mode & 0xF000) switch
        {
            0x8000 => KeyFileKind.Regular,
            0x4000 => KeyFileKind.Directory,
            0x1000 => KeyFileKind.Fifo,
            0x2000 or 0x6000 => KeyFileKind.Device,
            0xC000 => KeyFileKind.SocketFile,
            _ => KeyFileKind.Other,
        };
    }

    private static T Unsupported<T>(Func<T> call)
    {
        try
        {
            return call();
        }
        catch (Exception exception) when (exception is EntryPointNotFoundException or DllNotFoundException)
        {
            throw new PlatformNotSupportedException();
        }
    }

    [LibraryImport(LibC, EntryPoint = "statx", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int StatxPath(int directory, string path, int flags, uint mask, ref byte buffer);

    [LibraryImport(LibC, EntryPoint = "statx", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int StatxHandle(SafeFileHandle directory, string path, int flags, uint mask, ref byte buffer);

    private static Exception Error(int number)
    {
        return number switch
        {
            NoSuchFile or NotADirectory => new FileNotFoundException(),
            PermissionDenied or NotPermitted => new UnauthorizedAccessException(),
            _ => new IOException(),
        };
    }

    [LibraryImport(LibC, EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int OpenPath(string path, int flags);

    [LibraryImport(LibC, EntryPoint = "geteuid")]
    private static partial uint GetEffectiveUserId();

    private sealed class PosixKeyFileHandle(SafeFileHandle handle) : KeyFileHandle
    {
        public override KeyFileStatus Stat()
        {
            return PosixKeyFileSystem.Stat(handle);
        }

        public override int Read(Span<byte> buffer, long offset)
        {
            return RandomAccess.Read(handle, buffer, offset);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                handle.Dispose();
            }
        }
    }
}

/// <summary>
/// Windows: no owner or ACL check, which ADR 0015 decides and
/// <c>docs/cli.md</c> says. A path that is a directory, or that opens as
/// something unseekable such as a pipe or a device, is not a regular file.
/// </summary>
internal sealed class WindowsKeyFileSystem : KeyFileSystem
{
    public override bool ChecksOwnership => false;

    public override uint EffectiveUserId => 0;

    public override KeyFileStatus Stat(string path)
    {
        if (Directory.Exists(path))
        {
            return new KeyFileStatus(KeyFileKind.Directory, 0, 0, 0, 0);
        }

        return File.Exists(path)
            ? new KeyFileStatus(KeyFileKind.Regular, 0, 0, 0, 0)
            : throw new FileNotFoundException();
    }

    public override KeyFileHandle Open(string path)
    {
        return new WindowsKeyFileHandle(File.OpenHandle(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete));
    }

    private sealed class WindowsKeyFileHandle(SafeFileHandle handle) : KeyFileHandle
    {
        public override KeyFileStatus Stat()
        {
            try
            {
                _ = RandomAccess.GetLength(handle);
                return new KeyFileStatus(KeyFileKind.Regular, 0, 0, 0, 0);
            }
            catch (NotSupportedException)
            {
                return new KeyFileStatus(KeyFileKind.Other, 0, 0, 0, 0);
            }
        }

        public override int Read(Span<byte> buffer, long offset)
        {
            return RandomAccess.Read(handle, buffer, offset);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                handle.Dispose();
            }
        }
    }
}
