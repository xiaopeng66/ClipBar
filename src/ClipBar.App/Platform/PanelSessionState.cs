namespace ClipBar.App.Platform;

public enum PanelHideReason
{
    Deactivated,
    OutsideClick,
    FocusWatchdog,
    SuppressionEnded,
    Paste,
    Explicit,
}

/// <summary>Pure lifetime of one pending/visible panel session; no HWND or dispatcher operations.</summary>
internal sealed class PanelSessionState(bool holdOpen = false)
{
    private CancellationTokenSource _cancellation = new();
    private int _trackingSuspensions;
    private int _ownedInteractions;
    private bool _stopped;

    public long Generation { get; private set; }
    public bool IsOpen { get; private set; }
    public bool IsPinned { get; private set; }
    public long PinRevision { get; private set; }
    public bool HasCompletedShow { get; private set; }

    public void BeginShowRequest(long generation)
    {
        if (MayAffectVisibleSession(generation))
        {
            HasCompletedShow = false;
        }
    }

    public void MarkShown(long generation)
    {
        if (MayAffectVisibleSession(generation) && !_cancellation.IsCancellationRequested)
        {
            HasCompletedShow = true;
        }
    }

    public bool AutoHideSuppressed => _trackingSuspensions > 0;
    public bool HasOwnedInteraction => _ownedInteractions > 0;
    public bool CanTrackTarget => IsOpen && HasCompletedShow && !_stopped
        && !_cancellation.IsCancellationRequested && !AutoHideSuppressed;
    public CancellationToken CancellationToken => _cancellation.Token;

    public long Open(bool pinnedByDefault)
    {
        if (_stopped || (IsOpen && !_cancellation.IsCancellationRequested))
        {
            return Generation;
        }

        // Settings can cancel operations before its first frame actually hides the panel. A
        // later explicit show is a new intent/session, but the still-visible session's pin is
        // not replaced by the saved opening preference.
        var pin = IsOpen ? IsPinned : pinnedByDefault;
        _cancellation.Cancel();
        _cancellation.Dispose();
        _cancellation = new CancellationTokenSource();
        Generation++;
        IsOpen = true;
        IsPinned = pin;
        HasCompletedShow = false;
        _trackingSuspensions = 0;
        _ownedInteractions = 0;
        return Generation;
    }

    public void SetPinned(bool pinned)
    {
        if (IsOpen && !_stopped && IsPinned != pinned)
        {
            IsPinned = pinned;
            PinRevision++;
        }
    }

    public bool TryHide(PanelHideReason reason)
    {
        if (reason == PanelHideReason.Explicit)
        {
            // Explicit cancel also invalidates work after a normal paste already hid the panel.
            _cancellation.Cancel();
        }
        else if (!PanelDismissPolicy.MayAutomaticallyHide(IsPinned, holdOpen))
        {
            return false;
        }

        var wasOpen = IsOpen;
        IsOpen = false;
        IsPinned = false;
        HasCompletedShow = false;
        _trackingSuspensions = 0;
        _ownedInteractions = 0;
        return wasOpen;
    }

    public bool MayAffectVisibleSession(long generation)
        => !_stopped && IsOpen && generation == Generation;

    public IDisposable SuspendTracking(bool ownedInteraction = false)
    {
        if (IsOpen && !_stopped)
        {
            _trackingSuspensions++;
            if (ownedInteraction)
            {
                _ownedInteractions++;
            }
        }

        return new TrackingScope(this, Generation, ownedInteraction);
    }

    public void CancelPendingOperations() => _cancellation.Cancel();

    public void Stop()
    {
        TryHide(PanelHideReason.Explicit);
        _stopped = true;
    }

    private sealed class TrackingScope(PanelSessionState owner, long generation, bool ownedInteraction) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (owner.Generation == generation && owner._trackingSuspensions > 0)
            {
                owner._trackingSuspensions--;
                if (ownedInteraction)
                {
                    owner._ownedInteractions--;
                }
            }
        }
    }
}
