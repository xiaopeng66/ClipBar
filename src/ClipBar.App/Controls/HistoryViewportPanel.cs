using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using ClipBar.App.Services;
using ClipBar.App.ViewModels;

namespace ClipBar.App.Controls;

/// <summary>
/// Item-unit IScrollInfo over every logical header/clip, with a small stable physical slot
/// view behind WPF's supported generator. Offscreen rows have no item controls. A spare
/// physical cell is used only for bounded backward end measurement, then becomes padding.
/// Normal layout never calls UpdateLayout or measures the full history.
/// </summary>
public sealed class HistoryViewportPanel : VirtualizingPanel, IScrollInfo
{
    // The equivalent header template has 10+3 DIP vertical margins. Clip cards are taller.
    // This conservative lower bound sizes capacity from the viewport, NEVER from data length.
    private const double MinimumCellHeight = 13;
    private const double Epsilon = 0.01;
    private FlatHistoryListBox? _owner;
    private ScrollViewer? _scrollOwner;
    private double _pixelWidth;
    private double _pixelHeight;
    private double _extent;
    private double _viewport;
    private double _offset;
    private double _requestedOffset;
    private double? _measuredOffset;
    private double _topClip;
    private double[] _heights = Array.Empty<double>();
    private int _first;
    private int _activeCount;
    private bool _endRequested;
    private bool _pageUpRequested;
    private int? _bringBottomNode;
    private (int Node, bool AllowPartial)? _keepVisible;
    private bool _atEnd;
    private bool _measuring;
    private bool _measureRetryQueued;
    private long _membershipVersion;
    private long _generatedVersion = -1;
    // Isolated diagnostic only; runs with this flag are never used for acceptance timing.
    private readonly List<string>? _layoutTrace = Environment.GetEnvironmentVariable("CLIPBAR_VIEWPORT_LAYOUT_DIAGNOSTIC") == "1" ? [] : null;
    private int _measurePass;
    private bool _observeLayout;
    private int _observedCells;
    private int _observedRebinds;
    private long _bindingTicks;
    private long _propagationTicks;
    private long _cellMeasureTicks;
    private long _generatorTicks;

    internal void DumpDiagnosticLayoutTrace()
    {
        if (_layoutTrace is null) return;
        foreach (var entry in _layoutTrace) Console.WriteLine("VIEWPORT-DIAG " + entry);
    }

    public HistoryViewportPanel() => ClipToBounds = true;

    public bool CanVerticallyScroll { get; set; } = true;
    public bool CanHorizontallyScroll { get => false; set { } }
    public double ExtentWidth => _pixelWidth;
    public double ExtentHeight => _owner?.Display.SemanticNodeCount ?? _extent;
    public double ViewportWidth => _pixelWidth;
    public double ViewportHeight => Math.Min(_viewport, ExtentHeight);
    public double HorizontalOffset => 0;
    public double VerticalOffset => _offset;
    public double PixelViewportHeight => _pixelHeight;
    public int FirstVisibleNode => _first;
    public int ActiveCellCount => _activeCount;
    public bool IsEndAligned => _atEnd;
    public ScrollViewer? ScrollOwner
    {
        get => _scrollOwner;
        set
        {
            if (ReferenceEquals(_scrollOwner, value)) return;
            _scrollOwner = value;
            _scrollOwner?.InvalidateScrollInfo();
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var owner = ItemsControl.GetItemsOwner(this) as FlatHistoryListBox;
        if (owner is null || owner.Display.IsDisposed) return new Size();
        if (!ReferenceEquals(_owner, owner))
        {
            _membershipVersion++;
            _owner = owner;
            owner.AttachViewport(this);
        }
        if (_measuring) return new Size(_pixelWidth, _pixelHeight);
        _measuring = true;
        _measuredOffset = null;
        _observeLayout = owner.HasLayoutObserver;
        var started = _observeLayout ? Stopwatch.GetTimestamp() : 0;
        _observedCells = _observedRebinds = 0;
        _bindingTicks = _propagationTicks = _cellMeasureTicks = _generatorTicks = 0;
        try
        {
            _pixelWidth = FiniteDimension(availableSize.Width, owner.ActualWidth, _pixelWidth);
            _pixelHeight = FiniteDimension(availableSize.Height, owner.ActualHeight, _pixelHeight);
            if (_pixelHeight <= 0 || _pixelWidth <= 0)
            {
                UpdateScrollInfo(owner.Display.SemanticNodeCount, 0, 0);
                return new Size(_pixelWidth, _pixelHeight);
            }
            var capacity = checked((int)Math.Ceiling(_pixelHeight / MinimumCellHeight) + 2);
            _measurePass++;
            if (_layoutTrace is { Count: < 2500 } trace)
                trace.Add($"measure={_measurePass} start v={owner.Display.PublicationVersion} width={_pixelWidth:F1} height={_pixelHeight:F1} offset={_requestedOffset:F3}");
            using var update = owner.Display.BeginViewportUpdate();
            if (!owner.Display.EnsureCapacity(capacity, update)) return AbortMeasure();
            if (_heights.Length != capacity) _heights = new double[capacity];
            var generatorStarted = _observeLayout ? Stopwatch.GetTimestamp() : 0;
            if (!GeneratePhysicalContainers(capacity, update)) return AbortMeasure();
            if (_observeLayout) _generatorTicks += Stopwatch.GetTimestamp() - generatorStarted;

            var count = owner.Display.SemanticNodeCount;
            if (count == 0)
            {
                if (!owner.Display.ClearPadding(0, update)) return AbortMeasure();
                _first = _activeCount = 0;
                _topClip = _requestedOffset = 0;
                _endRequested = _atEnd = false;
                if (!owner.Display.RecordViewport(0, 0, update)) return AbortMeasure();
                UpdateScrollInfo(0, 0, 0);
                return new Size(_pixelWidth, _pixelHeight);
            }

            var requested = Math.Clamp(_requestedOffset, 0, Math.Max(0, count - double.Epsilon));
            var first = Math.Min(count - 1, (int)Math.Floor(requested));
            var fraction = requested - first;
            if (_pageUpRequested)
            {
                if (!MeasurePreviousPage(capacity, update, out first, out fraction)) return AbortMeasure();
                _pageUpRequested = false;
            }
            int active;
            double topClip;
            double total;
            if (_bringBottomNode is { } bottom && bottom >= 0 && bottom < count)
            {
                if (!MeasureEndWindow(capacity, update, out first, out active, out total, out topClip, bottom + 1))
                    return AbortMeasure();
                _bringBottomNode = null;
            }
            else if (_endRequested)
            {
                if (!MeasureEndWindow(capacity, update, out first, out active, out total, out topClip))
                    return AbortMeasure();
            }
            else
            {
                if (!MeasureForward(first, fraction, capacity, update, out active, out total, out topClip))
                    return AbortMeasure();
                if (_keepVisible is { } target && target.Node < count &&
                    (target.Node >= first + active || (!target.AllowPartial && target.Node == first + active - 1
                        && total - topClip > _pixelHeight + Epsilon)))
                {
                    if (!MeasureEndWindow(capacity, update, out first, out active, out total, out topClip, target.Node + 1))
                        return AbortMeasure();
                }
                // Near the tail, a shrink, End, or viewport growth must reveal preceding real
                // nodes rather than inventing physical padding below the last history row.
                if (first > 0 && first + active == count && total - topClip < _pixelHeight - Epsilon)
                {
                    if (total >= _pixelHeight)
                        topClip = total - _pixelHeight;
                    else if (!MeasureEndWindow(capacity, update, out first, out active, out total, out topClip))
                        return AbortMeasure();
                }
            }
            if (!owner.Display.ClearPadding(active, update)) return AbortMeasure();

            _first = first;
            _activeCount = active;
            _topClip = topClip;
            var offset = first + (active == 0 ? 0 : topClip / _heights[0]);
            var viewport = VisibleItemUnits(active, topClip);
            if (first == 0 && active == count && total <= _pixelHeight + Epsilon)
            {
                offset = 0;
                viewport = count;
                _topClip = 0;
            }
            _requestedOffset = offset;
            _endRequested = false;
            _atEnd = first + active == count && total - _topClip <= _pixelHeight + Epsilon;
            if (!owner.Display.RecordViewport(first, active, update)) return AbortMeasure();
            _measuredOffset = offset;
            _keepVisible = null;
            UpdateScrollInfo(count, viewport, offset);
            return new Size(_pixelWidth, _pixelHeight);
        }
        finally
        {
            _measuring = false;
            if (_observeLayout)
                owner.ObserveLayout("Measure", started, _observedCells, _observedRebinds,
                    _bindingTicks, _propagationTicks, _cellMeasureTicks, _generatorTicks);
        }
    }

    private bool GeneratePhysicalContainers(int capacity, FlatHistoryDisplay.ViewportUpdate update)
    {
        // The first InternalChildren access connects an items-host panel to its WPF generator.
        var children = InternalChildren;
        var generator = ItemContainerGenerator
            ?? throw new InvalidOperationException("The history panel is not connected to its WPF generator.");
        if (!update.IsCurrent) return false;
        var version = _membershipVersion;
        if (_generatedVersion == version && children.Count == capacity && _owner is { } owner && owner.Display.Slots.Count == capacity
            && ReferenceEquals(generator, owner.ItemContainerGenerator)
            && owner.ItemContainerGenerator.Status == GeneratorStatus.ContainersGenerated
            && HasMatchingContainers(owner, children)) return true;
        _generatedVersion = -1;
        using (generator.StartAt(new GeneratorPosition(-1, 0), GeneratorDirection.Forward, true))
        {
            for (var index = 0; index < capacity; index++)
            {
                if (version != _membershipVersion || !update.IsCurrent) return false;
                var child = generator.GenerateNext(out var newlyRealized) as UIElement
                    ?? throw new InvalidOperationException("WPF did not generate a history slot container.");
                if (index >= children.Count) AddInternalChild(child);
                else if (!ReferenceEquals(children[index], child)) InsertInternalChild(index, child);
                if (newlyRealized) generator.PrepareItemContainer(child);
            }
        }
        // Slot collection membership can only change at its tail; the generator owns all
        // creation/unlinking. There is no cross-source container cache or visual-tree pool.
        if (version != _membershipVersion || !update.IsCurrent) return false;
        if (children.Count > capacity)
            RemoveInternalChildRange(capacity, children.Count - capacity);
        if (version != _membershipVersion || children.Count != capacity || !update.IsCurrent) return false;
        _generatedVersion = version;
        return true;
    }

    private static bool HasMatchingContainers(FlatHistoryListBox owner, UIElementCollection children)
    {
        var slots = owner.Display.Slots;
        for (var index = 0; index < children.Count; index++)
        {
            if (children[index] is not FlatHistoryListBoxItem cell || !ReferenceEquals(cell.OwnerList, owner)
                || !ReferenceEquals(cell.Slot, slots[index])) return false;
        }
        return true;
    }

    private bool MeasureForward(int first, double fraction, int capacity,
        FlatHistoryDisplay.ViewportUpdate update, out int active, out double total, out double topClip)
    {
        active = 0;
        total = topClip = 0;
        var display = _owner!.Display;
        for (var index = first; index < display.SemanticNodeCount && active < capacity - 1; index++)
        {
            if (!MeasureCell(active, index, update, out var height)) return false;
            _heights[active] = height;
            if (active == 0) topClip = Math.Clamp(fraction, 0, 1) * height;
            total += height;
            active++;
            if (total - topClip >= _pixelHeight - Epsilon) break;
        }
        return update.IsCurrent;
    }

    private bool MeasurePreviousPage(int capacity, FlatHistoryDisplay.ViewportUpdate update, out int first, out double fraction)
    {
        first = _first;
        fraction = 0;
        if (_topClip >= _pixelHeight)
        {
            fraction = Math.Clamp((_topClip - _pixelHeight) / _heights[0], 0, 1);
            return update.IsCurrent;
        }
        var distance = _pixelHeight - _topClip;
        var total = 0d;
        var leadingHeight = MinimumCellHeight;
        var measured = 0;
        // The previous page can contain different-height headers/cards. Convert the actual
        // pixel distance with the same bounded scratch cell used by end measurement, never
        // by subtracting the current page's (possibly different) semantic item count.
        while (first > 0 && measured < capacity - 1 && total < distance - Epsilon)
        {
            first--;
            if (!MeasureCell(capacity - 1, first, update, out leadingHeight)) return false;
            total += leadingHeight;
            measured++;
        }
        fraction = Math.Clamp(Math.Max(0, total - distance) / leadingHeight, 0, 1);
        return update.IsCurrent;
    }

    private bool MeasureEndWindow(int capacity, FlatHistoryDisplay.ViewportUpdate update,
        out int first, out int active, out double total, out double topClip, int? endExclusive = null)
    {
        var count = endExclusive ?? _owner!.Display.SemanticNodeCount;
        first = count;
        active = 0;
        total = topClip = 0;
        if (endExclusive is null && CanRemeasureCurrentEnd(count, capacity, update))
        {
            first = _first;
            active = _activeCount;
        }
        else
        {
            var scratch = capacity - 1;
            // Only enough preceding nodes to fill the viewport are measured, using one standard
            // generated cell. No thumbnail/property is touched merely to estimate the full extent.
            while (first > 0 && active < capacity - 1 && total < _pixelHeight - Epsilon)
            {
                first--;
                if (!MeasureCell(scratch, first, update, out var height)) return false;
                total += height;
                active++;
            }
        }
        // Reuse identities, never old heights: every current end cell is measured at this width.
        if (!MeasureEndCells(first, active, update, out total)) return false;
        // A template can settle to a different size between scratch and active binding (e.g.
        // image fallback). Keep the repair bounded by physical capacity even in that case.
        while (first > 0 && active < capacity - 1 && total < _pixelHeight - Epsilon)
        {
            first--;
            active++;
            if (!MeasureEndCells(first, active, update, out total)) return false;
        }
        // Drop any completely clipped leading cells; headers/padding must not masquerade as
        // selectable rows in the actual visible range.
        while (active > 1 && total - _heights[0] >= _pixelHeight - Epsilon)
        {
            first++;
            active--;
            if (!MeasureEndCells(first, active, update, out total)) return false;
        }
        topClip = Math.Max(0, total - _pixelHeight);
        return update.IsCurrent;
    }

    private bool CanRemeasureCurrentEnd(int count, int capacity, FlatHistoryDisplay.ViewportUpdate update)
    {
        if (!_atEnd || _activeCount == 0 || _activeCount >= capacity || _first < 0
            || _first + _activeCount != count || InternalChildren.Count < _activeCount) return false;
        var display = _owner!.Display;
        for (var index = 0; index < _activeCount; index++)
        {
            if (!update.IsCurrent) return false;
            var slot = display.Slots[index];
            if (!slot.Matches(display.Nodes[_first + index])
                || InternalChildren[index] is not FlatHistoryListBoxItem cell
                || !ReferenceEquals(cell.OwnerList, _owner) || !ReferenceEquals(cell.Slot, slot)
                || !ReferenceEquals(cell.Content, slot.Content) || !ReferenceEquals(cell.DataContext, slot.Content))
                return false;
        }
        return update.IsCurrent;
    }

    private bool MeasureEndCells(int first, int active, FlatHistoryDisplay.ViewportUpdate update, out double total)
    {
        total = 0;
        for (var index = 0; index < active; index++)
        {
            if (!MeasureCell(index, first + index, update, out var height)) return false;
            _heights[index] = height;
            total += height;
        }
        return update.IsCurrent;
    }

    private bool MeasureCell(int physical, int semantic, FlatHistoryDisplay.ViewportUpdate update, out double height)
    {
        if (_owner!.Display.Nodes[semantic].Row is not { HasThumbnail: true } row
            || physical != _heights.Length - 1 && InternalChildren[physical].RenderSize.Width > 0)
            return BindAndMeasureCell(physical, semantic, update, out height);
        var previous = row.DeferThumbnailStart;
        row.DeferThumbnailStart = true;
        try
        {
            if (!BindAndMeasureCell(physical, semantic, update, out height)) return false;
        }
        finally { row.DeferThumbnailStart = previous; }
        if (physical != _heights.Length - 1 && InternalChildren[physical] is FlatHistoryListBoxItem { RenderSize.Width: > 0 } cell)
            cell.RefreshVisibleThumbnail(explicitEntry: true);
        return update.IsCurrent;
    }

    private bool BindAndMeasureCell(int physical, int semantic, FlatHistoryDisplay.ViewportUpdate update, out double height)
    {
        height = 0;
        var slot = _owner!.Display.Slots[physical];
        var previousBinding = slot.BindingVersion;
        var started = _observeLayout ? Stopwatch.GetTimestamp() : 0;
        if (!_owner.Display.BindSlot(physical, semantic, update)) return false;
        if (_observeLayout) _bindingTicks += Stopwatch.GetTimestamp() - started;
        var child = InternalChildren[physical];
        started = _observeLayout ? Stopwatch.GetTimestamp() : 0;
        if (slot.BindingVersion != previousBinding)
        {
            PropagatePendingMeasure(child);
            if (_observeLayout) _observedRebinds++;
        }
        if (_observeLayout) _propagationTicks += Stopwatch.GetTimestamp() - started;
        started = _observeLayout ? Stopwatch.GetTimestamp() : 0;
        child.Measure(new Size(_pixelWidth, double.PositiveInfinity));
        if (_observeLayout)
        {
            _observedCells++;
            _cellMeasureTicks += Stopwatch.GetTimestamp() - started;
        }
        height = Math.Max(MinimumCellHeight, child.DesiredSize.Height);
        if (_layoutTrace is { Count: < 2500 } trace)
        {
            var entry = ((FlatHistoryListBoxItem)child).Slot!;
            var image = entry.Row is { ShowPreview: true } ? FindImage(child) : null;
            trace.Add($"measure={_measurePass} cell={physical} node={semantic} kind={entry.Row?.Kind.ToString() ?? "header"} "
                + $"height={height:F1} imageTarget={image?.Width:F1}x{image?.Height:F1} actual={image?.ActualWidth:F1}x{image?.ActualHeight:F1} bitmap={image?.Source is not null}");
        }
        return update.IsCurrent;
    }

    // A DataContext swap can dirty a descendant before WPF has propagated its new desired
    // size. Mark only linkage to already-dirty descendants in the just-rebound visual cell.
    private static bool PropagatePendingMeasure(UIElement element)
    {
        if (element.Visibility == Visibility.Collapsed) return false;
        var hasDirtyChild = false;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(element); index++)
            if (VisualTreeHelper.GetChild(element, index) is UIElement child)
                hasDirtyChild |= PropagatePendingMeasure(child);
        if (hasDirtyChild && element.IsMeasureValid) element.InvalidateMeasure();
        return !element.IsMeasureValid;
    }

    private static Image? FindImage(DependencyObject parent)
    {
        if (parent is Image image) return image;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            if (FindImage(VisualTreeHelper.GetChild(parent, index)) is { } found) return found;
        return null;
    }

    private double VisibleItemUnits(int active, double topClip)
    {
        var remaining = _pixelHeight;
        var units = 0d;
        for (var index = 0; index < active && remaining > Epsilon; index++)
        {
            var height = _heights[index];
            var visible = Math.Min(remaining, Math.Max(0, height - (index == 0 ? topClip : 0)));
            units += visible / height;
            remaining -= visible;
        }
        return units;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var started = _owner?.HasLayoutObserver == true ? Stopwatch.GetTimestamp() : 0;
        var y = -_topClip;
        for (var index = 0; index < InternalChildren.Count; index++)
        {
            var child = InternalChildren[index];
            if (index < _activeCount && index < _heights.Length)
            {
                var height = _heights[index];
                child.Arrange(new Rect(0, y, Math.Max(0, finalSize.Width), height));
                y += height;
            }
            else child.Arrange(new Rect(0, 0, 0, 0));
        }
        _owner?.OnViewportArranged();
        if (started != 0) _owner?.ObserveLayout("Arrange", started, _activeCount);
        return finalSize;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        _membershipVersion++;
        base.OnItemsChanged(sender, args);
        // This host changes membership only by supported individual tail Add/Remove.
        // WPF has already unlinked removed generator items before notifying the panel.
        var count = _owner?.Display.Slots.Count ?? 0;
        if (InternalChildren.Count > count)
            RemoveInternalChildRange(count, InternalChildren.Count - count);
        InvalidateMeasure();
    }

    protected override void OnClearChildren()
    {
        _membershipVersion++;
        base.OnClearChildren();
    }

    internal void OnProjectionChanged(bool sourceChanged)
    {
        _measuredOffset = null;
        _keepVisible = null;
        _pageUpRequested = false;
        _bringBottomNode = null;
        var count = _owner?.Display.SemanticNodeCount ?? 0;
        if (sourceChanged || count == 0)
        {
            _requestedOffset = _offset = 0;
            _endRequested = _atEnd = false;
        }
        else if (_atEnd)
        {
            _endRequested = true;
        }
        else
        {
            _requestedOffset = Math.Min(_requestedOffset, Math.Max(0, count - 1));
            _offset = _requestedOffset;
        }
        _extent = count;
        _scrollOwner?.InvalidateScrollInfo();
        if (_measuring) QueueMeasureRetry();
        else InvalidateMeasure();
    }

    internal void BringNodeIntoView(int semanticIndex, bool acceptPartiallyVisible = false)
    {
        if (_owner is null || semanticIndex < 0 || semanticIndex >= _owner.Display.SemanticNodeCount) return;
        _owner.CancelPageSelection(this);
        _keepVisible = null;
        _pageUpRequested = false;
        _bringBottomNode = null;
        _endRequested = false;
        var below = _measuredOffset.HasValue && semanticIndex >= _first + _activeCount;
        if (_measuredOffset is { } measured && semanticIndex >= _first && semanticIndex < _first + _activeCount)
        {
            var physical = semanticIndex - _first;
            var y = -_topClip;
            for (var index = 0; index < physical; index++) y += _heights[index];
            var height = _heights[physical];
            // Native line navigation accepts an intersecting destination without scrolling.
            // Explicit ScrollIntoView/MakeVisible still require a fully visible row.
            if ((acceptPartiallyVisible && y + height > Epsilon && y < _pixelHeight - Epsilon)
                || (y >= -Epsilon && y + height <= _pixelHeight + Epsilon))
            {
                if (!IsMeasureValid) _keepVisible = (semanticIndex, acceptPartiallyVisible);
                if (_requestedOffset != measured)
                {
                    _requestedOffset = _offset = measured;
                    _scrollOwner?.InvalidateScrollInfo();
                }
                return;
            }
            below = y >= 0 && y + height > _pixelHeight + Epsilon;
        }
        if (below)
        {
            // Reveal only the missing bottom portion, as native line navigation does.
            // A bounded backwards window ending at this row also handles an unrealized
            // next row; jumping it to the top would discard most of the current page.
            _bringBottomNode = semanticIndex;
        }
        else _requestedOffset = _offset = semanticIndex;
        _scrollOwner?.InvalidateScrollInfo();
        InvalidateMeasure();
    }

    internal ClipItemViewModel? PageEdgeRow(bool forward)
    {
        if (_owner is null || _owner.Display.IsPublishing) return null;
        ClipItemViewModel? edge = null;
        ClipItemViewModel? partial = null;
        var y = -_topClip;
        for (var physical = 0; physical < _activeCount; physical++)
        {
            var height = _heights[physical];
            if (_owner.Display.Slots[physical].Row is { } row && _owner.Display.ContainsRow(row))
            {
                if (y + height > Epsilon && y < _pixelHeight - Epsilon && (forward || partial is null)) partial = row;
                if (y >= -Epsilon && y + height <= _pixelHeight + Epsilon && (forward || edge is null)) edge = row;
            }
            y += height;
        }
        // An oversized card may be the only intersecting row. Headers never become targets.
        return edge ?? partial;
    }

    internal Rect VisibleRectangle(FrameworkElement cell)
    {
        try
        {
            var at = cell.TransformToAncestor(this).Transform(new Point());
            var rect = new Rect(at, new Size(cell.ActualWidth, cell.ActualHeight));
            rect.Intersect(new Rect(0, 0, _pixelWidth, _pixelHeight));
            return rect;
        }
        catch (InvalidOperationException) { return Rect.Empty; }
    }

    private Size AbortMeasure()
    {
        _activeCount = 0;
        QueueMeasureRetry();
        return new Size(_pixelWidth, _pixelHeight);
    }

    private void QueueMeasureRetry()
    {
        if (_measureRetryQueued || Dispatcher.HasShutdownStarted) return;
        _measureRetryQueued = true;
        Dispatcher.InvokeAsync(() =>
        {
            _measureRetryQueued = false;
            if (_owner is { IsDisplayClosed: false } owner && ReferenceEquals(owner.Viewport, this)
                && (owner.Display.IsPublishing || _generatedVersion != _membershipVersion)) InvalidateMeasure();
        }, DispatcherPriority.Render);
    }

    private static double FiniteDimension(double value, double actual, double previous)
        => double.IsFinite(value) ? Math.Max(0, value)
            : double.IsFinite(actual) && actual > 0 ? actual : Math.Max(0, previous);

    private void UpdateScrollInfo(double extent, double viewport, double offset)
    {
        viewport = Math.Clamp(viewport, 0, extent);
        offset = Math.Clamp(offset, 0, Math.Max(0, extent - viewport));
        var changed = Math.Abs(_extent - extent) > Epsilon || Math.Abs(_viewport - viewport) > Epsilon
            || Math.Abs(_offset - offset) > Epsilon;
        _extent = extent;
        _viewport = viewport;
        _offset = offset;
        if (changed) _scrollOwner?.InvalidateScrollInfo();
    }

    private bool IsSettledAtEnd(double maximum)
        => _atEnd && IsMeasureValid && !_measuring && !_pageUpRequested && _bringBottomNode is null
            && Math.Abs(_offset - maximum) <= Epsilon;

    public void SetVerticalOffset(double offset)
    {
        if (double.IsNaN(offset)) throw new ArgumentOutOfRangeException(nameof(offset));
        _owner?.CancelPageSelection(this);
        RequestOffset(offset);
    }

    private void RequestOffset(double offset)
    {
        _keepVisible = null;
        var extent = ExtentHeight;
        var maximum = Math.Max(0, extent - ViewportHeight);
        var end = double.IsPositiveInfinity(offset) || (maximum > Epsilon && offset >= maximum - Epsilon);
        if ((end || maximum == 0) && IsSettledAtEnd(maximum)) return;
        _pageUpRequested = false;
        _bringBottomNode = null;
        var requested = end ? Math.Max(0, extent - 1) : Math.Clamp(offset, 0, Math.Max(0, extent - double.Epsilon));
        if (Math.Abs(requested - _requestedOffset) <= Epsilon && end == _endRequested && (!end || _atEnd)) return;
        _requestedOffset = requested;
        _endRequested = end;
        _offset = Math.Min(requested, maximum);
        _scrollOwner?.InvalidateScrollInfo();
        InvalidateMeasure();
    }

    public void LineUp() => SetVerticalOffset(Math.Max(0, Math.Floor(_offset) - 1));
    public void LineDown() => SetVerticalOffset(Math.Floor(_offset) + 1);
    public void PageUp() => ScrollPage(forward: false, keyboard: false);
    public void PageDown() => ScrollPage(forward: true, keyboard: false);
    internal void ScrollPage(bool forward, bool keyboard)
    {
        if (!keyboard) _owner?.CancelPageSelection(this);
        if (forward)
        {
            RequestOffset(_offset + Math.Max(1, _viewport));
            return;
        }
        if (_first == 0 && _topClip == 0 && _requestedOffset == 0 && _offset == 0
            && IsMeasureValid && !_measuring && !_pageUpRequested && !_endRequested && _bringBottomNode is null) return;
        _pageUpRequested = true;
        _keepVisible = null;
        _bringBottomNode = null;
        _endRequested = false;
        InvalidateMeasure();
    }
    public void MouseWheelUp() => SetVerticalOffset(_offset - Math.Max(1, SystemParameters.WheelScrollLines));
    public void MouseWheelDown() => SetVerticalOffset(_offset + Math.Max(1, SystemParameters.WheelScrollLines));
    public void LineLeft() { }
    public void LineRight() { }
    public void PageLeft() { }
    public void PageRight() { }
    public void MouseWheelLeft() { }
    public void MouseWheelRight() { }
    public void SetHorizontalOffset(double offset) { }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        // WPF uses an empty rectangle to mean "no bring-into-view request". Do not
        // rebind or scroll merely because the visual belongs to this panel.
        if (_owner is null || rectangle.IsEmpty) return Rect.Empty;
        for (DependencyObject? node = visual; node is not null && !ReferenceEquals(node, this);
             node = VisualTreeHelper.GetParent(node))
        {
            if (node is FlatHistoryListBoxItem { Slot.Row: { } row } cell)
            {
                var index = _owner.Display.NodeIndexOfRow(row);
                if (index < 0) return Rect.Empty;
                if (!_measuring && !_pageUpRequested && !_endRequested && _bringBottomNode is null && _keepVisible is null
                    && _measuredOffset == _requestedOffset && !_owner.IsPageSelectionPending(this)) BringNodeIntoView(index);
                return VisibleRectangle(cell);
            }
        }
        return Rect.Empty;
    }
}
