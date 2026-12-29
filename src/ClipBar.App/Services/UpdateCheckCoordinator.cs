using ClipBar.App.Localization;

namespace ClipBar.App.Services;

internal sealed class UpdateCheckCoordinator
{
    private CancellationTokenSource? _pending;
    private bool _manual;
    private bool _stopped;

    public async Task RequestAsync(bool manual, Func<CancellationToken, Task<UpdateCheckResult>> check,
        Action<UpdateCheckResult, bool> report)
    {
        if (_stopped) return;
        if (_pending is not null)
        {
            _manual |= manual;
            return;
        }

        using var pending = new CancellationTokenSource();
        _pending = pending;
        _manual = manual;
        try
        {
            UpdateCheckResult result;
            try
            {
                result = await check(pending.Token);
            }
            catch (OperationCanceledException) when (pending.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                AppLog.Error("Check updates", exception);
                result = new UpdateCheckResult(UpdateCheckStatus.Failed, L.Get("Common.Unknown"), Error: L.Get("Common.UnknownError"));
            }

            if (!_stopped) report(result, _manual);
        }
        finally
        {
            _pending = null;
        }
    }

    public void Stop()
    {
        if (_stopped) return;
        _stopped = true;
        try { _pending?.Cancel(); }
        catch (AggregateException exception) { AppLog.Error("Cancel update check", exception); }
    }
}
