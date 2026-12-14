namespace ClipBar.App.Platform;

/// <summary>
/// Orders settings reveals against competing panel/compact/close intents. Use on the UI
/// dispatcher thread; the delegates can reenter this coordinator but need no window types.
/// </summary>
internal sealed class SettingsRevealCoordinator
{
    private long _epoch;
    private bool _pending;

    /// <summary>Starts a reveal and supersedes every earlier callback.</summary>
    public long Begin()
    {
        _pending = true;
        return ++_epoch;
    }

    /// <summary>Call before a competing panel/compact intent or when settings closes/hides.</summary>
    public void Invalidate()
    {
        _pending = false;
        ++_epoch;
    }

    /// <summary>
    /// Consumes a current ticket once. A stale or non-current/non-visible window has no effects.
    /// Returns true only when both activation and panel hiding ran; activation can reenter and
    /// invalidate the intent, in which case the panel is left alone and false is returned.
    /// </summary>
    public bool TryComplete(long ticket, Func<bool> isCurrentVisible, Action activate, Action hidePanel)
    {
        if (!_pending || ticket != _epoch)
        {
            return false;
        }

        // Consume before invoking any delegate: a synchronous activation event must not replay
        // this same callback, and an invisible/closed completion must not revive on a later retry.
        _pending = false;
        if (!IsStillCurrent(ticket, isCurrentVisible))
        {
            return false;
        }

        activate();
        if (!IsStillCurrent(ticket, isCurrentVisible))
        {
            return false;
        }

        hidePanel();
        return true;
    }

    // Check the epoch on both sides of the injected predicate too: inspecting current visibility
    // may itself run caller code that introduces a newer intent.
    private bool IsStillCurrent(long ticket, Func<bool> isCurrentVisible) =>
        ticket == _epoch && isCurrentVisible() && ticket == _epoch;
}
