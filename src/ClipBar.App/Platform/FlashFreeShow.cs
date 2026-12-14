using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace ClipBar.App.Platform;

/// <summary>Keep a transient window cloaked while WPF prepares its first content.</summary>
internal sealed record FlashFreeShowEffects(Func<bool> IsVisible, Action<IntPtr, bool> SetCloaked);

public static class FlashFreeShow
{
    private static readonly ConditionalWeakTable<Window, Preparation> Preparations = new();

    /// <summary>Each preparation owns only this window instance's pending reveal and activation.</summary>
    public static void Prepare(Window window, Action? afterFirstFrame = null)
        => PrepareGuarded(window, afterFirstFrame, mayReveal: null);

    internal static void PrepareGuarded(Window window, Action? afterFirstFrame, Func<bool>? mayReveal,
        FlashFreeShowEffects? effects = null)
    {
        window.Dispatcher.VerifyAccess();
        if (Preparations.TryGetValue(window, out var previous)) previous.Cancel();
        var preparation = new Preparation(window, afterFirstFrame, mayReveal, effects);
        Preparations.Add(window, preparation);
        preparation.Attach();
    }

    private sealed class Preparation(Window window, Action? afterFirstFrame, Func<bool>? mayReveal,
        FlashFreeShowEffects? effects)
    {
        private IntPtr _handle;
        private bool _finished;
        private int _frames;
        private DispatcherOperation? _fallback;
        private EventHandler? _rendering;

        internal void Attach()
        {
            window.Closed += OnClosed;
            window.IsVisibleChanged += OnVisibilityChanged;
            window.ContentRendered += OnContentRendered;
            _handle = new WindowInteropHelper(window).Handle;
            if (_handle == IntPtr.Zero) window.SourceInitialized += OnSourceInitialized;
            else SetCloaked(_handle, true);
            _fallback = window.Dispatcher.BeginInvoke(new Action(Release), DispatcherPriority.ApplicationIdle);
        }

        private void OnSourceInitialized(object? sender, EventArgs args)
        {
            window.SourceInitialized -= OnSourceInitialized;
            if (_finished) return;
            _handle = new WindowInteropHelper(window).Handle;
            if (_handle != IntPtr.Zero) SetCloaked(_handle, true);
        }

        private void OnContentRendered(object? sender, EventArgs args)
        {
            window.ContentRendered -= OnContentRendered;
            if (_finished || _rendering is not null) return;
            // These are WPF render callbacks, not evidence that DWM presented the content.
            _rendering = (_, _) => { if (++_frames >= 2) Release(); };
            CompositionTarget.Rendering += _rendering;
        }

        private void OnClosed(object? sender, EventArgs args) => Cancel();
        private void OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args)
        {
            if (args.NewValue is false) Cancel();
        }

        private void Release()
        {
            if (_finished) return;
            if (!(effects?.IsVisible() ?? window.IsVisible) || _handle == IntPtr.Zero
                || new WindowInteropHelper(window).Handle != _handle
                || !Preparations.TryGetValue(window, out var current) || !ReferenceEquals(current, this) || !MayReveal())
            {
                Cancel();
                return;
            }
            var handle = _handle;
            Cancel();
            SetCloaked(handle, false);
            afterFirstFrame?.Invoke();
        }

        private bool MayReveal()
        {
            try { return mayReveal?.Invoke() ?? true; }
            catch { return false; }
        }

        private void SetCloaked(IntPtr handle, bool cloaked)
        {
            if (effects is null) NativeMethods.SetWindowCloaked(handle, cloaked);
            else effects.SetCloaked(handle, cloaked);
        }

        internal void Cancel()
        {
            if (_finished) return;
            _finished = true;
            window.Closed -= OnClosed;
            window.IsVisibleChanged -= OnVisibilityChanged;
            window.ContentRendered -= OnContentRendered;
            window.SourceInitialized -= OnSourceInitialized;
            if (_rendering is not null) CompositionTarget.Rendering -= _rendering;
            _rendering = null;
            if (_fallback?.Status == DispatcherOperationStatus.Pending) _fallback.Abort();
            _fallback = null;
            if (Preparations.TryGetValue(window, out var current) && ReferenceEquals(current, this))
                Preparations.Remove(window);
        }
    }
}
