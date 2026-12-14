using System.Windows;
using ClipBar.App.Platform;

namespace ClipBar.App;

/// <summary>
/// Owns one collection window and its interaction lease through Closed, including modeless
/// windows whose Show returns immediately. The show boundary is injectable without native input.
/// </summary>
internal sealed class CollectionDialogSession(
    Func<IDisposable> beginInteraction,
    Action<Window, bool>? show = null)
{
    private Window? _window;
    private bool _opening;

    internal bool IsOpen => _opening || _window is not null;

    internal static bool UseModeless(bool panelPinned, Window? requestedOwner, Window panel)
        => panelPinned && (requestedOwner is null || ReferenceEquals(requestedOwner, panel));

    internal bool TryOpen(Func<Window> create, Window? owner, bool modeless, Action? onClosed = null)
    {
        if (IsOpen) return false;
        _opening = true;
        IDisposable? interaction = null;
        Window? window = null;
        EventHandler? closedHandler = null;
        var released = false;
        void Release()
        {
            if (released) return;
            released = true;
            if (window is not null && closedHandler is not null) window.Closed -= closedHandler;
            if (ReferenceEquals(_window, window)) _window = null;
            _opening = false;
            try { interaction?.Dispose(); }
            finally { onClosed?.Invoke(); }
        }

        try
        {
            interaction = beginInteraction();
            window = create();
            _window = window;
            // ShowDialog itself remembers the previously active HWND even with a null owner.
            // A pinned-panel interaction must therefore be genuinely modeless and ownerless.
            window.Owner = modeless ? null : owner is { IsVisible: true } ? owner : null;
            if (window.Owner is null) window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            closedHandler = (_, _) => Release();
            window.Closed += closedHandler;
            (show ?? ShowWindow)(window, modeless);
            if (!modeless) Release();
            return true;
        }
        catch
        {
            try { window?.Close(); }
            catch (InvalidOperationException) { }
            finally { Release(); }
            throw;
        }
    }

    private static void ShowWindow(Window window, bool modeless)
    {
        FlashFreeShow.Prepare(window);
        if (modeless) window.Show();
        else window.ShowDialog();
    }
}
