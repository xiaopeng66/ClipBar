namespace ClipBar.App;

/// <summary>A frozen menu-opening intent, independent of the most recent input after its query.</summary>
internal sealed record CollectionFilterRequest(
    long Sequence,
    long Generation,
    CancellationToken CancellationToken,
    IntPtr PanelHandle,
    bool KeyboardInvocation);

/// <summary>
/// Last-request-wins across the repository await, the dispatcher show and the first-frame
/// activation boundary. A rejected ticket is dead even if the user later returns to the panel.
/// </summary>
internal sealed class CollectionFilterRequestGate
{
    private long _sequence;
    private long _shownSequence;

    internal CollectionFilterRequest Begin(long generation, CancellationToken cancellationToken, IntPtr panelHandle, bool keyboardInvocation)
        => new(++_sequence, generation, cancellationToken, panelHandle, keyboardInvocation);

    internal void Invalidate() => _sequence++;

    internal void End(CollectionFilterRequest request)
    {
        if (request.Sequence == _sequence) Invalidate();
    }

    internal bool IsCurrent(CollectionFilterRequest request, long generation, bool currentSession, bool visible,
        IntPtr foreground, IntPtr allowedMenuHandle = default)
    {
        var current = request.Sequence == _sequence && request.Generation == generation
            && !request.CancellationToken.IsCancellationRequested && currentSession && visible
            && request.PanelHandle != IntPtr.Zero
            && (foreground == request.PanelHandle || (allowedMenuHandle != IntPtr.Zero && foreground == allowedMenuHandle));
        if (!current && request.Sequence == _sequence) Invalidate();
        return current;
    }

    internal bool TryConsume(CollectionFilterRequest request, long generation, bool currentSession, bool visible, IntPtr foreground)
    {
        if (_shownSequence == request.Sequence || !IsCurrent(request, generation, currentSession, visible, foreground)) return false;
        _shownSequence = request.Sequence;
        return true;
    }
}
