namespace ClipBar.App.Services;

/// <summary>
/// Runs cross-process UI Automation without letting a stalled provider block the caller or spawn
/// an unbounded number of additional workers. A timed-out provider keeps its purpose's slot
/// until it returns. Automatic gestures cannot occupy the slot reserved for explicit paste.
/// </summary>
internal sealed class BoundedUiAutomation
{
    internal static BoundedUiAutomation Gesture { get; } = new();
    internal static BoundedUiAutomation Paste { get; } = new();
    private readonly SemaphoreSlim _workerGate = new(1, 1);

    private BoundedUiAutomation() { }

    public async Task<T> RunAsync<T>(
        Func<T> operation,
        TimeSpan timeout,
        T fallback,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (!await _workerGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            {
                return fallback;
            }
        }
        catch (Exception)
        {
            return fallback;
        }

        Task<T> worker;
        try
        {
            worker = Task.Run(() =>
            {
                try
                {
                    return operation();
                }
                finally
                {
                    _workerGate.Release();
                }
            });
        }
        catch (Exception)
        {
            _workerGate.Release();
            return fallback;
        }

        try
        {
            return await worker.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return fallback;
        }
    }
}
