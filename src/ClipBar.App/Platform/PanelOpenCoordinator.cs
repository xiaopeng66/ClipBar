namespace ClipBar.App.Platform;

internal sealed class PanelOpenCoordinator
{
    private long _version;
    private Action? _deferred;
    private bool _ready;
    private volatile bool _stopped;

    internal long Reserve() => Interlocked.Increment(ref _version);

    internal void Open(Action<Func<bool>> open) => Open(Reserve(), open);

    internal void Open(long version, Action<Func<bool>> open)
    {
        bool Current() => !_stopped && version == Volatile.Read(ref _version);
        if (!Current()) return;
        _deferred = null;
        if (_ready) open(Current);
        else _deferred = () => { if (Current()) open(Current); };
    }

    internal void Ready()
    {
        _ready = true;
        var pending = _deferred;
        _deferred = null;
        pending?.Invoke();
    }

    internal void TryStartup(Action<Func<bool>> open)
    {
        if (Interlocked.CompareExchange(ref _version, 1, 0) == 0) Open(1, open);
    }

    internal void Stop()
    {
        _stopped = true;
        _deferred = null;
        Interlocked.Increment(ref _version);
    }
}
