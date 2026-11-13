using System.Runtime.InteropServices;

namespace Vault.Cli;

/// <summary>
/// The one path an interrupt takes. <c>Program</c> raises it from the
/// <c>SIGINT</c> (Ctrl+C) and <c>SIGTERM</c> handlers. The request observes
/// it through its cancellation token, and the run checks it once more
/// immediately before the write, so an interrupt before the value is written
/// exits 115 with nothing on stdout. Once the write has started, an
/// interrupt no longer changes the outcome.
/// </summary>
/// <remarks>
/// <para>
/// <c>vault run</c> starts its child through <see cref="StartChild"/>, under
/// the same lock a signal takes, so every signal lands on exactly one side of
/// the start: before it, the run is cancelled and no child starts (115);
/// after it, the signal is the child's to act on, and the CLI waits for the
/// child and exits with its status.
/// </para>
/// <para>
/// A signal that arrives while the child is being started counts as before
/// it. The child did not exist when the signal was sent, so neither a
/// terminal nor the console delivered it there, and forwarding cannot be
/// relied on to make up for that: the CLI does not forward a terminal's
/// signals while it is in the terminal's foreground group, and on Windows
/// never. So every signal is counted before it waits for the lock, the start
/// compares the count with the signals that have taken the lock, and if one
/// is waiting the child is killed and reaped and the run exits 115. A signal
/// is counted when the runtime runs its handler, a moment after the kernel
/// delivered it, so that moment is the one compared.
/// </para>
/// </remarks>
internal sealed class CliInterrupt : IDisposable
{
    private readonly CancellationTokenSource source = new();

    private readonly Lock gate = new();

    private ChildProcess? child;

    private bool childStarted;

    /// <summary>Every signal raised, counted before it takes the lock.</summary>
    private int received;

    /// <summary>The signals that have taken the lock; changed only under it.</summary>
    private int handled;

    public CancellationToken Token => source.Token;

    public bool IsRaised => source.IsCancellationRequested;

    /// <summary>How many signals have been raised, including any still waiting for the lock.</summary>
    public int Received => Volatile.Read(ref received);

    /// <summary>Whether a raised signal is still waiting for the lock. Read under it.</summary>
    private bool Waiting => Volatile.Read(ref received) != handled;

    public void Raise()
    {
        Raise(null);
    }

    /// <summary>
    /// Cancels the run, or, once a child has started, passes the signal to
    /// it instead.
    /// </summary>
    public void Raise(PosixSignal? signal)
    {
        Interlocked.Increment(ref received);
        lock (gate)
        {
            handled++;
            if (child is not null)
            {
                if (signal is PosixSignal forwarded)
                {
                    child.Forward(forwarded);
                }

                return;
            }

            if (childStarted)
            {
                // A child has run, so the run's code is settled by it, or by
                // 117 if the CLI killed it; a late signal changes neither.
                return;
            }

            Cancel();
        }
    }

    /// <summary>
    /// Starts the child unless the run has been interrupted, in which case
    /// nothing starts and the caller reports 115. A signal that arrives while
    /// the child is starting interrupts the run too: the child is killed and
    /// reaped before this returns, and the caller reports 115.
    /// </summary>
    public ChildProcess? StartChild(Func<ChildProcess> start)
    {
        ArgumentNullException.ThrowIfNull(start);
        ChildProcess started;
        lock (gate)
        {
            if (IsRaised || Waiting)
            {
                Cancel();
                return null;
            }

            started = start();
            if (!Waiting)
            {
                child = started;
                childStarted = true;
                return child;
            }

            Cancel();
        }

        using (started)
        {
            started.TerminateAndWait();
        }

        return null;
    }

    /// <summary>
    /// The child has exited and is about to be disposed, so no later signal
    /// is passed to it, and none cancels the run either.
    /// </summary>
    public void ChildExited()
    {
        lock (gate)
        {
            child = null;
        }
    }

    public void Dispose()
    {
        source.Dispose();
    }

    private void Cancel()
    {
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // A signal that lands while the process is already returning has
            // nothing left to interrupt.
        }
    }
}
