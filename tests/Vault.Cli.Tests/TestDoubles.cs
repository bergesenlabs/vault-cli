using System.Diagnostics;

namespace Vault.Cli.Tests;

/// <summary>
/// A fact that runs only on Linux, and is reported as skipped with its reason
/// everywhere else rather than passing without having run. The key file's
/// POSIX preconditions, a FIFO, a mode, and an owner, exist only there, and
/// CI runs on Linux.
/// </summary>
internal sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute()
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip = "POSIX file modes, owners, and FIFOs are Linux behaviour; CI runs this on Linux.";
        }
    }
}

/// <summary>
/// A theory that runs only on Linux, for POSIX signals and process
/// behaviour, reported as skipped elsewhere.
/// </summary>
internal sealed class LinuxTheoryAttribute : TheoryAttribute
{
    public LinuxTheoryAttribute()
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip = "POSIX signals are Linux behaviour here; CI runs this on Linux.";
        }
    }
}

/// <summary>
/// A fact that runs only on Windows, reported as skipped elsewhere, for the
/// Windows half of a platform rule whose Linux half is a
/// <see cref="LinuxFactAttribute"/>.
/// </summary>
internal sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Windows behaviour (named pipes, Credential Manager); CI runs this on its Windows job.";
        }
    }
}

/// <summary>
/// A clock whose timers record the delay asked of them and, unless
/// <see cref="Hold"/> is set, fire at once, advancing the clock by that
/// delay. So a test asserts the waits the CLI asked for without sleeping
/// through any of them.
/// </summary>
internal sealed class RecordingTimeProvider : TimeProvider
{
    private readonly List<TimeSpan> delays = [];
    private readonly TaskCompletionSource firstDelay = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DateTimeOffset now = new(2026, 10, 26, 12, 0, 0, TimeSpan.Zero);

    /// <summary>When set, a timer records its delay and never fires.</summary>
    public bool Hold { get; init; }

    public IReadOnlyList<TimeSpan> Delays
    {
        get
        {
            lock (delays)
            {
                return [.. delays];
            }
        }
    }

    /// <summary>Completes when the first delay has been asked for.</summary>
    public Task FirstDelay => firstDelay.Task;

    public override DateTimeOffset GetUtcNow()
    {
        lock (delays)
        {
            return now;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);
        Debug.Assert(period == Timeout.InfiniteTimeSpan, "The CLI asks for one-shot waits only.");
        lock (delays)
        {
            delays.Add(dueTime);
            now += dueTime;
        }

        firstDelay.TrySetResult();
        if (!Hold)
        {
            ThreadPool.QueueUserWorkItem(_ => callback(state));
        }

        return new InertTimer();
    }

    private sealed class InertTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            return false;
        }

        public void Dispose()
        {
            // Nothing was scheduled that could still fire.
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>
/// A key-file system that answers from a script: the inspections of the
/// path, the inspections of the opened handle, and the content, counting
/// each call. It drives the owner-mismatch and replaced-file branches, which
/// a test without root cannot produce on a real file system.
/// </summary>
internal sealed class ScriptedKeyFileSystem(
    uint effectiveUserId,
    KeyFileStatus[] pathStats,
    KeyFileStatus[] handleStats,
    byte[] content) : KeyFileSystem
{
    private readonly KeyFileStatus[] handleStats = handleStats;

    private readonly byte[] content = content;

    public int PathStatCalls { get; private set; }

    public int HandleStatCalls { get; private set; }

    public int Opens { get; private set; }

    public override bool ChecksOwnership => true;

    public override uint EffectiveUserId => effectiveUserId;

    public static KeyFileStatus File(ulong inode, uint owner = 1000, uint mode = 0b110_000_000)
    {
        return new KeyFileStatus(KeyFileKind.Regular, 64769, inode, owner, mode);
    }

    public override KeyFileStatus Stat(string path)
    {
        return pathStats[PathStatCalls++];
    }

    public override KeyFileHandle Open(string path)
    {
        Opens++;
        return new Handle(this);
    }

    private sealed class Handle(ScriptedKeyFileSystem files) : KeyFileHandle
    {
        public override KeyFileStatus Stat()
        {
            return files.handleStats[files.HandleStatCalls++];
        }

        public override int Read(Span<byte> buffer, long offset)
        {
            int available = Math.Max(0, files.content.Length - (int)offset);
            int count = Math.Min(available, buffer.Length);
            files.content.AsSpan((int)offset, count).CopyTo(buffer);
            return count;
        }

        protected override void Dispose(bool disposing)
        {
            // Nothing is held open.
        }
    }
}

/// <summary>
/// A credential store that answers every read with one scripted result, and
/// records the target names it was asked for, so a test can tell a store
/// that was never read from one that was.
/// </summary>
internal sealed class ScriptedCredentialStore(StoredCredential result) : CredentialStore
{
    private readonly List<string> targets = [];

    public IReadOnlyList<string> Targets => targets;

    /// <summary>The blob handed out, which the CLI is expected to clear.</summary>
    public byte[]? Blob => result.Blob;

    public static ScriptedCredentialStore Holding(byte[] blob)
    {
        return new ScriptedCredentialStore(new StoredCredential(StoredCredentialStatus.Found, blob));
    }

    public override StoredCredential ReadGeneric(string target)
    {
        targets.Add(target);
        return result;
    }
}
