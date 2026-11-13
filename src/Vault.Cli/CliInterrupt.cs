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
/// <c>vault run</c> starts its child through <see cref="StartChild"/>, under
/// the same lock a signal takes, so every signal lands on exactly one side of
/// the start: before it, the run is cancelled and no child starts (115);
/// after it, the signal is the child's to act on, and the CLI waits for the
/// child and exits with its status.
/// </remarks>
internal sealed class CliInterrupt : IDisposable
{
    private readonly CancellationTokenSource source = new();

    private readonly Lock gate = new();

    private ChildProcess? child;

    private bool childStarted;

    public CancellationToken Token => source.Token;

    public bool IsRaised => source.IsCancellationRequested;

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
        lock (gate)
        {
            if (child is not null)
            {
                if (signal is PosixSignal received)
                {
                    child.Forward(received);
                }

                return;
            }

            if (childStarted)
            {
                // A child has run, so the run's code is settled by it, or by
                // 117 if the CLI killed it; a late signal changes neither.
                return;
            }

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

    /// <summary>
    /// Starts the child unless the run has been interrupted, in which case
    /// nothing starts and the caller reports 115.
    /// </summary>
    public ChildProcess? StartChild(Func<ChildProcess> start)
    {
        ArgumentNullException.ThrowIfNull(start);
        lock (gate)
        {
            if (IsRaised)
            {
                return null;
            }

            child = start();
            childStarted = true;
            return child;
        }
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
}
