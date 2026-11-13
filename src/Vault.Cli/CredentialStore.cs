using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Vault.Cli;

/// <summary>What a read of the operating system's credential store found.</summary>
internal enum StoredCredentialStatus
{
    /// <summary>The entry exists; <see cref="StoredCredential.Blob"/> holds its value.</summary>
    Found,

    /// <summary>The store has no generic credential with that target name.</summary>
    Missing,

    /// <summary>This platform's store is not read in this release.</summary>
    Unsupported,

    /// <summary>
    /// The store refused the read, or returned a blob larger than it allows;
    /// <see cref="StoredCredential.Error"/> carries the platform's error code,
    /// or zero for the oversized blob.
    /// </summary>
    Failed,
}

/// <summary>
/// One read of the credential store. <see cref="Blob"/> is set only when
/// <see cref="Status"/> is <see cref="StoredCredentialStatus.Found"/>, and is
/// the caller's to clear once it has taken the key from it.
/// </summary>
internal readonly record struct StoredCredential(StoredCredentialStatus Status, byte[]? Blob = null, int Error = 0);

/// <summary>
/// The operating system's credential store, read and nothing else (ADR 0015,
/// note of 2026-11-13). Behind one seam so a test can drive every outcome of
/// a read, present, missing, empty, undecodable, and failed, without touching
/// the store of the machine it runs on.
/// </summary>
/// <remarks>
/// There is no write, create, update, or delete here, and there must never
/// be: setting the entry is the operator's job, with
/// <c>cmdkey /generic:&lt;target&gt; /user:&lt;label&gt; /pass</c> on Windows.
/// </remarks>
internal abstract class CredentialStore
{
    /// <summary>The store of the platform the process runs on.</summary>
    public static CredentialStore Platform { get; } = OperatingSystem.IsWindows()
        ? new WindowsCredentialStore()
        : new UnsupportedCredentialStore();

    /// <summary>Reads the value of the generic credential named <paramref name="target"/>.</summary>
    public abstract StoredCredential ReadGeneric(string target);
}

/// <summary>
/// Every platform but Windows in this release: the source is recognised and
/// refused, until the macOS Keychain and Linux Secret Service follow.
/// </summary>
internal sealed class UnsupportedCredentialStore : CredentialStore
{
    public override StoredCredential ReadGeneric(string target)
    {
        return new StoredCredential(StoredCredentialStatus.Unsupported);
    }
}

/// <summary>
/// Windows Credential Manager, through <c>CredReadW</c> for a
/// <c>CRED_TYPE_GENERIC</c> entry, which is what
/// <c>cmdkey /generic:</c> creates.
/// </summary>
/// <remarks>
/// <para>
/// <c>CredReadW</c> hands back a <c>CREDENTIALW</c> the system allocated, and
/// only ever of the type asked for. Two of its fields are read, by offset, rather than marshalling the whole
/// structure, so the project still has no unsafe block of its own and no
/// marshalling the AOT analyzers cannot see through. The layout is
/// <c>Flags</c> and <c>Type</c> (two <c>DWORD</c>s), <c>TargetName</c> and
/// <c>Comment</c> (two pointers), <c>LastWritten</c> (a <c>FILETIME</c>,
/// eight bytes of <c>DWORD</c> alignment), <c>CredentialBlobSize</c> (a
/// <c>DWORD</c>), then <c>CredentialBlob</c> (a pointer, aligned to the
/// pointer size), so the offsets follow from <see cref="IntPtr.Size"/>.
/// </para>
/// <para>
/// The blob is copied into an array on the pinned object heap, so the
/// garbage collector never moves it and leaves no copy behind before the
/// caller clears it, and the native buffer is released with
/// <c>CredFree</c> whatever happens.
/// </para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed partial class WindowsCredentialStore : CredentialStore
{
    private const string AdvApi = "advapi32.dll";

    /// <summary><c>CRED_TYPE_GENERIC</c>.</summary>
    private const uint GenericType = 1;

    /// <summary><c>ERROR_NOT_FOUND</c>.</summary>
    private const int NotFound = 1168;

    /// <summary><c>CRED_MAX_CREDENTIAL_BLOB_SIZE</c>, five times 512 bytes.</summary>
    private const int MaximumBlobBytes = 5 * 512;

    private static readonly int BlobSizeOffset = 16 + (2 * IntPtr.Size);

    private static readonly int BlobOffset = AlignToPointer(BlobSizeOffset + sizeof(uint));

    public override StoredCredential ReadGeneric(string target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!CredRead(target, GenericType, 0, out nint credential))
        {
            int error = Marshal.GetLastPInvokeError();
            return error == NotFound
                ? new StoredCredential(StoredCredentialStatus.Missing)
                : new StoredCredential(StoredCredentialStatus.Failed, Error: error);
        }

        try
        {
            int size = Marshal.ReadInt32(credential, BlobSizeOffset);
            if (size is < 0 or > MaximumBlobBytes)
            {
                return new StoredCredential(StoredCredentialStatus.Failed, Error: 0);
            }

            byte[] blob = GC.AllocateArray<byte>(size, pinned: true);
            if (size > 0)
            {
                Marshal.Copy(Marshal.ReadIntPtr(credential, BlobOffset), blob, 0, size);
            }

            return new StoredCredential(StoredCredentialStatus.Found, blob);
        }
        finally
        {
            CredFree(credential);
        }
    }

    private static int AlignToPointer(int offset)
    {
        return (offset + IntPtr.Size - 1) / IntPtr.Size * IntPtr.Size;
    }

    [LibraryImport(AdvApi, EntryPoint = "CredReadW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredRead(string target, uint type, uint flags, out nint credential);

    [LibraryImport(AdvApi, EntryPoint = "CredFree")]
    private static partial void CredFree(nint buffer);
}
