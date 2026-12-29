namespace ClipBar.App.Services;

/// <summary>Clears a compact window reference only for that window's own close callback.</summary>
internal static class CompactWindowLifetime
{
    internal static void RetireBusy(ref CompactPanelWindow? current)
    {
        if (current is not { IsPasting: true } busy) return;
        current = null;
        busy.Close();
    }

    public static void ClearIfCurrent<T>(ref T? current, T closed) where T : class
    {
        if (ReferenceEquals(current, closed))
        {
            current = null;
        }
    }
}
