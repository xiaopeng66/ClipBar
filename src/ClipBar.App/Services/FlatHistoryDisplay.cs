using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Windows.Data;
using ClipBar.App.Controls;
using ClipBar.App.ViewModels;

namespace ClipBar.App.Services;

/// <summary>
/// Separates the complete committed logical projection from a bounded physical WPF view.
/// The production view/model remain authoritative and untouched. In owner mode only the
/// model's completed Items publication is observed: subscribing to leaf CollectionChanged
/// would expose the intermediate steps of production's synchronous atomic commit.
/// </summary>
public sealed class FlatHistoryDisplay : INotifyPropertyChanged, IDisposable
{
    private readonly FlatHistoryListBox _host;
    private readonly ObservableCollection<RowSlot> _slots = new();
    private readonly ConditionalWeakTable<ListCollectionView, Projection> _groupedProjections = new();
    private MainWindow? _owner;
    private MainViewModel? _model;
    private Projection _projection = Projection.Empty;
    private long _generation;
    private bool _pending;
    private bool _publishing;
    private bool _finishing;
    private bool _guardHeld;
    private bool _disposed;
    private int _viewportDepth;
    private int _viewportFirst;
    private int _viewportActiveCount;
    private long _boundViewportVersion;

    internal FlatHistoryDisplay(FlatHistoryListBox host)
    {
        _host = host;
        Slots = new ReadOnlyObservableCollection<RowSlot>(_slots);
        // Created exactly once; no filter, sort, group, Refresh, DeferRefresh, or Reset is
        // applied to this view. Membership consists ONLY of physical RowSlot positions.
        View = new ListCollectionView(_slots);
    }

    public ICollectionView View { get; }
    public ReadOnlyObservableCollection<RowSlot> Slots { get; }
    public IReadOnlyList<ClipItemViewModel> FullRows => _projection.Rows;
    public IReadOnlyList<HistoryDisplayGroup> Groups => _projection.Groups;
    public IReadOnlyList<HistoryDisplayNode> Nodes => _projection.Nodes;
    public int SemanticNodeCount => _projection.Nodes.Count;
    public ICollectionView? PublishedSourceView => _projection.Source;
    public long PublicationVersion { get; private set; }
    public bool IsPublishing => _publishing || _viewportDepth != 0 || _finishing
        || _boundViewportVersion != PublicationVersion;
    public bool IsDisposed => _disposed;
    /// <summary>Diagnostic count of complete logical projection builds.</summary>
    public long ProjectionBuildCount { get; private set; }
    /// <summary>Diagnostic count of publications that reused an unchanged immutable projection.</summary>
    public long ProjectionReuseCount { get; private set; }
    public int ViewportStartNode => _viewportFirst;
    public int ActiveSlotCount => _viewportActiveCount;
    internal sealed record ProjectionObservation(long Version, string Stage, long Timestamp);
    internal event Action<ProjectionObservation>? ProjectionObserved;
    private void ObserveProjection(long version, string stage)
        => ProjectionObserved?.Invoke(new(version, stage, System.Diagnostics.Stopwatch.GetTimestamp()));
    public event PropertyChangedEventHandler? PropertyChanged;

    internal bool IsCurrentProjection => !_disposed && PublicationVersion == _generation
        && FingerprintMatches(_projection.Source, _projection.OwnerRows);

    private RowPosition? FindPosition(ClipItemViewModel? row)
        => row is not null && IsCurrentProjection && _projection.Positions.TryGetValue(row.Id, out var position)
           && ReferenceEquals(_projection.Rows[position.RowIndex], row)
           && (_model is null || ReferenceEquals(_model.FindCurrentItem(row.Id), row)) ? position : null;

    public bool ContainsRow(ClipItemViewModel? row) => FindPosition(row).HasValue;

    public int NodeIndexOfRow(ClipItemViewModel row)
        => FindPosition(row)?.NodeIndex ?? -1;

    public int RowIndexOf(ClipItemViewModel row)
        => FindPosition(row)?.RowIndex ?? -1;

    internal bool ContainsHeader(HistoryDisplayGroup group)
        => IsCurrentProjection && group.HeaderNodeIndex >= 0
           && group.HeaderNodeIndex < Nodes.Count
           && ReferenceEquals(Nodes[group.HeaderNodeIndex].Header, group);

    internal void AttachOwner(MainWindow owner)
    {
        _host.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_owner is not null)
        {
            if (!ReferenceEquals(_owner, owner))
                throw new InvalidOperationException("A history host cannot change owners.");
            return;
        }
        if (owner.Dispatcher != _host.Dispatcher || owner.IsClosed)
            throw new InvalidOperationException("Attach the current, open owner on its Dispatcher.");
        _owner = owner;
        _model = owner.ViewModel;
        _model.PropertyChanged += OnModelChanged;
        owner.Closing += OnOwnerClosing;
        owner.Closed += OnOwnerClosed;
        RequestPublish();
    }

    internal void OnLogicalItemsSourceChanged(ICollectionView? source)
    {
        if (_disposed) return;
        // ItemsView binding notification follows Items in production. The Items handler
        // already reads the paired committed references; do not publish that snapshot twice
        // or allow an old binding notification to supersede a newer owner publication.
        var current = _model?.ItemsView ?? _host.LogicalItemsSource;
        if (!ReferenceEquals(source, current)) return;
        if (!ReferenceEquals(_projection.Source, current)) RequestPublish();
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Closing in another subscriber can leave this callback in the current invocation list.
        if (_disposed || _model is not { } model) return;
        if (e.PropertyName == nameof(MainViewModel.Items)) RequestPublish();
        else if (e.PropertyName == nameof(MainViewModel.ItemsView)
                 && !ReferenceEquals(PublishedSourceView, model.ItemsView)) RequestPublish();
    }

    private void RequestPublish()
    {
        _host.Dispatcher.VerifyAccess();
        if (_disposed) return;
        _generation++;
        _pending = true;
        DrainPublication();
    }

    private bool FingerprintMatches(ICollectionView? source, object? ownerRows)
        => ReferenceEquals(source, _model?.ItemsView ?? _host.LogicalItemsSource)
           && (_model is null || ReferenceEquals(ownerRows, _model.Items));

    private bool IsCurrent(long version, ICollectionView? source, object? ownerRows)
        => !_disposed && version == _generation && FingerprintMatches(source, ownerRows);

    private void DrainPublication()
    {
        if (_disposed || _publishing || _viewportDepth != 0 || _finishing || !_pending) return;
        _publishing = true;
        try
        {
            Notify(PublishingChanged);
            while (_pending && !_disposed)
            {
                _pending = false;
                var version = _generation;
                var source = _model?.ItemsView ?? _host.LogicalItemsSource;
                var ownerRows = _model?.Items;
                // Items/ItemsView may be mutated incrementally while retaining both references.
                // A committed Items notification therefore requires rebuilding unless a separately
                // validated immutable projection token proves every membership/grouping input.
                ObserveProjection(version, "Started");
                var next = Project(source, ownerRows);
                ObserveProjection(version, "Built");
                if (!IsCurrent(version, source, ownerRows)) continue;

                var sourceChanged = !ReferenceEquals(_projection.Source, source);
                // Publish the complete projection synchronously. Bind cells during the natural
                // measure of this version, not for the previous type's visible item count.
                // In particular, a short text row's former slot need not load a tall image
                // which cannot fit in the new viewport. A pending viewport is not actionable.
                _projection = next;
                PublicationVersion = version;
                _host.OnDisplayProjectionChanged(sourceChanged);
                ObserveProjection(version, "Published");
                if (!IsCurrent(version, source, ownerRows)) continue;

                foreach (var property in ProjectionProperties)
                {
                    Notify(property);
                    if (!IsCurrent(version, source, ownerRows)) break;
                }
            }
        }
        finally
        {
            _publishing = false;
            FinishRebind();
            if (!_disposed) Notify(PublishingChanged);
        }
        // A synchronous observer may have requested a newer publication during the final
        // selection/automation callback. No await, dispatcher yield, or partial commit here.
        if (_pending && !_disposed) DrainPublication();
    }

    private static readonly PropertyChangedEventArgs PublishingChanged = new(nameof(IsPublishing));
    private static readonly PropertyChangedEventArgs[] ProjectionProperties =
    [
        new(nameof(FullRows)), new(nameof(Groups)), new(nameof(Nodes)), new(nameof(SemanticNodeCount)),
        new(nameof(PublishedSourceView)), new(nameof(PublicationVersion)),
    ];

    private Projection Project(ICollectionView? source, object? ownerRows)
    {
        var grouped = source is ListCollectionView view && view.GetType() == typeof(ListCollectionView)
            && view.Groups is { Count: > 0 } ? view : null;
        if (grouped is not null && !ReferenceEquals(grouped, _projection.Source)
            && _groupedProjections.TryGetValue(grouped, out var cached)
            && ReferenceEquals(cached.OwnerRows, ownerRows) && cached.Matches(grouped))
        {
            ProjectionReuseCount++;
            return cached;
        }

        ProjectionBuildCount++;
        var next = BuildProjection(source, ownerRows);
        if (grouped is not null && !_disposed) _groupedProjections.AddOrUpdate(grouped, next);
        else if (source is ListCollectionView cleared) _groupedProjections.Remove(cleared);
        return next;
    }

    private static Projection BuildProjection(ICollectionView? source, object? ownerRows)
    {
        if (source is null) return Projection.CreateEmpty(ownerRows);
        // This is plain data/reference projection, not a control/thumbnail walk. FullRows is
        // stored here once; getters never enumerate the VM or manufacture its logical count.
        var logicalGroups = source.Groups;
        var groupCount = logicalGroups?.Count ?? 0;
        var useGroupOrder = groupCount != 0 && source.GetType() == typeof(ListCollectionView);
        var rows = useGroupOrder ? new ClipItemViewModel[((ListCollectionView)source).Count]
            : source.Cast<object>().Select(item => item as ClipItemViewModel
                ?? throw new InvalidOperationException("The logical history contains a non-clip row.")).ToArray();
        var positions = new Dictionary<string, RowPosition>(rows.Length, StringComparer.Ordinal);
        void IndexRow(ClipItemViewModel row, int rowIndex, int nodeIndex)
        {
            if (!positions.TryAdd(row.Id, new(rowIndex, nodeIndex)))
                throw new InvalidOperationException("A complete logical projection must have unique clip identities.");
        }

        if (!useGroupOrder)
            for (var index = 0; index < rows.Length; index++)
                IndexRow(rows[index], index, groupCount == 0 ? index : -1);

        var groups = new List<HistoryDisplayGroup>(groupCount);
        var nodes = new List<HistoryDisplayNode>(rows.Length + groupCount);
        if (logicalGroups is { Count: > 0 })
        {
            foreach (var entry in logicalGroups)
            {
                if (entry is not CollectionViewGroup { IsBottomLevel: true } group)
                    throw new InvalidOperationException("The candidate supports production's one-level grouping only.");
                var members = group.Items;
                if (group.ItemCount != members.Count)
                    throw new InvalidOperationException("A history group has incomplete leaf membership.");
                var groupRows = new ClipItemViewModel[members.Count];
                var header = new HistoryDisplayGroup(group.Name ?? string.Empty, groupRows, nodes.Count);
                groups.Add(header);
                nodes.Add(new HistoryDisplayNode(nodes.Count, header));
                for (var index = 0; index < groupRows.Length; index++)
                {
                    if (members[index] is not ClipItemViewModel row)
                        throw new InvalidOperationException("A history group contains a non-clip item.");
                    if (useGroupOrder)
                    {
                        var rowIndex = nodes.Count - groups.Count;
                        if (rowIndex >= rows.Length)
                            throw new InvalidOperationException("The group projection exceeds the logical row count.");
                        rows[rowIndex] = row;
                        IndexRow(row, rowIndex, nodes.Count);
                    }
                    else
                    {
                        if (!positions.TryGetValue(row.Id, out var position) || position.NodeIndex >= 0
                            || !ReferenceEquals(rows[position.RowIndex], row))
                            throw new InvalidOperationException("Grouped membership differs from the full logical history.");
                        positions[row.Id] = new(position.RowIndex, nodes.Count);
                    }
                    groupRows[index] = row;
                    nodes.Add(new HistoryDisplayNode(nodes.Count, row));
                }
            }
        }
        else
        {
            if (rows.Length != 0 && source.GroupDescriptions is { Count: > 0 })
                throw new InvalidOperationException("The logical grouped view has rows but no completed groups.");
            foreach (var row in rows)
                nodes.Add(new HistoryDisplayNode(nodes.Count, row));
        }
        if (nodes.Count - groups.Count != rows.Length)
            throw new InvalidOperationException("The group projection dropped logical rows.");
        return new Projection(source, ownerRows, Array.AsReadOnly(rows),
            groups.AsReadOnly(), nodes.AsReadOnly(), positions);
    }

    internal ViewportUpdate BeginViewportUpdate()
    {
        _host.Dispatcher.VerifyAccess();
        if (_viewportDepth == 0) _host.BeginThumbnailRebind();
        _viewportDepth++;
        return new ViewportUpdate(this);
    }

    internal bool EnsureCapacity(int capacity, ViewportUpdate update)
    {
        if (capacity < 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        if (!update.IsCurrent) return false;
        while (_slots.Count > capacity)
        {
            HoldRebindGuard();
            if (!update.IsCurrent) return false;
            var last = _slots.Count - 1;
            _slots[last].Rebind(null);
            if (!update.IsCurrent) return false;
            _slots.RemoveAt(last); // Supported single-item membership notification.
            if (!update.IsCurrent) return false;
        }
        while (_slots.Count < capacity)
        {
            HoldRebindGuard();
            if (!update.IsCurrent) return false;
            _slots.Add(new RowSlot(_slots.Count)); // Never silently mutate collection membership.
            if (!update.IsCurrent) return false;
        }
        return true;
    }

    internal bool BindSlot(int physicalIndex, int semanticIndex, ViewportUpdate update)
    {
        if (!update.IsCurrent) return false;
        var node = semanticIndex >= 0 && semanticIndex < Nodes.Count ? Nodes[semanticIndex] : null;
        var slot = _slots[physicalIndex];
        if (slot.Matches(node)) return true;
        HoldRebindGuard();
        if (!update.IsCurrent) return false;
        slot.Rebind(node);
        return update.IsCurrent;
    }

    internal bool ClearPadding(int active, ViewportUpdate update)
    {
        if (!update.IsCurrent) return false;
        for (var index = active; index < _slots.Count; index++)
            if (!_slots[index].IsPadding && !BindSlot(index, -1, update)) return false;
        return true;
    }

    internal bool RecordViewport(int first, int activeCount, ViewportUpdate update)
    {
        if (!update.IsCurrent) return false;
        if (_boundViewportVersion != PublicationVersion && !_guardHeld)
        {
            HoldRebindGuard();
            if (!update.IsCurrent) return false;
        }
        _viewportFirst = first;
        _viewportActiveCount = activeCount;
        _boundViewportVersion = PublicationVersion;
        return true;
    }

    private void HoldRebindGuard()
    {
        if (_guardHeld) return;
        _guardHeld = true;
        _host.BeginDisplayRebind();
    }

    private void FinishRebind()
    {
        if (_publishing || _viewportDepth != 0 || _finishing) return;
        _finishing = true;
        try
        {
            if (_guardHeld)
            {
                _guardHeld = false;
                _host.EndDisplayRebind();
            }
            if (!_disposed && _boundViewportVersion == PublicationVersion)
                _host.OnDisplayBindingCompleted();
        }
        finally { _finishing = false; }
    }

    private void EndViewportUpdate()
    {
        _viewportDepth--;
        try
        {
            if (_viewportDepth == 0) _host.EndThumbnailRebind();
        }
        finally
        {
            FinishRebind();
            DrainPublication();
        }
    }

    private void Notify(PropertyChangedEventArgs change) => PropertyChanged?.Invoke(this, change);

    private void OnOwnerClosing(object? sender, CancelEventArgs e)
    {
        // A synchronous publication or viewport rebind can leave ordinary WPF layout pending.
        // Complete it while the owner's presentation source still exists; doing this after
        // Closed can poison the next HWND initialization. This is not disposal, so a canceled
        // close retains the current projection, selection and actionable rows.
        if (!_disposed) _host.UpdateLayout();
    }

    private void OnOwnerClosed(object? sender, EventArgs e) => DisposeCore(ownerClosed: true);

    public void Dispose() => DisposeCore(ownerClosed: false);

    private void DisposeCore(bool ownerClosed)
    {
        _host.Dispatcher.VerifyAccess();
        if (_disposed) return;
        _disposed = true;
        _generation++;
        _pending = false;
        if (_model is not null) _model.PropertyChanged -= OnModelChanged;
        if (_owner is not null)
        {
            _owner.Closing -= OnOwnerClosing;
            _owner.Closed -= OnOwnerClosed;
        }
        _model = null;
        _owner = null;
        ExceptionDispatchInfo? failure = null;
        try { _host.OnDisplayDisposed(); }
        catch (Exception exception) { failure = ExceptionDispatchInfo.Capture(exception); }
        if (!ownerClosed)
        {
            try { HoldRebindGuard(); }
            catch (Exception exception) { failure ??= ExceptionDispatchInfo.Capture(exception); }
        }
        _projection = Projection.Empty;
        PublicationVersion = 0;
        _groupedProjections.Clear();
        _viewportFirst = _viewportActiveCount = 0;
        if (ownerClosed)
        {
            // Closed runs after WPF has destroyed the owner presentation source. Removing
            // generator items or rebinding their templates here queues layout for that dead
            // source, which can FailFast when the next hidden/real HWND is initialized.
            // Release only bounded slot data/observers. WPF owns its existing closed tree;
            // no extra visual cache is introduced, and FullRows/actions are already empty.
            foreach (var slot in _slots) slot.ReleaseAfterOwnerClosed();
        }
        else
        {
            // Explicit disposal of an open host retains supported individual tail removal.
            // Never use ObservableCollection.Clear (which would emit Reset).
            for (var last = _slots.Count - 1; last >= 0; last--)
            {
                // A failing row/slot observer must not skip this removal or later slots.
                try { _slots[last].Rebind(null); }
                catch (Exception exception) { failure ??= ExceptionDispatchInfo.Capture(exception); }
                try { _slots.RemoveAt(last); }
                catch (Exception exception) { failure ??= ExceptionDispatchInfo.Capture(exception); }
            }
        }
        try { FinishRebind(); }
        catch (Exception exception) { failure ??= ExceptionDispatchInfo.Capture(exception); }
        failure?.Throw();
    }

    private readonly record struct RowPosition(int RowIndex, int NodeIndex);

    private sealed record Projection(ICollectionView? Source, object? OwnerRows,
        IReadOnlyList<ClipItemViewModel> Rows, IReadOnlyList<HistoryDisplayGroup> Groups,
        IReadOnlyList<HistoryDisplayNode> Nodes, Dictionary<string, RowPosition> Positions)
    {
        internal static readonly Projection Empty = CreateEmpty(null);
        internal static Projection CreateEmpty(object? rows)
            => new(null, rows, Array.AsReadOnly(Array.Empty<ClipItemViewModel>()),
                Array.AsReadOnly(Array.Empty<HistoryDisplayGroup>()), Array.AsReadOnly(Array.Empty<HistoryDisplayNode>()),
                new(StringComparer.Ordinal));

        internal bool Matches(ListCollectionView view)
        {
            if (view.Count != Rows.Count || view.Groups is not { } groups || groups.Count != Groups.Count) return false;
            for (var index = 0; index < groups.Count; index++)
            {
                var header = Groups[index];
                if (groups[index] is not CollectionViewGroup { IsBottomLevel: true } group
                    || !ReferenceEquals(group.Name ?? string.Empty, header.Name)
                    || group.ItemCount != header.Count || group.Items.Count != header.Count) return false;
                var members = group.Items;
                var first = header.HeaderNodeIndex + 1;
                for (var offset = 0; offset < members.Count; offset++)
                {
                    var node = Nodes[first + offset];
                    if (members[offset] is not ClipItemViewModel row || !ReferenceEquals(row, node.Content)
                        || !string.Equals(row.Id, node.RowId, StringComparison.Ordinal)) return false;
                }
            }
            return true;
        }
    }

    internal sealed class ViewportUpdate : IDisposable
    {
        private readonly FlatHistoryDisplay _display;
        private readonly Projection _projection;
        private readonly long _version;
        private bool _ended;

        internal ViewportUpdate(FlatHistoryDisplay display)
        {
            _display = display;
            _projection = display._projection;
            _version = display.PublicationVersion;
        }

        internal bool IsCurrent => !_ended && ReferenceEquals(_display._projection, _projection)
            && _display.IsCurrent(_version, _projection.Source, _projection.OwnerRows);

        public void Dispose()
        {
            if (_ended) return;
            _ended = true;
            _display.EndViewportUpdate();
        }
    }
}
