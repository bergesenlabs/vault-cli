namespace Vault.Cli;

/// <summary>
/// The one path an interrupt takes. <c>Program</c> raises it from the
/// <c>SIGINT</c> (Ctrl+C) and <c>SIGTERM</c> handlers. The request observes
/// it through its cancellation token, and the run checks it once more
/// immediately before the write, so an interrupt before the value is written
/// exits 115 with nothing on stdout. Once the write has started, an
/// interrupt no longer changes the outcome.
/// </summary>
internal sealed class CliInterrupt : IDisposable
{
    private readonly CancellationTokenSource source = new();

    public CancellationToken Token => source.Token;

    public bool IsRaised => source.IsCancellationRequested;

    public void Raise()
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

    public void Dispose()
    {
        source.Dispose();
    }
}
