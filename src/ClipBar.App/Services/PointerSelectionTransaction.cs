using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using ClipBar.App.Platform;

namespace ClipBar.App.Services;

/// <summary>Action identity, independent of a recycled container or mutable view model.</summary>
internal readonly record struct PointerRowIdentity(
    string Id, string Hash, long UpdatedAt, bool IsPinned, string? CollectionId, long SnapshotRevision = 0);

internal readonly record struct PointerSelectionRestore(bool ShouldRestore, string? PreviousId);

/// <summary>A release can consume one press, never a different row, binding, publication or HWND.</summary>
internal sealed class PointerSelectionTransaction
{
    private PointerRowIdentity _pressed;
    private string? _previousId;
    private long _bindingVersion;
    private long _publicationVersion;
    private long _inputSequence;
    private IntPtr _windowHandle;
    public bool IsActive { get; private set; }

    public void Begin(PointerRowIdentity pressed, string? previousId, long bindingVersion,
        long publicationVersion, long inputSequence, IntPtr windowHandle)
    {
        _pressed = pressed;
        _previousId = previousId;
        _bindingVersion = bindingVersion;
        _publicationVersion = publicationVersion;
        _inputSequence = inputSequence;
        _windowHandle = windowHandle;
        IsActive = windowHandle != IntPtr.Zero;
    }

    public bool MayCommit(PointerRowIdentity current, long bindingVersion,
        long publicationVersion, long inputSequence, IntPtr windowHandle, bool releasedInside)
        => IsActive && releasedInside && windowHandle != IntPtr.Zero && _pressed == current
            && _bindingVersion == bindingVersion && _publicationVersion == publicationVersion
            && _inputSequence == inputSequence && _windowHandle == windowHandle;

    public bool Commit(PointerRowIdentity current, long bindingVersion,
        long publicationVersion, long inputSequence, IntPtr windowHandle, bool releasedInside)
    {
        var valid = MayCommit(current, bindingVersion, publicationVersion, inputSequence, windowHandle, releasedInside);
        IsActive = false; // A failed release also consumes the press; a late Click cannot retry it.
        return valid;
    }

    public PointerSelectionRestore Cancel(long currentInputSequence)
    {
        var restore = IsActive && _inputSequence == currentInputSequence;
        IsActive = false;
        return new PointerSelectionRestore(restore, _previousId);
    }
}

/// <summary>Pointer-only paint. It never writes the semantic selector or the history snapshot.</summary>
public static class PointerSelectionVisual
{
    private static readonly DependencyPropertyKey IsPressedPropertyKey = DependencyProperty.RegisterAttachedReadOnly(
        "IsPressed", typeof(bool), typeof(PointerSelectionVisual),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));

    public static readonly DependencyProperty IsPressedProperty = IsPressedPropertyKey.DependencyProperty;
    public static bool GetIsPressed(DependencyObject element) => (bool)element.GetValue(IsPressedProperty);
    internal static void SetIsPressed(DependencyObject element, bool value) => element.SetValue(IsPressedPropertyKey, value);
}

internal readonly record struct PointerSelectionTarget(
    FrameworkElement Element, object Row, PointerRowIdentity Identity, long BindingVersion, long PublicationVersion);

/// <summary>The native input boundary. Tests replace it without moving the pointer or taking capture.</summary>
internal sealed record PointerSelectionEnvironment(
    Func<FrameworkElement, IntPtr> WindowHandle,
    Func<FrameworkElement, bool> InsideRowBody,
    Func<bool> LeftButtonDown,
    Func<UIElement, bool> Capture,
    Action<UIElement> ReleaseCapture)
{
    internal static readonly PointerSelectionEnvironment Native = new(
        PointerInside.WindowHandle, PointerInside.HistoryRowBody, PointerInside.LeftButtonDown,
        root => Mouse.Capture(root, CaptureMode.SubTree),
        root => { if (ReferenceEquals(Mouse.Captured, root)) Mouse.Capture(null); });
}

/// <summary>
/// Claims row-body mouse presses before native ListBox/Button drag-selection. Only routed Up
/// can submit. Capture loss, recycling and the active-only physical-button watch only cancel.
/// </summary>
internal sealed class PointerSelectionController : IDisposable
{
    private readonly UIElement _inputRoot;
    private readonly Func<object?, PointerSelectionTarget?> _targetFromSource;
    private readonly Func<PointerSelectionTarget, bool> _isCurrent;
    private readonly Action<PointerSelectionTarget> _commit;
    private readonly PointerSelectionEnvironment _environment;
    private readonly PointerSelectionTransaction _transaction = new();
    private readonly DispatcherTimer _releaseWatch;
    private PointerSelectionTarget? _target;
    private long _sequence;
    private int _pressedTimestamp;
    private bool _disposed;

    internal PointerSelectionController(UIElement inputRoot,
        Func<object?, PointerSelectionTarget?> targetFromSource,
        Func<PointerSelectionTarget, bool> isCurrent, Action<PointerSelectionTarget> commit,
        PointerSelectionEnvironment? environment = null)
    {
        _inputRoot = inputRoot;
        _targetFromSource = targetFromSource;
        _isCurrent = isCurrent;
        _commit = commit;
        _environment = environment ?? PointerSelectionEnvironment.Native;
        _releaseWatch = new DispatcherTimer(DispatcherPriority.Input, inputRoot.Dispatcher)
        { Interval = TimeSpan.FromMilliseconds(40) };
        _releaseWatch.Tick += OnPhysicalButtonCheck;
        inputRoot.AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(OnPreviewMouseDown), true);
        inputRoot.AddHandler(Mouse.PreviewMouseUpEvent, new MouseButtonEventHandler(OnPreviewMouseUp), true);
        inputRoot.AddHandler(Mouse.LostMouseCaptureEvent, new MouseEventHandler(OnLostMouseCapture), true);
        inputRoot.AddHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler(OnPreviewKeyDown), true);
        inputRoot.IsVisibleChanged += OnVisibilityChanged;
        inputRoot.IsEnabledChanged += OnEnabledChanged;
        if (inputRoot is FrameworkElement element) element.Unloaded += OnUnloaded;
    }

    internal bool IsActive => _transaction.IsActive;
    internal FrameworkElement? PressedElement => _target?.Element;
    internal bool IsWatchingPhysicalRelease => _releaseWatch.IsEnabled;
    // Main-panel-only notification after routed Down has secured the actual gesture.
    internal Action<PointerSelectionTarget>? Pressed { get; set; }
    internal Action? Cancelled { get; set; }

    internal PointerSelectionTarget? EligiblePressTarget(object? source)
        => (!_disposed && _inputRoot.IsEnabled && !IsIndependentInput(source)
            && _targetFromSource(source) is { } target && target.Element.IsEnabled && _isCurrent(target)) ? target : null;

    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e) => PreviewMouseDown(e);
    internal void PreviewMouseDown(MouseButtonEventArgs e)
    {
        if (_disposed || e.Handled) return;
        Cancel();
        if (!_inputRoot.IsEnabled) return;
        if (e.ChangedButton != MouseButton.Left || IsIndependentInput(e.OriginalSource)) return;
        // Empty list space, separators and row margins cannot start native drag-selection either.
        e.Handled = true;
        if (EligiblePressTarget(e.OriginalSource) is not { } target) return;
        var handle = _environment.WindowHandle(target.Element);
        if (handle == IntPtr.Zero || handle != RootWindowHandle() || !_environment.LeftButtonDown()
            || !_environment.InsideRowBody(target.Element)) return;
        var sequence = ++_sequence;
        _pressedTimestamp = e.Timestamp;
        _target = target;
        target.Element.DataContextChanged += OnTargetDataContextChanged;
        target.Element.Unloaded += OnTargetUnloaded;
        _transaction.Begin(target.Identity, null, target.BindingVersion, target.PublicationVersion, sequence, handle);
        if (!_environment.Capture(_inputRoot) || !IsSameGesture(sequence))
        {
            if (IsSameGesture(sequence)) Cancel();
            return;
        }
        PointerSelectionVisual.SetIsPressed(target.Element, true);
        if (IsSameGesture(sequence))
        {
            _releaseWatch.Start();
            Pressed?.Invoke(target);
        }
    }

    private void OnPreviewMouseUp(object sender, MouseButtonEventArgs e) => PreviewMouseUp(e);
    internal void PreviewMouseUp(MouseButtonEventArgs e)
    {
        if (_disposed || e.ChangedButton != MouseButton.Left) return;
        if (!IsActive && IsIndependentInput(e.OriginalSource)) return;
        // Even a duplicate/late mouse Up must not fall through to an old paste/Click route.
        e.Handled = true;
        // WPF timestamps wrap as signed ints. A release queued before a replacement Down
        // cannot consume that new gesture, even if it reaches the same recycled row.
        if (IsActive && unchecked(e.Timestamp - _pressedTimestamp) < 0) return;
        TryCommitRelease();
    }

    private bool TryCommitRelease()
    {
        if (_disposed || _target is not { } target || !IsActive) return false;
        var sequence = _sequence;
        var handle = _environment.WindowHandle(target.Element);
        var inside = _inputRoot.IsEnabled && target.Element.IsEnabled && !_environment.LeftButtonDown()
            && handle == RootWindowHandle() && _isCurrent(target) && IsSameGesture(sequence) && _environment.InsideRowBody(target.Element);
        if (!IsSameGesture(sequence)) return false;
        var valid = _transaction.Commit(target.Identity, target.BindingVersion, target.PublicationVersion,
            sequence, handle, inside);
        ClearPressedTarget(target);
        // Clearing paint/capture can synchronously publish or start a different gesture.
        if (!valid || _sequence != sequence || !_inputRoot.IsEnabled || !target.Element.IsEnabled
            || !_isCurrent(target) || _environment.WindowHandle(target.Element) != handle
            || RootWindowHandle() != handle)
        {
            if (_sequence == sequence) Cancelled?.Invoke();
            return false;
        }
        _commit(target);
        return true;
    }

    internal void NotifyInputChanged() => Cancel();

    internal void Cancel()
    {
        var hadPress = IsActive;
        _transaction.Cancel(_sequence);
        _sequence++;
        if (hadPress) Cancelled?.Invoke();
        if (_target is { } target) ClearPressedTarget(target);
        else _releaseWatch.Stop();
    }

    private bool IsSameGesture(long sequence) => !_disposed && IsActive && _sequence == sequence;
    private IntPtr RootWindowHandle() => _inputRoot is FrameworkElement root
        ? _environment.WindowHandle(root) : IntPtr.Zero;

    private void ClearPressedTarget(PointerSelectionTarget target)
    {
        _releaseWatch.Stop();
        target.Element.DataContextChanged -= OnTargetDataContextChanged;
        target.Element.Unloaded -= OnTargetUnloaded;
        _target = null;
        PointerSelectionVisual.SetIsPressed(target.Element, false);
        // Do not release a replacement gesture's capture from a reentrant visual observer.
        if (_target is null) _environment.ReleaseCapture(_inputRoot);
    }

    private void OnPhysicalButtonCheck(object? sender, EventArgs e) => ObservePhysicalButton();
    internal void ObservePhysicalButton()
    {
        if (!IsActive || _target is not { } target) return;
        // In non-activating compact windows WPF may never route Up. This is cancellation only,
        // even if the physical pointer is still inside. A poll is never evidence of a choice.
        if (!_inputRoot.IsEnabled || !target.Element.IsEnabled || !_environment.LeftButtonDown() || !_isCurrent(target)
            || _environment.WindowHandle(target.Element) != RootWindowHandle()
            || !_transaction.MayCommit(target.Identity, target.BindingVersion, target.PublicationVersion,
                _sequence, _environment.WindowHandle(target.Element), releasedInside: true)) Cancel();
    }

    private bool IsIndependentInput(object? source)
    {
        for (var node = source as DependencyObject; node is not null; node = ElementTree.ParentOf(node))
        {
            if (ReferenceEquals(node, _inputRoot)) break;
            if (node is ButtonBase and not ClipBar.App.Controls.PointerHistoryRowButton or ScrollBar or Thumb or TextBoxBase)
                return true;
        }
        return false;
    }

    private void OnLostMouseCapture(object sender, MouseEventArgs e) { if (IsActive) Cancel(); }
    private void OnPreviewKeyDown(object sender, KeyEventArgs e) => Cancel();
    private void OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    { if (e.NewValue is false) Cancel(); }
    private void OnEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
    { if (e.NewValue is false) Cancel(); }
    private void OnUnloaded(object sender, RoutedEventArgs e) => Cancel();
    private void OnTargetDataContextChanged(object sender, DependencyPropertyChangedEventArgs e) => Cancel();
    private void OnTargetUnloaded(object sender, RoutedEventArgs e) => Cancel();

    public void Dispose()
    {
        if (_disposed) return;
        Cancel();
        _disposed = true;
        _releaseWatch.Tick -= OnPhysicalButtonCheck;
        _inputRoot.RemoveHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(OnPreviewMouseDown));
        _inputRoot.RemoveHandler(Mouse.PreviewMouseUpEvent, new MouseButtonEventHandler(OnPreviewMouseUp));
        _inputRoot.RemoveHandler(Mouse.LostMouseCaptureEvent, new MouseEventHandler(OnLostMouseCapture));
        _inputRoot.RemoveHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler(OnPreviewKeyDown));
        _inputRoot.IsVisibleChanged -= OnVisibilityChanged;
        _inputRoot.IsEnabledChanged -= OnEnabledChanged;
        if (_inputRoot is FrameworkElement element) element.Unloaded -= OnUnloaded;
    }
}
