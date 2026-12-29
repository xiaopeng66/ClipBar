using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using ClipBar.App.Services;
using ClipBar.App.ViewModels;

namespace ClipBar.App.Controls;

/// <summary>
/// The UIA item/selection tree is logical, not the ListBox's physical RowSlot item tree.
/// Peer creation is lazy on an automation query; ordinary publication creates no per-row
/// peers/controls. Offscreen peers retain actual clip identity and reject stale selections.
/// </summary>
internal sealed class FlatHistoryListBoxAutomationPeer : FrameworkElementAutomationPeer,
    ISelectionProvider, IScrollProvider, IItemContainerProvider, IDisposable
{
    private readonly FlatHistoryListBox _list;
    private readonly Dictionary<ClipItemViewModel, HistoryClipAutomationPeer> _clips = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<HistoryDisplayGroup, HistoryHeaderAutomationPeer> _headers = new(ReferenceEqualityComparer.Instance);
    private long _version = -1;
    private bool _disposed;

    internal FlatHistoryListBoxAutomationPeer(FlatHistoryListBox owner) : base(owner) => _list = owner;
    internal FlatHistoryListBox List => _list;
    internal IRawElementProviderSimple Provider => ProviderFromPeer(this);
    protected override string GetClassNameCore() => nameof(FlatHistoryListBox);
    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.List;

    public override object? GetPattern(PatternInterface patternInterface)
        => patternInterface is PatternInterface.Selection or PatternInterface.Scroll or PatternInterface.ItemContainer
            ? this : base.GetPattern(patternInterface);

    protected override List<AutomationPeer>? GetChildrenCore()
    {
        if (_disposed || !_list.Display.IsCurrentProjection) return null;
        OnProjectionOrViewportChanged();
        // Complete offscreen logical peers, not full offscreen visual trees. UIA callers can
        // also locate rows lazily through ItemContainer instead of enumerating this list.
        var children = new List<AutomationPeer>(_list.Display.SemanticNodeCount);
        foreach (var node in _list.Display.Nodes)
            children.Add(node.Row is { } row ? GetClipPeer(row) : GetHeaderPeer(node.Header!));
        return children;
    }

    internal HistoryClipAutomationPeer GetClipPeer(ClipItemViewModel row)
    {
        if (!_clips.TryGetValue(row, out var peer)) _clips.Add(row, peer = new HistoryClipAutomationPeer(this, row));
        return peer;
    }

    internal HistoryHeaderAutomationPeer GetHeaderPeer(HistoryDisplayGroup header)
    {
        if (!_headers.TryGetValue(header, out var peer)) _headers.Add(header, peer = new HistoryHeaderAutomationPeer(this, header));
        return peer;
    }

    internal bool IsCurrentHeader(HistoryDisplayGroup header, HistoryHeaderAutomationPeer peer)
        => _headers.TryGetValue(header, out var current) && ReferenceEquals(current, peer)
            && _list.Display.ContainsHeader(header);

    internal void OnProjectionOrViewportChanged()
    {
        if (_disposed) return;
        if (_version != _list.Display.PublicationVersion)
        {
            foreach (var row in _clips.Keys.Where(row => !_list.Display.ContainsRow(row)).ToArray())
            {
                _clips[row].Deactivate();
                _clips.Remove(row);
            }
            foreach (var header in _headers.Keys.Where(header => !_list.Display.ContainsHeader(header)).ToArray())
                _headers.Remove(header);
            _version = _list.Display.PublicationVersion;
            InvalidatePeer();
            if (ListenerExists(AutomationEvents.StructureChanged)) RaiseAutomationEvent(AutomationEvents.StructureChanged);
        }
        for (var index = 0; index < _list.Display.Slots.Count; index++)
        {
            if (_list.ItemContainerGenerator.ContainerFromIndex(index) is not FlatHistoryListBoxItem cell) continue;
            if (UIElementAutomationPeer.FromElement(cell) is FlatHistoryRowVisualAutomationPeer visual)
                visual.RefreshSemanticOwner();
            else if (cell.Slot?.Row is { } row && _clips.TryGetValue(row, out var clip) && clip.ChildrenQueried)
                UIElementAutomationPeer.CreatePeerForElement(cell);
        }
    }

    internal void OnSemanticSelectionChanged(ClipItemViewModel? previous, ClipItemViewModel? current)
    {
        if (_disposed || ReferenceEquals(previous, current)) return;
        if (previous is not null && _clips.TryGetValue(previous, out var oldPeer)) oldPeer.NotifySelection(false);
        if (current is not null && _list.Display.ContainsRow(current)) GetClipPeer(current).NotifySelection(true);
    }

    bool ISelectionProvider.CanSelectMultiple => false;
    bool ISelectionProvider.IsSelectionRequired => false;
    IRawElementProviderSimple[] ISelectionProvider.GetSelection()
        => !_disposed && !_list.Display.IsPublishing && _list.SelectedRow is { } row && _list.Display.ContainsRow(row)
            ? [ProviderFromPeer(GetClipPeer(row))] : Array.Empty<IRawElementProviderSimple>();

    bool IScrollProvider.HorizontallyScrollable => false;
    bool IScrollProvider.VerticallyScrollable => !_disposed && _list.Viewport is { } panel
        && panel.ExtentHeight > panel.ViewportHeight && panel.ViewportHeight > 0;
    double IScrollProvider.HorizontalScrollPercent => ScrollPatternIdentifiers.NoScroll;
    double IScrollProvider.HorizontalViewSize => 100;
    double IScrollProvider.VerticalScrollPercent
    {
        get
        {
            if (_list.Viewport is not { } panel || panel.ExtentHeight <= panel.ViewportHeight)
                return ScrollPatternIdentifiers.NoScroll;
            return Math.Clamp(100 * panel.VerticalOffset / (panel.ExtentHeight - panel.ViewportHeight), 0, 100);
        }
    }
    double IScrollProvider.VerticalViewSize => _list.Viewport is { ExtentHeight: > 0 } panel
        ? Math.Clamp(100 * panel.ViewportHeight / panel.ExtentHeight, 0, 100) : 100;

    void IScrollProvider.Scroll(ScrollAmount horizontalAmount, ScrollAmount verticalAmount)
    {
        VerifyAvailable();
        if (horizontalAmount != ScrollAmount.NoAmount) throw new InvalidOperationException("History does not scroll horizontally.");
        if (_list.Viewport is not { } panel) return;
        switch (verticalAmount)
        {
            case ScrollAmount.SmallDecrement: panel.LineUp(); break;
            case ScrollAmount.SmallIncrement: panel.LineDown(); break;
            case ScrollAmount.LargeDecrement: panel.PageUp(); break;
            case ScrollAmount.LargeIncrement: panel.PageDown(); break;
            case ScrollAmount.NoAmount: break;
            default: throw new ArgumentOutOfRangeException(nameof(verticalAmount));
        }
    }

    void IScrollProvider.SetScrollPercent(double horizontalPercent, double verticalPercent)
    {
        VerifyAvailable();
        if (horizontalPercent != ScrollPatternIdentifiers.NoScroll)
            throw new InvalidOperationException("History does not scroll horizontally.");
        if (verticalPercent == ScrollPatternIdentifiers.NoScroll) return;
        if (!double.IsFinite(verticalPercent) || verticalPercent < 0 || verticalPercent > 100)
            throw new ArgumentOutOfRangeException(nameof(verticalPercent));
        if (_list.Viewport is { } panel)
            panel.SetVerticalOffset(verticalPercent * Math.Max(0, panel.ExtentHeight - panel.ViewportHeight) / 100);
    }

    IRawElementProviderSimple? IItemContainerProvider.FindItemByProperty(
        IRawElementProviderSimple? startAfter, int propertyId, object? value)
    {
        VerifyAvailable();
        var start = -1;
        if (startAfter is not null)
        {
            if (PeerFromProvider(startAfter) is not HistoryClipAutomationPeer previous
                || !ReferenceEquals(previous.Parent, this) || !_list.Display.ContainsRow(previous.Row))
                throw new ArgumentException("StartAfter must identify a current logical clip.", nameof(startAfter));
            start = _list.Display.RowIndexOf(previous.Row);
        }
        if (propertyId != 0 && propertyId != AutomationElementIdentifiers.NameProperty.Id
            && propertyId != AutomationElementIdentifiers.AutomationIdProperty.Id
            && propertyId != SelectionItemPatternIdentifiers.IsSelectedProperty.Id
            && propertyId != AutomationElementIdentifiers.ControlTypeProperty.Id)
            throw new ArgumentException("The requested ItemContainer property is not supported.", nameof(propertyId));
        var rows = _list.Display.FullRows;
        for (var index = start + 1; index < rows.Count; index++)
        {
            var row = rows[index];
            var matches = propertyId == 0
                || propertyId == AutomationElementIdentifiers.NameProperty.Id && Equals(row.AccessibleName, value)
                || propertyId == AutomationElementIdentifiers.AutomationIdProperty.Id && Equals(HistoryClipAutomationPeer.IdFor(row), value)
                || propertyId == SelectionItemPatternIdentifiers.IsSelectedProperty.Id && Equals(ReferenceEquals(_list.SelectedRow, row), value)
                || propertyId == AutomationElementIdentifiers.ControlTypeProperty.Id
                    && (Equals(ControlType.ListItem, value) || Equals(ControlType.ListItem.Id, value));
            if (matches) return ProviderFromPeer(GetClipPeer(row));
        }
        return null;
    }

    private void VerifyAvailable()
    {
        if (_disposed || !_list.Display.IsCurrentProjection || _list.Display.IsPublishing) throw new ElementNotAvailableException();
        if (!_list.IsHistoryInteractionReady) throw new ElementNotEnabledException();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var peer in _clips.Values) peer.Deactivate();
        _clips.Clear();
        _headers.Clear();
    }
}

internal abstract class HistorySemanticAutomationPeer : AutomationPeer
{
    protected HistorySemanticAutomationPeer(FlatHistoryListBoxAutomationPeer parent) => Parent = parent;
    internal FlatHistoryListBoxAutomationPeer Parent { get; }
    protected FlatHistoryListBox List => Parent.List;
    protected abstract bool IsCurrent { get; }
    protected abstract ListBoxItem? CurrentCell { get; }

    protected void VerifyCurrent()
    {
        if (!IsCurrent || List.Display.IsPublishing) throw new ElementNotAvailableException();
        if (!List.IsHistoryInteractionReady) throw new ElementNotEnabledException();
    }

    protected override string GetAcceleratorKeyCore() => string.Empty;
    protected override string GetAccessKeyCore() => string.Empty;
    protected override Rect GetBoundingRectangleCore() => IsCurrent ? List.ScreenRectangle(CurrentCell) : Rect.Empty;
    protected override Point GetClickablePointCore()
    {
        var rect = GetBoundingRectangleCore();
        return rect.IsEmpty ? new Point(double.NaN, double.NaN) : new Point(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2);
    }
    protected override List<AutomationPeer>? GetChildrenCore() => null;
    protected override AutomationPeer? GetLabeledByCore() => null;
    protected override AutomationOrientation GetOrientationCore() => AutomationOrientation.None;
    protected override bool HasKeyboardFocusCore() => IsCurrent && CurrentCell?.IsKeyboardFocusWithin == true;
    protected override bool IsContentElementCore() => IsCurrent;
    protected override bool IsControlElementCore() => IsCurrent;
    protected override bool IsEnabledCore() => IsCurrent && List.IsEnabled;
    protected override bool IsOffscreenCore() => !IsCurrent || GetBoundingRectangleCore().IsEmpty;
    protected override bool IsPasswordCore() => false;
    protected override bool IsRequiredForFormCore() => false;
}

/// <summary>A SelectionItem provider is tied to this RowVM, never to a reused slot position.</summary>
internal sealed class HistoryClipAutomationPeer : HistorySemanticAutomationPeer,
    ISelectionItemProvider, IScrollItemProvider, IVirtualizedItemProvider
{
    private FlatHistoryListBoxItem? _activeCell;
    private PointerSelectionTarget? _actionTarget;
    private bool _refreshQueued;
    internal bool ChildrenQueried { get; private set; }
    private string _lastName;
    private string _lastHelp;
    private string _lastStatus;

    internal HistoryClipAutomationPeer(FlatHistoryListBoxAutomationPeer parent, ClipItemViewModel row) : base(parent)
    {
        Row = row;
        _lastName = row.AccessibleName;
        _lastHelp = row.TruncationDescription;
        _lastStatus = row.Subtitle;
    }
    internal ClipItemViewModel Row { get; }
    internal static string IdFor(ClipItemViewModel row) => "Clip_" + row.Id;
    protected override bool IsCurrent => List.Display.ContainsRow(Row);
    protected override ListBoxItem? CurrentCell => List.ContainerFromRow(Row);
    protected override string GetClassNameCore() => "HistoryClip";
    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ListItem;
    protected override string GetLocalizedControlTypeCore() => "history clip";
    protected override string GetNameCore() => Row.AccessibleName;
    protected override string GetAutomationIdCore() => IdFor(Row);
    protected override string GetHelpTextCore() => Row.TruncationDescription;
    protected override string GetItemStatusCore() => Row.Subtitle;
    protected override string GetItemTypeCore() => Row.Kind.ToString();
    protected override bool IsKeyboardFocusableCore() => IsCurrent && List.IsEnabled;
    protected override int GetPositionInSetCore() => IsCurrent ? List.Display.RowIndexOf(Row) + 1 : 0;
    protected override int GetSizeOfSetCore() => IsCurrent ? List.Display.FullRows.Count : 0;
    protected override void SetFocusCore() { VerifyCurrent(); List.FocusRow(Row); }

    public override object? GetPattern(PatternInterface patternInterface)
        => patternInterface is PatternInterface.SelectionItem or PatternInterface.ScrollItem or PatternInterface.VirtualizedItem
            ? this : null;

    protected override List<AutomationPeer>? GetChildrenCore()
    {
        if (!IsCurrent || CurrentCell is not FlatHistoryListBoxItem cell)
        {
            ChildrenQueried = true;
            _actionTarget = null;
            return null;
        }
        var visual = UIElementAutomationPeer.CreatePeerForElement(cell) as FlatHistoryRowVisualAutomationPeer;
        if (visual is null || List.PointerTargetFromSource(cell) is not { } target || !ReferenceEquals(target.Row, Row)) return null;
        Activate(cell);
        ChildrenQueried = true;
        var children = visual.VisualChildren();
        if (children is null) return null;
        _actionTarget = target;
        for (var index = 0; index < children.Count; index++)
            if (children[index] is UIElementAutomationPeer { Owner: HistoryActionButton button })
                children[index] = button.CreateRowPeer(List, target);
        return children;
    }

    bool ISelectionItemProvider.IsSelected => IsCurrent && ReferenceEquals(List.SelectedRow, Row);
    IRawElementProviderSimple ISelectionItemProvider.SelectionContainer => Parent.Provider;
    void ISelectionItemProvider.Select()
    {
        VerifyCurrent();
        List.SelectedRow = Row;
        List.ScrollRowIntoView(Row);
    }
    void ISelectionItemProvider.AddToSelection()
    {
        VerifyCurrent();
        if (List.SelectedRow is { } selected && !ReferenceEquals(selected, Row) && List.Display.ContainsRow(selected))
            throw new InvalidOperationException("History is single-select.");
        List.SelectedRow = Row;
        List.ScrollRowIntoView(Row);
    }
    void ISelectionItemProvider.RemoveFromSelection()
    {
        VerifyCurrent();
        if (ReferenceEquals(List.SelectedRow, Row)) List.SelectedRow = null;
    }
    void IScrollItemProvider.ScrollIntoView() { VerifyCurrent(); List.ScrollRowIntoView(Row); }
    void IVirtualizedItemProvider.Realize()
    {
        VerifyCurrent();
        // Deliberately follows natural WPF layout instead of forcing UpdateLayout. Logical
        // identity/selection are synchronous; offscreen visual realization completes later.
        List.ScrollRowIntoView(Row);
    }

    internal void Activate(FlatHistoryListBoxItem cell)
    {
        if (ReferenceEquals(_activeCell, cell))
        {
            if (_actionTarget is { } target && List.PointerTargetFromSource(cell) != target) QueueActionRefresh();
            return;
        }
        Deactivate();
        _activeCell = cell;
        QueueActionRefresh();
        _lastName = Row.AccessibleName;
        _lastHelp = Row.TruncationDescription;
        _lastStatus = Row.Subtitle;
        Row.PropertyChanged += OnRowChanged;
    }
    internal void Deactivate()
    {
        if (_activeCell is null) return;
        Row.PropertyChanged -= OnRowChanged;
        _activeCell = null;
        QueueActionRefresh();
    }
    private void QueueActionRefresh()
    {
        if (!ChildrenQueried || _refreshQueued || Dispatcher.HasShutdownStarted) return;
        _refreshQueued = true;
        Dispatcher.InvokeAsync(() =>
        {
            _refreshQueued = false;
            if (!List.IsDisplayClosed && !List.Display.IsPublishing) ResetChildrenCache();
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }
    internal void Deactivate(FlatHistoryListBoxItem cell)
    {
        if (ReferenceEquals(_activeCell, cell)) Deactivate();
    }
    private void OnRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ClipItemViewModel.AccessibleName))
        {
            var previous = _lastName;
            _lastName = Row.AccessibleName;
            RaisePropertyChangedEvent(AutomationElementIdentifiers.NameProperty, previous, _lastName);
        }
        else if (e.PropertyName == nameof(ClipItemViewModel.TruncationDescription))
        {
            var previous = _lastHelp;
            _lastHelp = Row.TruncationDescription;
            RaisePropertyChangedEvent(AutomationElementIdentifiers.HelpTextProperty, previous, _lastHelp);
        }
        else if (e.PropertyName == nameof(ClipItemViewModel.Subtitle))
        {
            var previous = _lastStatus;
            _lastStatus = Row.Subtitle;
            RaisePropertyChangedEvent(AutomationElementIdentifiers.ItemStatusProperty, previous, _lastStatus);
        }
    }
    internal void NotifySelection(bool selected)
    {
        RaisePropertyChangedEvent(SelectionItemPatternIdentifiers.IsSelectedProperty, !selected, selected);
        if (selected && ListenerExists(AutomationEvents.SelectionItemPatternOnElementSelected))
            RaiseAutomationEvent(AutomationEvents.SelectionItemPatternOnElementSelected);
        else if (!selected && ListenerExists(AutomationEvents.SelectionItemPatternOnElementRemovedFromSelection))
            RaiseAutomationEvent(AutomationEvents.SelectionItemPatternOnElementRemovedFromSelection);
    }
}

/// <summary>Explicit semantic header metadata with NO SelectionItem or action pattern.</summary>
internal sealed class HistoryHeaderAutomationPeer : HistorySemanticAutomationPeer
{
    private readonly HistoryDisplayGroup _header;
    internal HistoryHeaderAutomationPeer(FlatHistoryListBoxAutomationPeer parent, HistoryDisplayGroup header) : base(parent) => _header = header;
    protected override bool IsCurrent => Parent.IsCurrentHeader(_header, this);
    protected override ListBoxItem? CurrentCell => List.ContainerFromHeader(_header);
    protected override string GetClassNameCore() => "HistoryGroupHeader";
    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Text;
    protected override string GetLocalizedControlTypeCore() => "history group";
    protected override string GetNameCore() => Convert.ToString(_header.Name, CultureInfo.CurrentCulture) ?? string.Empty;
    protected override string GetAutomationIdCore() => "HistoryGroup_" + _header.HeaderNodeIndex.ToString(CultureInfo.InvariantCulture);
    protected override string GetHelpTextCore() => string.Empty;
    protected override string GetItemStatusCore() => _header.ItemCount.ToString(CultureInfo.CurrentCulture);
    protected override string GetItemTypeCore() => "group header";
    protected override bool IsKeyboardFocusableCore() => false;
    protected override void SetFocusCore() => throw new InvalidOperationException("History headers are not focusable.");
    public override object? GetPattern(PatternInterface patternInterface) => null;
}

/// <summary>
/// Physical cells are NOT selectable UIA items. Their visible action children are surfaced
/// below the semantic clip peer, and events are redirected to the current semantic owner.
/// A stale clip provider can therefore never select a new row at this physical position.
/// </summary>
internal sealed class FlatHistoryRowVisualAutomationPeer : FrameworkElementAutomationPeer
{
    private readonly FlatHistoryListBoxItem _cell;
    private HistoryClipAutomationPeer? _clip;
    internal FlatHistoryRowVisualAutomationPeer(FlatHistoryListBoxItem owner) : base(owner)
    {
        _cell = owner;
        RefreshSemanticOwner();
    }
    protected override string GetClassNameCore() => "HistoryPhysicalCell";
    protected override string GetNameCore()
    {
        // A direct peer query on a realized ListBoxItem must retain current clip metadata.
        // The physical peer still exposes no item, selection or action pattern of its own.
        var list = _cell.OwnerList;
        var slot = _cell.Slot;
        return list is not null && !list.Display.IsPublishing && slot?.Row is { } row
            && slot.PhysicalIndex < list.Display.ActiveSlotCount && list.Display.ContainsRow(row)
            && ReferenceEquals(_cell.Content, row) && ReferenceEquals(_cell.DataContext, row)
            ? row.AccessibleName : string.Empty;
    }
    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Custom;
    protected override bool IsControlElementCore() => false;
    protected override bool IsContentElementCore() => false;
    public override object? GetPattern(PatternInterface patternInterface) => null;
    internal List<AutomationPeer>? VisualChildren() => base.GetChildrenCore();

    internal void RefreshSemanticOwner()
    {
        var owner = _cell.OwnerList;
        if (owner is null || owner.Display.IsDisposed) { Detach(); return; }
        var parent = UIElementAutomationPeer.FromElement(owner) as FlatHistoryListBoxAutomationPeer
            ?? UIElementAutomationPeer.CreatePeerForElement(owner) as FlatHistoryListBoxAutomationPeer;
        if (parent is null) { Detach(); return; }
        var next = _cell.Slot?.Row is { } row ? parent.GetClipPeer(row) : null;
        if (!ReferenceEquals(next, _clip))
        {
            _clip?.Deactivate(_cell);
            _clip = next;
        }
        _clip?.Activate(_cell);
        EventsSource = _clip is not null ? _clip
            : _cell.Slot?.Header is { } header ? parent.GetHeaderPeer(header) : null;
        InvalidatePeer();
    }
    internal void Detach()
    {
        _clip?.Deactivate(_cell);
        _clip = null;
        EventsSource = null;
    }
}

public sealed class HistoryActionButton : Button
{
    protected override AutomationPeer OnCreateAutomationPeer() => new ActionPeer(this);

    internal AutomationPeer CreateRowPeer(FlatHistoryListBox owner, PointerSelectionTarget target)
        => new ActionPeer(this, new RowInvoke(this, owner, target));

    private sealed class ActionPeer(HistoryActionButton button, RowInvoke? bound = null) : ButtonAutomationPeer(button), IInvokeProvider
    {
        public override object? GetPattern(PatternInterface patternInterface)
        {
            if (patternInterface != PatternInterface.Invoke) return base.GetPattern(patternInterface);
            if (bound is not null) return bound.IsCurrent() ? bound : null;
            if (ItemsControl.ContainerFromElement(null, button) is not FlatHistoryListBoxItem { OwnerList: { } owner } cell
                || owner.PointerTargetFromSource(cell) is not { } target) return null;
            return new RowInvoke(button, owner, target);
        }

        void IInvokeProvider.Invoke()
        {
            if (GetPattern(PatternInterface.Invoke) is not IInvokeProvider provider) throw new ElementNotAvailableException();
            provider.Invoke();
        }
    }

    private sealed class RowInvoke(HistoryActionButton button, FlatHistoryListBox owner, PointerSelectionTarget target) : IInvokeProvider
    {
        internal bool IsCurrent() => owner.IsCurrentPointerTarget(target)
            && ReferenceEquals(button.DataContext, target.Row)
            && ReferenceEquals(ItemsControl.ContainerFromElement(null, button), target.Element)
            && (button.Command is null || ReferenceEquals(button.CommandParameter, target.Row));

        public void Invoke()
        {
            if (!button.IsEnabled) throw new ElementNotEnabledException();
            if (!IsCurrent()) throw new ElementNotAvailableException();
            button.Dispatcher.InvokeAsync(() =>
            {
                if (button.IsEnabled && IsCurrent()) button.OnClick();
            }, System.Windows.Threading.DispatcherPriority.Input);
        }
    }
}
