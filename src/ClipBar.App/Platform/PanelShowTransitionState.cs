namespace ClipBar.App.Platform;

/// <summary>A pending cloak belongs to the current panel session, not to its first callback.</summary>
internal sealed class PanelShowTransitionState
{
    private long _generation;
    public bool IsActive { get; private set; }

    public void Begin(long generation)
    {
        _generation = generation;
        IsActive = true;
    }

    public bool TryTakeOver(long generation)
    {
        if (!IsActive || _generation == generation) return false;
        _generation = generation;
        return true;
    }

    public bool TryComplete(long generation, out bool wasTransitioning)
    {
        wasTransitioning = false;
        if (IsActive && _generation != generation) return false;
        wasTransitioning = IsActive;
        Reset();
        return true;
    }

    public void Reset()
    {
        IsActive = false;
        _generation = 0;
    }
}
