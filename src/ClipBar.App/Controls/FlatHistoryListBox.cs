using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ClipBar.App.Platform;
using ClipBar.App.Services;
using ClipBar.App.ViewModels;
using ClipBar.Core.Models;

namespace ClipBar.App.Controls;

/// <summary>
/// One ListBox/one visual tree. Items/SelectedItem are physical slots; consumers MUST use
/// Display.FullRows, SelectedRow, ContainerFromRow and ScrollRowIntoView for logical history.
/// The bound logical source is never replaced, truncated, filtered or refreshed by this host.
/// </summary>
public sealed class FlatHistoryListBox : ListBox
{
    public static readonly DependencyProperty LogicalItemsSourceProperty = DependencyProperty.Register(
        nameof(LogicalItemsSource), typeof(ICollectionView), typeof(FlatHistoryListBox),
        new PropertyMetadata(null, OnLogicalItemsSourceChanged));
    public static readonly DependencyProperty SelectedRowProperty = DependencyProperty.Register(
        nameof(SelectedRow), typeof(ClipItemViewModel), typeof(FlatHistoryListBox),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            OnSelectedRowChanged));
    public static readonly DependencyProperty HeaderTemplateProperty = DependencyProperty.Register(
        nameof(HeaderTemplate), typeof(DataTemplate), typeof(FlatHistoryListBox), new PropertyMetadata(null));
    public static readonly DependencyProperty HeaderContainerStyleProperty = DependencyProperty.Register(
        nameof(HeaderContainerStyle), typeof(Style), typeof(FlatHistoryListBox), new PropertyMetadata(null));

    private HistoryViewportPanel? _viewport;
    private int _physicalSelectionDepth;
    private bool _closed;
    private long _nativeResizeGeneration;
    private ClipItemViewModel? _pendingScrollRow;
    private ClipItemViewModel? _pendingFocusRow;
    private long _pendingFocusVersion;
    private bool _focusCallbackQueued;
    private bool? _pendingPageForward;
    private long _pendingPageVersion;
    private long _navigationVersion;
    private readonly PointerSelectionController _pointerInput;
    private ClipBar.App.MainWindow? _owner;
    private HashSet<ClipItemViewModel>? _thumbnailRebindRows;
    private long _thumbnailRebindPublication;

    static FlatHistoryListBox()
    {
        var factory = new FrameworkElementFactory(typeof(HistoryViewportPanel));
        ItemsPanelProperty.OverrideMetadata(typeof(FlatHistoryListBox),
            new FrameworkPropertyMetadata(new ItemsPanelTemplate(factory)));
    }

    public FlatHistoryListBox() : this(null) { }

    internal FlatHistoryListBox(PointerSelectionEnvironment? pointerEnvironment)
    {
        _pointerInput = new PointerSelectionController(this, PointerTargetFromSource, IsCurrentPointerTarget,
            CommitPointerTarget, pointerEnvironment);
        Display = new FlatHistoryDisplay(this);
        SetBinding(ItemsSourceProperty, new Binding(nameof(FlatHistoryDisplay.View))
        {
            Source = Display,
            Mode = BindingMode.OneWay,
        });
        SetCurrentValue(IsSynchronizedWithCurrentItemProperty, false);
        SetCurrentValue(SelectionModeProperty, SelectionMode.Single);
    }

    public FlatHistoryDisplay Display { get; }
    public ICollectionView? LogicalItemsSource
    {
        get => (ICollectionView?)GetValue(LogicalItemsSourceProperty);
        set => SetValue(LogicalItemsSourceProperty, value);
    }
    public ClipItemViewModel? SelectedRow
    {
        get => (ClipItemViewModel?)GetValue(SelectedRowProperty);
        // MainWindow's explicit clears/selections must keep the TwoWay binding installed.
        set
        {
            _pointerInput.NotifyInputChanged();
            SetCurrentValue(SelectedRowProperty, value);
        }
    }
    public DataTemplate? HeaderTemplate
    {
        get => (DataTemplate?)GetValue(HeaderTemplateProperty);
        set => SetValue(HeaderTemplateProperty, value);
    }
    public Style? HeaderContainerStyle
    {
        get => (Style?)GetValue(HeaderContainerStyleProperty);
        set => SetValue(HeaderContainerStyleProperty, value);
    }
    public HistoryViewportPanel? Viewport => _viewport;
    public event EventHandler<PointerSelectionCommittedEventArgs>? PointerSelectionCommitted;
    internal PointerSelectionController PointerInput => _pointerInput;
    public void CancelPointerGesture() => _pointerInput.Cancel();

    public void AttachOwner(MainWindow owner)
    {
        _owner = owner;
        Display.AttachOwner(owner);
    }

    internal bool IsDisplayClosed => _closed;
    internal sealed record LayoutObservation(long Version, string Stage, long Timestamp, double Milliseconds,
        int Cells, int ReboundCells, double BindingMilliseconds, double PropagationMilliseconds,
        double CellMeasureMilliseconds, double GeneratorMilliseconds);
    internal event Action<LayoutObservation>? LayoutObserved;
    internal bool HasLayoutObserver => LayoutObserved is not null;
    internal void ObserveLayout(string stage, long started, int cells = 0, int reboundCells = 0,
        long bindingTicks = 0, long propagationTicks = 0, long cellMeasureTicks = 0, long generatorTicks = 0)
    {
        if (LayoutObserved is not { } observer) return;
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        static double Milliseconds(long ticks) => ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        observer(new(Display.PublicationVersion, stage, now, Milliseconds(now - started), cells, reboundCells,
            Milliseconds(bindingTicks), Milliseconds(propagationTicks), Milliseconds(cellMeasureTicks), Milliseconds(generatorTicks)));
    }
    // Filter feedback precedes the IsEnabled binding update. Only input/UIA entry points
    // use this live gate; programmatic selection and layout/focus settlement remain allowed.
    internal bool IsHistoryInteractionReady => IsEnabled
        && (DataContext is not MainViewModel vm || vm.CanInteractWithHistory);
    internal bool ThumbnailUpdatesStopped { get; private set; }
    internal bool NativeResizeActive { get; private set; }

    internal void StopThumbnailUpdates()
    {
        Dispatcher.VerifyAccess();
        if (ThumbnailUpdatesStopped) return;
        ThumbnailUpdatesStopped = true;
        NativeResizeActive = false;
        _nativeResizeGeneration++;
        var retained = _thumbnailRebindRows;
        _thumbnailRebindRows = null;
        // Snapshot before callbacks can publish/rebind slots. Visit each old row once so
        // a retained duplicate cannot cancel a subscription created by its own notification.
        var rows = new List<ClipItemViewModel>();
        var seen = new HashSet<ClipItemViewModel>(ReferenceEqualityComparer.Instance);
        for (var index = 0; index < Display.Slots.Count; index++)
            if (ItemContainerGenerator.ContainerFromIndex(index) is FlatHistoryListBoxItem cell
                && ReferenceEquals(cell.OwnerList, this) && cell.Content is ClipItemViewModel row
                && seen.Add(row))
                rows.Add(row);
        if (retained is not null)
            foreach (var row in retained)
                if (seen.Add(row)) rows.Add(row);
        ExceptionDispatchInfo? failure = null;
        foreach (var row in rows)
        {
            try { row.SuspendVisibleThumbnail(); }
            catch (Exception exception) { failure ??= ExceptionDispatchInfo.Capture(exception); }
        }
        failure?.Throw();
    }

    internal void BeginNativeResize()
    {
        Dispatcher.VerifyAccess();
        if (_closed || ThumbnailUpdatesStopped) return;
        _nativeResizeGeneration++;
        NativeResizeActive = true;
    }

    internal void EndNativeResize()
    {
        Dispatcher.VerifyAccess();
        if (_closed || ThumbnailUpdatesStopped || !NativeResizeActive) return;
        var generation = _nativeResizeGeneration;
        // WM_SIZE may still have layout queued. Keep the displayed-image scope active until
        // that layout and the owner's queued work-area refit have applied the final geometry.
        _ = Dispatcher.BeginInvoke(new Action(() => FlushNativeResize(generation)), DispatcherPriority.ApplicationIdle);
    }

    private void FlushNativeResize(long generation)
    {
        if (_closed || ThumbnailUpdatesStopped || !NativeResizeActive || generation != _nativeResizeGeneration) return;
        NativeResizeActive = false;
        if (Display.IsPublishing || _viewport is null) return;
        var publication = Display.PublicationVersion;
        for (var index = 0; index < Display.ActiveSlotCount && index < Display.Slots.Count; index++)
        {
            // A thumbnail observer can synchronously publish, close, or start another scope.
            if (_closed || ThumbnailUpdatesStopped || NativeResizeActive || Display.IsPublishing
                || Display.PublicationVersion != publication) return;
            var slot = Display.Slots[index];
            if (slot.Row is not { Kind: ClipKind.Image } row
                || ItemContainerGenerator.ContainerFromIndex(index) is not FlatHistoryListBoxItem cell
                || !ReferenceEquals(cell.OwnerList, this) || !ReferenceEquals(cell.Slot, slot)
                || !ReferenceEquals(cell.Content, row) || !ReferenceEquals(cell.DataContext, row)
                || cell.Visibility != Visibility.Visible || !Display.ContainsRow(row)) continue;
            // Use actual viewport intersection, not IsVisible: hidden synthetic HWNDs and a
            // closing native source must not need activation or a newly created HWND here.
            var visible = _viewport.VisibleRectangle(cell);
            if (!visible.IsEmpty && visible.Width > 0 && visible.Height > 0) cell.RefreshVisibleThumbnail();
        }
    }

    internal void BeginThumbnailRebind()
    {
        if (_closed || ThumbnailUpdatesStopped || !Display.IsCurrentProjection) return;
        HashSet<ClipItemViewModel>? rows = null;
        for (var index = 0; index < Display.Slots.Count; index++)
            if (Display.Slots[index].Row is { Kind: ClipKind.Image } row
                && ItemContainerGenerator.ContainerFromIndex(index) is FlatHistoryListBoxItem cell
                && cell.ThumbnailAttachmentActive && ReferenceEquals(cell.OwnerList, this)
                && ReferenceEquals(cell.Slot, Display.Slots[index])
                && ReferenceEquals(cell.Content, row) && ReferenceEquals(cell.DataContext, row)
                && cell.Visibility == Visibility.Visible && Display.ContainsRow(row))
            {
                rows ??= new HashSet<ClipItemViewModel>(ReferenceEqualityComparer.Instance);
                rows.Add(row);
            }
        // Only pre-existing physical consumers survive a synchronous slot permutation. Scratch
        // discoveries never enlarge this set, and it is settled before the viewport update ends.
        _thumbnailRebindRows = rows;
        _thumbnailRebindPublication = Display.PublicationVersion;
    }

    internal void EndThumbnailRebind()
    {
        var rows = _thumbnailRebindRows;
        _thumbnailRebindRows = null;
        if (rows is not null) ReleaseUnrepresentedThumbnails(rows);
    }

    private void ReleaseUnrepresentedThumbnails(HashSet<ClipItemViewModel> rows)
    {
        ExceptionDispatchInfo? failure = null;
        foreach (var row in rows)
        {
            try { SuspendThumbnailIfUnrepresented(row, null); }
            catch (Exception exception) { failure ??= ExceptionDispatchInfo.Capture(exception); }
        }
        failure?.Throw();
    }

    internal void SuspendThumbnailIfUnrepresented(ClipItemViewModel row, FlatHistoryListBoxItem? departing)
    {
        // Tail measurement can bind the same row to a scratch and an active cell. Its lease
        // belongs to the row, so one departing cell must not cancel the other consumer.
        if (!_closed && !ThumbnailUpdatesStopped)
        {
            if (_thumbnailRebindRows?.Contains(row) == true
                && _thumbnailRebindPublication == Display.PublicationVersion && Display.ContainsRow(row)) return;
            if (row.HistorySlotCount != 0 && HasOtherThumbnailConsumer(row, departing)) return;
        }
        row.SuspendVisibleThumbnail();
    }

    private bool HasOtherThumbnailConsumer(ClipItemViewModel row, FlatHistoryListBoxItem? departing)
    {
        for (var index = 0; index < Display.Slots.Count; index++)
            if (ReferenceEquals(Display.Slots[index].Row, row)
                && ItemContainerGenerator.ContainerFromIndex(index) is FlatHistoryListBoxItem cell
                && !ReferenceEquals(cell, departing) && cell.ThumbnailAttachmentActive
                && ReferenceEquals(cell.OwnerList, this) && ReferenceEquals(cell.Slot, Display.Slots[index])
                && ReferenceEquals(cell.Content, row) && ReferenceEquals(cell.DataContext, row)
                && cell.Visibility == Visibility.Visible)
                return true;
        return false;
    }

    public ListBoxItem? ContainerFromRow(ClipItemViewModel row)
    {
        if (_closed || Display.IsPublishing || !Display.ContainsRow(row)) return null;
        for (var index = 0; index < Display.ActiveSlotCount && index < Display.Slots.Count; index++)
        {
            if (!ReferenceEquals(Display.Slots[index].Row, row)) continue;
            if (ItemContainerGenerator.ContainerFromIndex(index) is FlatHistoryListBoxItem cell
                && ReferenceEquals(cell.Content, row) && ReferenceEquals(cell.DataContext, row)) return cell;
        }
        return null;
    }

    internal ListBoxItem? ContainerFromHeader(HistoryDisplayGroup group)
    {
        if (_closed || Display.IsPublishing || !Display.ContainsHeader(group)) return null;
        for (var index = 0; index < Display.ActiveSlotCount && index < Display.Slots.Count; index++)
            if (ReferenceEquals(Display.Slots[index].Header, group)
                && ItemContainerGenerator.ContainerFromIndex(index) is ListBoxItem cell
                && ReferenceEquals(cell.Content, group) && ReferenceEquals(cell.DataContext, group)) return cell;
        return null;
    }

    public void ScrollRowIntoView(ClipItemViewModel row)
    {
        Dispatcher.VerifyAccess();
        if (_closed || !Display.ContainsRow(row)) return;
        var index = Display.NodeIndexOfRow(row);
        if (_viewport is null)
        {
            _pendingScrollRow = row;
            InvalidateMeasure();
        }
        else _viewport.BringNodeIntoView(index);
    }

    public void SelectFirstRow()
    {
        Dispatcher.VerifyAccess();
        if (_closed || Display.IsPublishing || Display.FullRows.Count == 0) return;
        NavigateToRow(Display.FullRows[0], acceptPartiallyVisible: false, requireFocusWithin: true);
    }

    private static void OnLogicalItemsSourceChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
        => ((FlatHistoryListBox)element).Display.OnLogicalItemsSourceChanged((ICollectionView?)e.NewValue);

    private static void OnSelectedRowChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        var host = (FlatHistoryListBox)element;
        // Keyboard/UIA/VM changes are authoritative; a pending mouse press cannot undo them.
        host._pointerInput.NotifyInputChanged();
        // Target updates from the logical VM are allowed while publishing. They are not
        // physical-slot writeback, and production owns the saved-ID selection restoration.
        if (!host.Display.IsPublishing) host.SynchronizePhysicalSelection();
        if (UIElementAutomationPeer.FromElement(host) is FlatHistoryListBoxAutomationPeer peer)
            peer.OnSemanticSelectionChanged(e.OldValue as ClipItemViewModel, e.NewValue as ClipItemViewModel);
    }

    protected override DependencyObject GetContainerForItemOverride() => new FlatHistoryListBoxItem();
    protected override bool IsItemItsOwnContainerOverride(object item) => false;

    protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
    {
        base.PrepareContainerForItemOverride(element, item);
        if (element is not FlatHistoryListBoxItem cell || item is not RowSlot slot)
            throw new InvalidOperationException("Only the stable physical RowSlot view can be bound to this host.");
        cell.Attach(this, slot);
    }

    protected override void ClearContainerForItemOverride(DependencyObject element, object item)
    {
        if (element is FlatHistoryListBoxItem cell) cell.Detach();
        base.ClearContainerForItemOverride(element, item);
    }

    protected override void OnSelectionChanged(SelectionChangedEventArgs e)
    {
        if (_pointerInput.IsActive && _physicalSelectionDepth == 0)
        {
            // Defensive against native cross-row drag-selection and stale physical-slot writes.
            // The press paints only PointerSelectionVisual; semantic selection is unchanged.
            SynchronizePhysicalSelection();
            return;
        }
        if (!_closed && _physicalSelectionDepth == 0 && !Display.IsPublishing)
        {
            var slot = base.SelectedItem as RowSlot;
            var row = slot?.Row;
            if (slot is not null && row is not null && Display.ContainsRow(row)
                && slot.PhysicalIndex < Display.ActiveSlotCount)
            {
                SelectedRow = row;
            }
            else
            {
                // A native deselection of the currently selected row is a semantic clear.
                // Internal virtualization/rebind clears are guarded by _physicalSelectionDepth;
                // a header, padding, or reused position still leaves an offscreen row selected.
                var removedCurrentRow = SelectedRow is { } selected
                    && e.AddedItems.Count == 0
                    && e.RemovedItems.OfType<RowSlot>().Any(slot => ReferenceEquals(slot.Row, selected));
                if (removedCurrentRow) SelectedRow = null;
                else SynchronizePhysicalSelection();
            }
        }
        base.OnSelectionChanged(e);
    }

    private void SynchronizePhysicalSelection()
    {
        if (_closed) return;
        RowSlot? selectedSlot = null;
        if (SelectedRow is { } row && Display.ContainsRow(row))
        {
            for (var index = 0; index < Display.ActiveSlotCount && index < Display.Slots.Count; index++)
                if (ReferenceEquals(Display.Slots[index].Row, row))
                {
                    selectedSlot = Display.Slots[index];
                    break;
                }
        }
        if (ReferenceEquals(base.SelectedItem, selectedSlot)) return;
        _physicalSelectionDepth++;
        try { SetCurrentValue(SelectedItemProperty, selectedSlot); }
        finally { _physicalSelectionDepth--; }
    }

    internal void BeginDisplayRebind()
    {
        _physicalSelectionDepth++;
        // Keep the semantic row, but drop physical highlighting before Content is rebound.
        // Restoring is by exact reference, never by the old selected physical index.
        if (base.SelectedItem is not null) SetCurrentValue(SelectedItemProperty, null);
    }

    internal void EndDisplayRebind()
    {
        try { SynchronizePhysicalSelection(); }
        finally { _physicalSelectionDepth--; }
    }

    internal void OnDisplayProjectionChanged(bool sourceChanged)
    {
        _pointerInput.Cancel();
        _pendingPageForward = null;
        if (_pendingFocusRow is { } focus && !Display.ContainsRow(focus)) _pendingFocusRow = null;
        if (_pendingScrollRow is { } scroll && !Display.ContainsRow(scroll)) _pendingScrollRow = null;
        _viewport?.OnProjectionChanged(sourceChanged);
        InvalidateMeasure();
    }

    internal void OnDisplayBindingCompleted()
    {
        if (_closed) return;
        if (UIElementAutomationPeer.FromElement(this) is FlatHistoryListBoxAutomationPeer peer)
            peer.OnProjectionOrViewportChanged();
        if (_pendingFocusRow is not null) QueueFocusAttempt();
    }

    internal void OnDisplayDisposed()
    {
        if (_closed) return;
        ExceptionDispatchInfo? failure = null;
        try { _viewport?.DumpDiagnosticLayoutTrace(); }
        catch (Exception exception) { failure = ExceptionDispatchInfo.Capture(exception); }
        _closed = true;
        try { StopThumbnailUpdates(); }
        catch (Exception exception) { failure ??= ExceptionDispatchInfo.Capture(exception); }
        try { _pointerInput.Dispose(); }
        catch (Exception exception) { failure ??= ExceptionDispatchInfo.Capture(exception); }
        // A hidden Window may close without Unloaded. Cancel image work without changing
        // generator items, bindings or templates on the destroyed presentation source.
        _pendingScrollRow = _pendingFocusRow = null;
        _pendingPageForward = null;
        try
        {
            if (UIElementAutomationPeer.FromElement(this) is FlatHistoryListBoxAutomationPeer peer) peer.Dispose();
        }
        catch (Exception exception) { failure ??= ExceptionDispatchInfo.Capture(exception); }
        failure?.Throw();
    }

    internal void AttachViewport(HistoryViewportPanel panel)
    {
        _pendingPageForward = null;
        _viewport = panel;
        if (_pendingScrollRow is { } row)
        {
            _pendingScrollRow = null;
            if (Display.ContainsRow(row)) panel.BringNodeIntoView(Display.NodeIndexOfRow(row));
        }
    }

    internal bool IsPageSelectionPending(HistoryViewportPanel panel)
        => ReferenceEquals(_viewport, panel) && _pendingPageForward.HasValue
            && _pendingPageVersion == Display.PublicationVersion;

    internal void CancelPageSelection(HistoryViewportPanel panel)
    {
        if (ReferenceEquals(_viewport, panel)) _pendingPageForward = null;
    }

    internal void OnViewportArranged()
    {
        if (_pendingPageForward is { } forward)
        {
            if (_pendingPageVersion != Display.PublicationVersion) _pendingPageForward = null;
            else if (!Display.IsPublishing)
            {
                // Choose the edge of the actual newly arranged page, not the old slot count.
                // Clear before callbacks: selection observers may synchronously publish anew.
                _pendingPageForward = null;
                if (_viewport?.PageEdgeRow(forward) is { } row) FocusRow(row, acceptPartiallyVisible: true);
            }
        }
        if (_pendingFocusRow is not null) QueueFocusAttempt();
    }

    internal void CancelPendingKeyboardNavigation()
    {
        _navigationVersion++;
        _pendingFocusRow = null;
        _pendingPageForward = null;
    }

    internal void ReturnFocusBeforeIdentityChange(FlatHistoryListBoxItem cell)
    {
        if (ReferenceEquals(cell, _pointerInput.PressedElement)) _pointerInput.Cancel();
        if (!_closed && _owner?.IsHistoryFocusSuppressed != true && cell.IsKeyboardFocusWithin) Focus();
    }

    internal void FocusRow(ClipItemViewModel row, bool acceptPartiallyVisible = false)
        => NavigateToRow(row, acceptPartiallyVisible);

    private void NavigateToRow(ClipItemViewModel row, bool acceptPartiallyVisible, bool requireFocusWithin = false,
        Key boundary = Key.None)
    {
        if (_closed || Display.IsPublishing || !Display.ContainsRow(row)) return;
        CancelPendingKeyboardNavigation();
        var navigation = _navigationVersion;
        var publication = Display.PublicationVersion;
        SelectedRow = row;
        if (!IsCurrent()) return;
        if (_viewport is { } viewport)
        {
            if (boundary == Key.Home) viewport.SetVerticalOffset(0);
            else if (boundary == Key.End) viewport.SetVerticalOffset(double.PositiveInfinity);
            else viewport.BringNodeIntoView(Display.NodeIndexOfRow(row), acceptPartiallyVisible);
        }
        else ScrollRowIntoView(row);
        if ((!requireFocusWithin || IsKeyboardFocusWithin) && IsCurrent()) RequestFocusRow(row);

        bool IsCurrent() => !_closed && navigation == _navigationVersion && publication == Display.PublicationVersion
            && !Display.IsPublishing && ReferenceEquals(SelectedRow, row) && Display.ContainsRow(row);
    }

    private void RequestFocusRow(ClipItemViewModel row)
    {
        _pendingFocusRow = row;
        _pendingFocusVersion = Display.PublicationVersion;
        QueueFocusAttempt();
    }

    private void QueueFocusAttempt()
    {
        if (_closed || _focusCallbackQueued || _pendingFocusRow is null) return;
        if (_owner?.IsHistoryFocusSuppressed == true)
        {
            _pendingFocusRow = null;
            return;
        }

        _focusCallbackQueued = true;
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            _focusCallbackQueued = false;
            if (_closed || _pendingFocusRow is not { } row) return;
            if (_owner?.IsHistoryFocusSuppressed == true)
            {
                _pendingFocusRow = null;
                return;
            }
            if (_pendingFocusVersion != Display.PublicationVersion || !Display.ContainsRow(row))
            {
                _pendingFocusRow = null;
                return;
            }
            if (Display.IsPublishing) return;
            if (ContainerFromRow(row) is { } cell && cell.IsVisible)
            {
                _pendingFocusRow = null;
                cell.Focus();
            }
        }), DispatcherPriority.Loaded);
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        if (ReferenceEquals(e.NewFocus, this) && !Display.IsPublishing && SelectedRow is { } row
            && Display.ContainsRow(row)) RequestFocusRow(row);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        _pointerInput.Cancel();
        if (!IsHistoryInteractionReady) { e.Handled = true; return; }
        if (_closed || Display.IsPublishing) { base.OnPreviewKeyDown(e); return; }
        var rows = Display.FullRows;
        if (rows.Count == 0) { base.OnPreviewKeyDown(e); return; }
        var current = CellFromInput(e.OriginalSource)?.Slot?.Row ?? SelectedRow;
        var selected = current is not null ? Display.RowIndexOf(current) : -1;
        if (e.Key is Key.PageDown or Key.PageUp && _viewport is { } viewport)
        {
            var forward = e.Key == Key.PageDown;
            var edge = viewport.PageEdgeRow(forward);
            if (edge is not null && !ReferenceEquals(current, edge)) FocusRow(edge, acceptPartiallyVisible: true);
            else
            {
                CancelPendingKeyboardNavigation();
                var navigation = _navigationVersion;
                _pendingPageForward = forward;
                _pendingPageVersion = Display.PublicationVersion;
                viewport.ScrollPage(forward, keyboard: true);
                if (viewport.IsMeasureValid && navigation == _navigationVersion && _pendingPageForward.HasValue)
                {
                    _pendingPageForward = null;
                    if (edge is not null) FocusRow(edge, acceptPartiallyVisible: true);
                }
            }
            e.Handled = true;
            return;
        }
        ClipItemViewModel? target = e.Key switch
        {
            Key.Down => rows[Math.Min(rows.Count - 1, selected + 1)],
            Key.Up => rows[Math.Max(0, selected - 1)],
            Key.Home => rows[0],
            Key.End => rows[^1],
            _ => null,
        };
        if (target is not null && Display.ContainsRow(target))
        {
            NavigateToRow(target, acceptPartiallyVisible: e.Key is Key.Up or Key.Down, boundary: e.Key);
            e.Handled = true;
            return;
        }
        // Tab/Enter/action keys retain the original row action disclosure/routing rules.
        base.OnPreviewKeyDown(e);
    }

    private FlatHistoryListBoxItem? CellFromInput(object? source)
    {
        for (var node = source as DependencyObject; node is not null; node = ElementTree.ParentOf(node))
        {
            if (ReferenceEquals(node, this)) break;
            if (node is FlatHistoryListBoxItem cell && ReferenceEquals(cell.OwnerList, this)) return cell;
        }
        return null;
    }

    private static PointerRowIdentity IdentityOf(ClipItemViewModel row, long revision)
        => new(row.Id, row.Model.Hash, row.Model.UpdatedAt, row.Model.IsPinned, row.Model.CollectionId, revision);

    internal PointerSelectionTarget? PointerTargetFromSource(object? source)
    {
        var cell = CellFromInput(source);
        if (cell?.Slot is not { Row: { } row } slot) return null;
        return new PointerSelectionTarget(cell, row, IdentityOf(row, Display.PublicationVersion),
            slot.BindingVersion, Display.PublicationVersion);
    }

    internal bool IsCurrentPointerTarget(PointerSelectionTarget target)
        => IsHistoryInteractionReady && !_closed && !Display.IsPublishing && target.Row is ClipItemViewModel row
            && target.Element is FlatHistoryListBoxItem { Slot: { } slot } cell
            && ReferenceEquals(cell.OwnerList, this) && ReferenceEquals(slot.Row, row)
            && ReferenceEquals(cell.Content, row) && ReferenceEquals(cell.DataContext, row)
            && slot.BindingVersion == target.BindingVersion && target.PublicationVersion == Display.PublicationVersion
            && IdentityOf(row, Display.PublicationVersion) == target.Identity && Display.ContainsRow(row);

    private void CommitPointerTarget(PointerSelectionTarget target)
    {
        if (!IsCurrentPointerTarget(target)) return;
        var row = (ClipItemViewModel)target.Row;
        SetCurrentValue(SelectedRowProperty, row);
        if (IsCurrentPointerTarget(target) && ReferenceEquals(SelectedRow, row))
            PointerSelectionCommitted?.Invoke(this, new PointerSelectionCommittedEventArgs(row));
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        _pointerInput.PreviewMouseDown(e);
        base.OnPreviewMouseLeftButtonDown(e);
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        _pointerInput.PreviewMouseUp(e);
        base.OnPreviewMouseLeftButtonUp(e);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        if (_pointerInput.IsActive) _pointerInput.Cancel();
        base.OnLostMouseCapture(e);
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (Display is null || (e.Property != ItemTemplateProperty && e.Property != ItemContainerStyleProperty
            && e.Property != HeaderTemplateProperty && e.Property != HeaderContainerStyleProperty)) return;
        for (var index = 0; index < Display.Slots.Count; index++)
            if (ItemContainerGenerator.ContainerFromIndex(index) is FlatHistoryListBoxItem cell) cell.RefreshPresentation();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new FlatHistoryListBoxAutomationPeer(this);

    internal Rect ScreenRectangle(ListBoxItem? cell)
    {
        if (cell is null || _viewport is null) return Rect.Empty;
        var rect = _viewport.VisibleRectangle(cell);
        if (rect.IsEmpty || rect.Width <= 0 || rect.Height <= 0) return Rect.Empty;
        // PointToScreen is used only to answer UIA bounds; it does not create a HWND. Hidden
        // synthetic probes have no presentation source and receive an empty screen rectangle.
        try
        {
            var at = _viewport.PointToScreen(rect.TopLeft);
            var end = _viewport.PointToScreen(rect.BottomRight);
            return new Rect(at, end);
        }
        catch (InvalidOperationException) { return Rect.Empty; }
    }
}

public sealed class PointerSelectionCommittedEventArgs(ClipItemViewModel row) : EventArgs
{
    public ClipItemViewModel Row { get; } = row;
}

/// <summary>
/// Row-body mouse actions belong to PointerSelectionController. Keyboard and UIA still use the
/// ordinary Button OnClick path, scoped explicitly so a late bare routed Click is not an Invoke.
/// </summary>
public sealed class PointerHistoryRowButton : Button
{
    public PointerHistoryRowButton()
    {
        DataContextChanged += (_, _) => BindingVersion++;
        Unloaded += (_, _) => BindingVersion++;
    }

    internal long BindingVersion { get; private set; }
    public bool IsNonPointerInvocation { get; private set; }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e) => e.Handled = true;
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) => e.Handled = true;

    protected override void OnClick()
    {
        IsNonPointerInvocation = true;
        try { base.OnClick(); }
        finally { IsNonPointerInvocation = false; }
    }
}

/// <summary>Generated for a physical position, never stored in a separate container pool.</summary>
internal sealed class FlatHistoryListBoxItem : ListBoxItem
{
    private object? _lastContent;
    private bool? _presentedClipRole;
    public RowSlot? Slot { get; private set; }
    internal FlatHistoryListBox? OwnerList { get; private set; }
    internal bool ThumbnailAttachmentActive { get; private set; }

    internal FlatHistoryListBoxItem()
    {
        Loaded += (_, _) =>
        {
            if (OwnerList is null || Slot is null) return;
            ThumbnailAttachmentActive = true;
            RefreshVisibleThumbnail(explicitEntry: true);
        };
        Unloaded += (_, _) =>
        {
            ThumbnailAttachmentActive = false;
            if (OwnerList is not null && Content is ClipItemViewModel row) ReleaseThumbnail(row);
        };
        SizeChanged += (_, _) => RefreshVisibleThumbnail();
    }

    private void ReleaseThumbnail(ClipItemViewModel row)
    {
        if (OwnerList is { } owner) owner.SuspendThumbnailIfUnrepresented(row, this);
        else row.SuspendVisibleThumbnail();
    }

    internal void RefreshVisibleThumbnail(bool explicitEntry = false)
    {
        // Content can outlive the attachment when WPF delivers a queued callback.
        if (!ThumbnailAttachmentActive
            || OwnerList is not { IsDisplayClosed: false, ThumbnailUpdatesStopped: false } owner
            || Slot is not { Content: ClipItemViewModel { DeferThumbnailStart: false } row }
            || !ReferenceEquals(Content, row) || !ReferenceEquals(DataContext, row)) return;
        if (row.TryResumeNonImage()) return;
        var width = ActualWidth > 0 ? Math.Max(1, ActualWidth - 32) : 420;
        var height = owner.ActualHeight > 0 ? Math.Max(96, owner.ActualHeight * .75) : 480;
        row.ResumeVisibleThumbnail(width, height, VisualTreeHelper.GetDpi(this), explicitEntry,
            deferUpdate: owner.NativeResizeActive);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        RefreshVisibleThumbnail();
    }

    internal void Attach(FlatHistoryListBox owner, RowSlot slot)
    {
        Detach();
        OwnerList = owner;
        Slot = slot;
        ThumbnailAttachmentActive = true;
        slot.PropertyChanged += OnSlotChanged;
        RefreshPresentation();
    }

    private void OnSlotChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RowSlot.Content)) RefreshPresentation(slotChanged: true);
    }

    internal void RefreshPresentation(bool slotChanged = false)
    {
        if (OwnerList is not { } owner || Slot is not { } slot) return;
        var content = slot.Content;
        var sameRole = slotChanged && _lastContent is not null && content is not null && _presentedClipRole == slot.IsClip;
        if (!ReferenceEquals(_lastContent, content))
        {
            if (_lastContent is ClipItemViewModel old)
            {
                old.IsPointerOver = false;
                owner.SuspendThumbnailIfUnrepresented(old, this);
            }
            owner.ReturnFocusBeforeIdentityChange(this);
        }
        _lastContent = content;

        // Padding releases its model below, but keeps this cell's existing template. Type
        // switches can otherwise destroy/rebuild several complete card trees every time a
        // shorter list leaves padding. No extra controls or cross-source visual pool are kept.
        // A real clip/header role change still tears down typed commands before rebinding.
        var changesRole = !slot.IsPadding && _presentedClipRole != slot.IsClip;
        if (changesRole || _presentedClipRole is null) SetValue(TemplateProperty, null);
        if (!sameRole && !slot.IsPadding)
        {
            SetCurrentValue(StyleProperty, slot.IsClip ? owner.ItemContainerStyle : owner.HeaderContainerStyle);
            SetCurrentValue(ContentTemplateProperty, slot.IsClip ? owner.ItemTemplate : owner.HeaderTemplate);
            _presentedClipRole = slot.IsClip;
        }
        SetCurrentValue(ContentProperty, content);
        SetCurrentValue(DataContextProperty, content);
        if (!sameRole)
        {
            SetCurrentValue(VisibilityProperty, slot.IsPadding ? Visibility.Collapsed : Visibility.Visible);
            SetCurrentValue(IsHitTestVisibleProperty, !slot.IsPadding);
            SetCurrentValue(FocusableProperty, slot.IsClip);
            SetCurrentValue(IsTabStopProperty, slot.IsClip);
            SetCurrentValue(CursorProperty, slot.IsClip ? Cursors.Hand : Cursors.Arrow);
            if (changesRole) ClearValue(TemplateProperty);
        }
        RefreshVisibleThumbnail(explicitEntry: true);
        if (UIElementAutomationPeer.FromElement(this) is FlatHistoryRowVisualAutomationPeer peer)
            peer.RefreshSemanticOwner();
    }

    internal void Detach()
    {
        ThumbnailAttachmentActive = false;
        OwnerList?.ReturnFocusBeforeIdentityChange(this);
        if (Slot is { } slot) slot.PropertyChanged -= OnSlotChanged;
        if (_lastContent is ClipItemViewModel row)
        {
            row.IsPointerOver = false;
            ReleaseThumbnail(row);
        }
        if (UIElementAutomationPeer.FromElement(this) is FlatHistoryRowVisualAutomationPeer peer) peer.Detach();
        Slot = null;
        OwnerList = null;
        _lastContent = null;
        _presentedClipRole = null;
        BindingOperations.ClearBinding(this, ContentProperty);
        BindingOperations.ClearBinding(this, DataContextProperty);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (Slot?.IsClip != true) { e.Handled = true; return; }
        base.OnMouseLeftButtonDown(e);
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        if (Slot?.IsClip != true) { e.Handled = true; return; }
        base.OnMouseRightButtonDown(e);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new FlatHistoryRowVisualAutomationPeer(this);
}
