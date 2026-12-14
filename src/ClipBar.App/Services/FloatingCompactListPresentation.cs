using System.Windows;
using ClipBar.App.Platform;
using ClipBar.Core.Clipboard;
using ClipBar.Core.Models;

namespace ClipBar.App.Services;

/// <summary>
/// The terminal compact-window boundary. This adapter adds no query, cancellation or scheduling
/// logic. Its default implementation still forwards the legacy nullable preloaded path to the
/// compact window; AP06 sharing and the running/latest scheduler are separate, not implemented here.
/// </summary>
internal interface IFloatingCompactListPresentation
{
    event EventHandler? Closed;
    Window? NativeWindow { get; }
    bool IsVisible { get; }
    bool IsPointerOver { get; }
    double ActualWidth { get; }
    double ActualHeight { get; }
    void SetPasteContext(Task<PasteOriginEvidence> evidence, FloatingPasteSender? sender) { }
    Task PrepareAsync(IntPtr target, IReadOnlyList<ClipItem>? preloaded);
    Task ShowBelowAsync(Window anchor, IntPtr target, IReadOnlyList<ClipItem>? preloaded,
        Func<ClipItem, bool>? insertIntoOwnTextInput);
    void WarmRender(ScreenPoint anchor);
    void Close();
}

/// <summary>Default forwarding only: the existing compact window still owns every UI side effect.</summary>
internal sealed class WpfFloatingCompactListPresentation : IFloatingCompactListPresentation
{
    private readonly CompactPanelWindow _window;

    public WpfFloatingCompactListPresentation(
        IClipRepository repository, PasteService pasteService, Func<AppSettings> settings)
    {
        _window = new CompactPanelWindow(repository, pasteService, settings)
        {
            ManagedByCoordinator = true,
        };
    }

    public event EventHandler? Closed
    {
        add => _window.Closed += value;
        remove => _window.Closed -= value;
    }

    public Window NativeWindow => _window;
    public bool IsVisible => _window.IsVisible;
    public bool IsPointerOver => _window.IsPointerOver;
    public double ActualWidth => _window.ActualWidth;
    public double ActualHeight => _window.ActualHeight;

    public void SetPasteContext(Task<PasteOriginEvidence> evidence, FloatingPasteSender? sender)
        => _window.SetGestureOrigin(evidence, sender);

    public Task PrepareAsync(IntPtr target, IReadOnlyList<ClipItem>? preloaded)
        => _window.PrepareAsync(target, preloaded);

    public Task ShowBelowAsync(Window anchor, IntPtr target, IReadOnlyList<ClipItem>? preloaded,
        Func<ClipItem, bool>? insertIntoOwnTextInput)
        => _window.ShowBelowAsync(anchor, target, preloaded, insertIntoOwnTextInput);

    public void WarmRender(ScreenPoint anchor) => _window.WarmRender(anchor);
    public void Close() => _window.Close();
}
