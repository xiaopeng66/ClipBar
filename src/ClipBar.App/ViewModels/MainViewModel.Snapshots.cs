using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Data;
using System.Windows.Threading;
using ClipBar.App.Localization;
using ClipBar.App.Services;
using ClipBar.Core.Clipboard;
using ClipBar.Core.Models;
using CommunityToolkit.Mvvm.Input;

namespace ClipBar.App.ViewModels;

public sealed partial class MainViewModel
{
    private const int HistoryPageSize = 500;
    private const int LegacyHistoryQueryLimit = 5000;
    private enum PageDirection { Current, First, Prev, Next, Last }
    private enum PageSlot { First, Relative, Last }
    private readonly record struct SnapshotKey(ClipFilter Filter, PageSlot Slot);
    private readonly record struct PagePosition(PageDirection Direction, HistoryPage? Basis = null);
    private static readonly PagePosition FirstPage = new(PageDirection.First);

    // One bounded cache: retain each type's first page and only the current non-first page.
    // First and Last must never alias simply because both requests have a null cursor.
    private readonly Dictionary<SnapshotKey, FilterSnapshot> _snapshots = [];
    private readonly Dictionary<SnapshotKey, QuerySnapshot> _querySnapshots = [];
    private readonly Dictionary<ClipFilter, IReadOnlyList<string?>> _historySources = [];
    private readonly Dictionary<string, ClipItemViewModel> _rowCache = new(StringComparer.Ordinal);
    private SnapshotContext? _snapshotContext;
    private QueryContext? _queryContext;
    private FilterSnapshot? _activeSnapshot;
    private bool _activeViewReusable;
    private bool _itemsViewNotificationPending;
    private int _publishedMatchCount;
    private bool _matchCountPending;
    private bool _matchTooltipPending;
    private SourceOption? _sourceDuringReset;
    private SnapshotMetadata? _metadataCache;
    private SnapshotMetadata? _publishedMetadata;
    private long _dataRevision;

    private sealed class HistoryGroupDescription : GroupDescription
    {
        // Group labels are already localized by the projection. Reading the typed row avoids
        // a PropertyPath evaluation for every item; group and item order still belong to WPF.
        public override object GroupNameFromItem(object item, int level, System.Globalization.CultureInfo culture)
            => ((ClipItemViewModel)item).GroupLabel;
    }

    private int _publishedHistoryVersion = -1;
    internal int RequestedHistoryGeneration => _refreshVersion;
    internal int PublishedHistoryGeneration => _publishedHistoryVersion;

    private HistoryDataStamp? _knownHistoryStamp;
    private Task _filterInputTurn = Task.CompletedTask;
    private FilterInputTurn? _pendingFilterInput;

    private Task YieldToQueuedFilterInputAsync()
    {
        // Share the ordinary Input turn, but bound native-pending starvation of that same
        // operation. Keep the captured await context and generation fences on every waiter.
        if (_pendingFilterInput is not { IsPending: true } turn)
        {
            var version = _refreshVersion;
            turn = new FilterInputTurn(Dispatcher.CurrentDispatcher);
            if (version != _refreshVersion)
            {
                turn.Cancel();
                return Task.CompletedTask;
            }
            _pendingFilterInput = turn;
            _filterInputTurn = turn.Task;
        }
        else turn.Renew();
        return _filterInputTurn;
    }

    private void CancelFilterInputTurn()
    {
        var previous = _pendingFilterInput;
        _pendingFilterInput = null;
        _filterInputTurn = Task.CompletedTask;
        previous?.Cancel();
    }

    internal sealed record HistoryRefreshObservation(int Generation, string Stage, ClipFilter Filter,
        string Source, string Direction, int PageNumber, long Timestamp);
    internal event Action<HistoryRefreshObservation>? HistoryRefreshObserved;

    private void ObserveHistory(int version, string stage, PagePosition position, ClipFilter filter, string source,
        int pageCount = 0)
    {
        if (FilterSwitchTiming.For(this) is { } timing)
        {
            // Only closed numeric stages and counts enter the passive capture. The legacy
            // observation (including Source) remains exclusively with its existing observers.
            FilterSwitchTimingStage? timingStage = stage switch
            {
                "Requested" => FilterSwitchTimingStage.Requested,
                "CacheHit" => FilterSwitchTimingStage.CacheHit,
                "QueryStarted" => FilterSwitchTimingStage.QueryStarted,
                "QueryCompleted" => FilterSwitchTimingStage.QueryCompleted,
                "SourcesCompleted" => FilterSwitchTimingStage.SourcesCompleted,
                "MetadataCompleted" => FilterSwitchTimingStage.MetadataCompleted,
                "ProjectionPrepared" => FilterSwitchTimingStage.ProjectionPrepared,
                "BuildStarted" => FilterSwitchTimingStage.BuildStarted,
                "BuildCompleted" => FilterSwitchTimingStage.BuildCompleted,
                "CommitStarted" => FilterSwitchTimingStage.CommitStarted,
                "CommitCompleted" => FilterSwitchTimingStage.CommitCompleted,
                "Published" => FilterSwitchTimingStage.Published,
                "Cancelled" => FilterSwitchTimingStage.Cancelled,
                "Failed" => FilterSwitchTimingStage.Failed,
                _ => null,
            };
            if (timingStage is { } closedStage)
                timing.Record(closedStage, filter, generation: version, count: pageCount,
                    detailCount: position.Basis?.PageNumber ?? 1);
        }
        HistoryRefreshObserved?.Invoke(new(version, stage, filter, source,
            position.Direction.ToString(), position.Basis?.PageNumber ?? 1, Stopwatch.GetTimestamp()));
    }

    private sealed record QueryScope(string Search, string? CollectionId, long Revision);
    private sealed record QueryContext(QueryScope Scope, string? Source);
    private sealed record SnapshotContext(QueryScope Scope, string Source,
        string Language, string Culture, string TimeZone, DateTime Day);
    private sealed record SnapshotMetadata(IReadOnlyList<ClipCollection> Collections, int Total,
        IReadOnlyDictionary<string, string> Names);
    private sealed record QuerySnapshot(HistoryPage Page, SnapshotMetadata Metadata, IReadOnlyList<string?>? SourceNames);
    private readonly record struct SnapshotSources(SourceOption[] Options, SourceOption? Selected);
    private sealed record SnapshotData(QuerySnapshot Query, ClipItemViewModel.PreparedItem[] Rows,
        SnapshotSources Sources, DateTime ValidUntil, TimeEntry[] Times, DateTime DisplayAt);
    private sealed record TimeEntry(string Id, long UpdatedAt, string Source, DateTime ValidUntil);
    private sealed record TimeRefresh(TimeEntry[] Times, List<(string Id, string Subtitle)> Updates,
        DateTime ValidUntil);
    private sealed record SnapshotBuild(List<ClipItemViewModel> Rows,
        Dictionary<string, ClipItemViewModel> ById, FilterSnapshot? Incremental,
        List<int> UpdateIndices,
        List<ClipItemViewModel> NewRows);
    private sealed record FilterSnapshot(ClipFilter Filter, SnapshotContext Context, ObservableCollection<ClipItemViewModel> Rows,
        ICollectionView View, Dictionary<string, ClipItemViewModel> ById, SnapshotSources Sources,
        SnapshotMetadata Metadata, DateTime ValidUntil, TimeEntry[] Times, DateTime DisplayAt,
        HistoryPage Page);

    public bool HasHistoryPages => _activeSnapshot is { Page: var page } && (page.HasPrev || page.HasNext);
    public int HistoryPageNumber => _activeSnapshot?.Page.PageNumber ?? 1;
    public bool HasPreviousHistoryPage => _activeSnapshot?.Page.HasPrev ?? false;
    public bool HasNextHistoryPage => _activeSnapshot?.Page.HasNext ?? false;
    public bool IsHistoryLoading => _refreshCts is not null;
    public bool CanInteractWithHistory => !IsHistoryLoading && _publishedHistoryVersion == _refreshVersion
        && _activeSnapshot is { } snapshot && snapshot.Filter == SelectedFilter
        && snapshot.Context.Source == SelectedSource && snapshot.Context.Scope.Search == SearchText
        && snapshot.Context.Scope.CollectionId == SelectedCollectionId
        && snapshot.Context.Scope.Revision == _dataRevision;

    private bool CanShowNewerHistoryPage() => CanNavigateHistory() && HasPreviousHistoryPage;
    private bool CanShowOlderHistoryPage() => CanNavigateHistory() && HasNextHistoryPage;
    private bool CanNavigateHistory() => _repository is IHistoryPageRepository && CanInteractWithHistory;

    [RelayCommand(CanExecute = nameof(CanShowNewerHistoryPage))]
    private Task ShowFirstHistoryPageAsync() => NavigateHistoryAsync(PageDirection.First);

    [RelayCommand(CanExecute = nameof(CanShowNewerHistoryPage))]
    private Task ShowNewerHistoryPageAsync() => NavigateHistoryAsync(PageDirection.Prev);

    [RelayCommand(CanExecute = nameof(CanShowOlderHistoryPage))]
    private Task ShowOlderHistoryPageAsync() => NavigateHistoryAsync(PageDirection.Next);

    [RelayCommand(CanExecute = nameof(CanShowOlderHistoryPage))]
    private Task ShowLastHistoryPageAsync() => NavigateHistoryAsync(PageDirection.Last);

    private Task NavigateHistoryAsync(PageDirection direction) => (direction switch
        {
            PageDirection.First or PageDirection.Prev => CanShowNewerHistoryPage(),
            PageDirection.Next or PageDirection.Last => CanShowOlderHistoryPage(),
            _ => false,
        })
        ? ObserveAsync(() => RefreshCoreAsync(debounce: false, invalidate: false,
                requestedPage: new PagePosition(direction, _activeSnapshot!.Page)),
            Volatile.Read(ref _refreshFailureEpoch))
        : Task.CompletedTask;

    private void NotifyHistoryEmptyState(int version)
    {
        // Empty-to-empty transitions leave IsEmpty unchanged. Publish the copy before showing it.
        OnPropertyChanged(nameof(HistoryEmptyText));
        if (version != _refreshVersion) return;
        OnPropertyChanged(nameof(ShowHistoryEmptyHints));
        if (version != _refreshVersion) return;
        OnPropertyChanged(nameof(IsHistoryEmptyStateVisible));
    }

    private static readonly PropertyChangedEventArgs[] HistoryPageChanges =
    [
        new(nameof(IsHistoryLoading)), new(nameof(CanInteractWithHistory)), new(nameof(HistoryPageNumber)),
        new(nameof(HasPreviousHistoryPage)), new(nameof(HasNextHistoryPage)), new(nameof(HasHistoryPages))
    ];

    private void NotifyHistoryPageCommands()
    {
        var version = _refreshVersion;
        if (IsEmpty) NotifyHistoryEmptyState(version);
        if (version != _refreshVersion) return;
        foreach (var property in HistoryPageChanges)
        {
            OnPropertyChanged(property);
            if (version != _refreshVersion) return;
        }
        PasteSelectedCommand.NotifyCanExecuteChanged();
        if (version != _refreshVersion) return;
        ShowFirstHistoryPageCommand.NotifyCanExecuteChanged();
        if (version != _refreshVersion) return;
        ShowNewerHistoryPageCommand.NotifyCanExecuteChanged();
        if (version != _refreshVersion) return;
        ShowOlderHistoryPageCommand.NotifyCanExecuteChanged();
        if (version != _refreshVersion) return;
        ShowLastHistoryPageCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Fence every outstanding result when the panel hides or exits, including ignoring providers.</summary>
    public void CancelHistoryRefresh()
    {
        _sourceIntent++;
        _filterIntent++;
        Interlocked.Increment(ref _refreshVersion);
        var previous = _refreshCts;
        _refreshCts = null;
        CancelFilterInputTurn();
        try { previous?.Cancel(); }
        catch (ObjectDisposedException) { /* Aborting the old turn completed its refresh inline. */ }
        // Preserve pending data invalidation for the next show, but do not schedule hidden work.
        _initialLoad?.TrySetResult();
        NotifyHistoryPageCommands();
    }

    /// <summary>Showing an unchanged panel is not a data mutation. Captures/settings use the hard refresh.</summary>
    public void RefreshVisibleInBackground()
    {
        if (!_hasVisibleRefresh)
        {
            // Hidden startup/capture errors were log-only. Give the first visible request its
            // own reporting opportunity, then retain once-per-streak behavior on later shows.
            _hasVisibleRefresh = true;
            Interlocked.Increment(ref _refreshFailureEpoch);
            Volatile.Write(ref _refreshFailureReported, 0);
        }
        FireAndForget(() => RefreshCoreAsync(debounce: false, invalidate: false));
    }

    private async Task RefreshCoreAsync(bool debounce, bool invalidate, CancellationToken cancellationToken = default,
        PagePosition? requestedPage = null, bool notifyFilterChanged = false, bool yieldToInput = false)
    {
        var version = Interlocked.Increment(ref _refreshVersion);
        var previous = _refreshCts;
        using var refresh = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _refreshCts = refresh;
        var token = refresh.Token;
        var observedFilter = SelectedFilter;
        var observedSource = SelectedSource;
        var observedPosition = requestedPage ?? FirstPage;
        try
        {
            if (FilterSwitchTiming.For(this) is { } timing)
                timing.Record(FilterSwitchTimingStage.RefreshEntered, observedFilter, generation: version);
            if (invalidate || _refreshPending)
            {
                // Consume data changes before observers or cancellation callbacks can reenter.
                // Captures arriving after this point request one more pass.
                _refreshPending = false;
                _dataRevision++;
                _snapshots.Clear();
                _querySnapshots.Clear();
                _metadataCache = null;
                _knownHistoryStamp = null;
            }
            try
            {
                // The new generation already fences old rows. Notify the chip before a
                // cancellation callback can hide the panel or synchronously publish a cache hit.
                if (notifyFilterChanged) OnPropertyChanged(nameof(SelectedFilter));
            }
            finally
            {
                try { previous?.Cancel(); }
                catch (ObjectDisposedException) { /* A reentrant observer let the previous refresh finish. */ }
            }
            if (version != _refreshVersion) return;
            var filter = SelectedFilter;
            var pageRepository = _repository as IHistoryPageRepository;
            var scope = new QueryScope(SearchText, SelectedCollectionId, _dataRevision);
            var position = _activeSnapshot is { } active && active.Filter == filter
                && active.Context.Scope == scope && active.Context.Source == SelectedSource
                ? requestedPage ?? new PagePosition(PageDirection.Current, active.Page) : FirstPage;
            observedPosition = position;
            var relative = position.Direction is PageDirection.Prev or PageDirection.Next;
            var slot = position.Direction switch
            {
                PageDirection.Last => PageSlot.Last,
                PageDirection.Prev or PageDirection.Next => PageSlot.Relative,
                PageDirection.Current when position.Basis is { PageNumber: > 1, HasNext: false } => PageSlot.Last,
                PageDirection.Current when position.Basis is { PageNumber: > 1 } => PageSlot.Relative,
                _ => PageSlot.First,
            };
            var key = new SnapshotKey(filter, slot);
            var display = new ClipItemViewModel.DisplayContext(DateTimeOffset.Now, TimeZoneInfo.Local);
            var context = new SnapshotContext(scope, SelectedSource,
                display.Language, display.Culture.Name, display.TimeZone.Id, display.Now.Date);
            var queryContext = new QueryContext(scope, pageRepository is null ? null : context.Source);
            ObserveHistory(version, "Requested", position, filter, context.Source);
            if (version != _refreshVersion) CheckCurrent();
            if (_queryContext != queryContext)
            {
                _querySnapshots.Clear();
                if (_queryContext?.Scope != scope) _historySources.Clear();
                _queryContext = queryContext;
            }
            if (_snapshotContext != context)
            {
                _snapshots.Clear();
                _publishedMetadata = null;
                _snapshotContext = context;
            }
            // Fresh cached page work needs no busy visual transition. Chip input may still
            // yield one shared Input turn while its live VM fence rejects the previous rows.
            var synchronousCacheHit = !debounce && !relative
                && _snapshots.TryGetValue(key, out var ready) && ready.Context == context
                && display.UtcNow < ready.ValidUntil && display.UtcNow >= ready.DisplayAt;
            if (!synchronousCacheHit) NotifyHistoryPageCommands();
            // Even a warm chip can yield a dispatcher turn with the previous empty page still bound.
            else if (IsEmpty) NotifyHistoryEmptyState(version);
            CheckCurrent();
            if (!yieldToInput)
            {
                CancelFilterInputTurn();
                CheckCurrent();
            }
            if (yieldToInput)
            {
                var yieldTiming = FilterSwitchTiming.For(this);
                var yieldStarted = yieldTiming?.Now() ?? 0;
                yieldTiming?.Record(FilterSwitchTimingStage.YieldPosted, filter, generation: version);
                await YieldToQueuedFilterInputAsync().ConfigureAwait(true);
                yieldTiming?.Record(FilterSwitchTimingStage.YieldResumed, filter, generation: version,
                    durationTicks: yieldTiming.DurationSince(yieldStarted));
                CheckCurrent();
            }
            if (debounce) await Task.Delay(120, token).ConfigureAwait(true);
            CheckCurrent();
            if (!relative && _snapshots.TryGetValue(key, out var cached) && cached.Context == context)
            {
                if (display.UtcNow >= cached.ValidUntil || display.UtcNow < cached.DisplayAt)
                {
                    // A relative-time tick changes text, not membership, grouping or thumbnails.
                    // Compute only expired labels off-thread and keep the retained type view.
                    var times = await Task.Run(() => PrepareTimes(cached, display, token), token).ConfigureAwait(true);
                    CheckCurrent();
                    foreach (var (id, subtitle) in times.Updates)
                    {
                        cached.ById[id].UpdateSubtitle(subtitle);
                        CheckCommitCurrent();
                    }
                    cached = cached with { Times = times.Times, ValidUntil = times.ValidUntil, DisplayAt = display.UtcNow };
                    _snapshots[key] = cached;
                }
                ObserveHistory(version, "CacheHit", position, filter, context.Source, cached.Rows.Count);
                CheckCurrent();
                PublishSnapshot(cached, version);
                if (version == Volatile.Read(ref _refreshVersion))
                    Volatile.Write(ref _refreshFailureReported, 0);
                return;
            }

            SnapshotData data;
            if (!relative && _querySnapshots.TryGetValue(key, out var queried))
            {
                // Time, time zone and language only invalidate display projection, not SQL.
                data = await Task.Run(() => PrepareSnapshot(queried, context, display, token), token).ConfigureAwait(true);
            }
            else
            {
                var metadata = _metadataCache;
                var sourceNames = _historySources.GetValueOrDefault(filter);
                // Keep an ignoring provider's slot until it finishes; superseded waiters never query.
                var gateTiming = FilterSwitchTiming.For(this);
                var gateStarted = gateTiming?.Now() ?? 0;
                gateTiming?.Record(FilterSwitchTimingStage.QueryGateEntered, filter, generation: version);
                await _queryGate.WaitAsync(token).ConfigureAwait(true);
                try
                {
                    gateTiming?.Record(FilterSwitchTimingStage.QueryGateAcquired, filter, generation: version,
                        durationTicks: gateTiming.DurationSince(gateStarted));
                    CheckCurrent();
                    data = await Task.Run(async () =>
                    {
                        ObserveHistory(version, "QueryStarted", position, filter, context.Source);
                        var request = new HistoryPageRequest(filter, scope.Search, scope.CollectionId,
                            context.Source, HistoryPageSize, position.Basis?.DataStamp, position.Basis?.PageNumber ?? 1);
                        var result = pageRepository is null
                            ? new HistoryPage(await _repository.QueryAsync(filter, scope.Search, scope.CollectionId,
                                LegacyHistoryQueryLimit, token).ConfigureAwait(false), null)
                            : position.Direction switch
                            {
                                PageDirection.Next => await pageRepository.NextAsync(request, position.Basis!.LastCursor!.Value, token).ConfigureAwait(false),
                                PageDirection.Prev => await pageRepository.PrevAsync(request, position.Basis!.FirstCursor!.Value, token).ConfigureAwait(false),
                                PageDirection.Last => await pageRepository.LastAsync(request, token).ConfigureAwait(false),
                                _ => await pageRepository.FirstAsync(request, token).ConfigureAwait(false),
                            };
                        ObserveHistory(version, "QueryCompleted", position, filter, context.Source, result.Items.Count);
                        var availableSources = sourceNames;
                        if (pageRepository is not null && availableSources is null)
                        {
                            // A complete, unfiltered first page already contains every source.
                            availableSources = !result.HasPrev && !result.HasNext && context.Source == SourceAllId
                                ? result.Items.Select(item => item.SourceApp).Distinct(StringComparer.Ordinal).ToArray()
                                : await pageRepository.GetHistorySourcesAsync(filter, scope.Search, scope.CollectionId, token)
                                    .ConfigureAwait(false);
                        }
                        ObserveHistory(version, "SourcesCompleted", position, filter, context.Source, result.Items.Count);
                        var currentMetadata = metadata;
                        if (currentMetadata is null)
                        {
                            var collections = await _repository.GetCollectionsAsync(token).ConfigureAwait(false);
                            var total = await _repository.CountAsync(token).ConfigureAwait(false);
                            currentMetadata = new SnapshotMetadata(collections, total,
                                collections.ToDictionary(item => item.Id, item => item.Name, StringComparer.Ordinal));
                        }
                        ObserveHistory(version, "MetadataCompleted", position, filter, context.Source, result.Items.Count);
                        var prepared = PrepareSnapshot(new QuerySnapshot(result, currentMetadata, availableSources),
                            context, display, token);
                        ObserveHistory(version, "ProjectionPrepared", position, filter, context.Source, prepared.Rows.Length);
                        return prepared;
                    }, token).ConfigureAwait(true);
                }
                finally { _queryGate.Release(); }
            }
            CheckCurrent();
            if (data.Query.Page.DataStamp is { } stamp && _knownHistoryStamp is { } known && stamp != known)
            {
                // A cold scope detected an external write or store replacement. Retire every
                // old first-page cache before publishing, including the other types.
                await RefreshCoreAsync(debounce: false, invalidate: true, cancellationToken).ConfigureAwait(true);
                return;
            }
            _knownHistoryStamp = data.Query.Page.DataStamp;
            _metadataCache = data.Query.Metadata;
            if (slot == PageSlot.First) _querySnapshots[key] = data.Query;
            if (data.Query.SourceNames is { } names) _historySources[filter] = names;
            ObserveHistory(version, "BuildStarted", position, filter, context.Source, data.Rows.Length);
            var build = await BuildSnapshotAsync(filter, data, CheckCurrent, version).ConfigureAwait(true);
            ObserveHistory(version, "BuildCompleted", position, filter, context.Source, build.Rows.Count);
            CheckCurrent();
            // External cancellation cannot split this synchronous commit, but row/collection
            // notifications can reenter with a newer request even within one Dispatcher turn.
            ObserveHistory(version, "CommitStarted", position, filter, context.Source, build.Rows.Count);
            CheckCurrent();
            var snapshot = CommitSnapshot(filter, context, data, build, CheckCommitCurrent);
            ObserveHistory(version, "CommitCompleted", position, filter, context.Source, snapshot.Rows.Count);
            CheckCurrent();
            // Never retain a chain of deep pages. First pages survive navigation and type
            // switching; all non-first entries share the single active-page budget.
            foreach (var stale in _snapshots.Keys.Where(entry => entry.Slot != PageSlot.First).ToArray())
                _snapshots.Remove(stale);
            foreach (var stale in _querySnapshots.Keys.Where(entry => entry.Slot != PageSlot.First && entry != key).ToArray())
                _querySnapshots.Remove(stale);
            var resultKey = new SnapshotKey(filter, snapshot.Page.PageNumber == 1 ? PageSlot.First
                : snapshot.Page.HasNext ? PageSlot.Relative : PageSlot.Last);
            _querySnapshots.Remove(key);
            _snapshots[resultKey] = snapshot;
            _querySnapshots[resultKey] = data.Query;
            PublishSnapshot(snapshot, version, pruneRows: true);
            if (version == Volatile.Read(ref _refreshVersion))
                Volatile.Write(ref _refreshFailureReported, 0);

            void CheckCurrent()
            {
                cancellationToken.ThrowIfCancellationRequested();
                token.ThrowIfCancellationRequested();
                CheckCommitCurrent();
            }

            void CheckCommitCurrent()
            {
                if (version != _refreshVersion || _snapshotContext != context)
                    throw new OperationCanceledException(token);
            }
        }
        catch (HistoryPageStaleException) when (version == _refreshVersion && !cancellationToken.IsCancellationRequested)
        {
            // The repository checked the relative cursor inside its own short read snapshot.
            // Do not stitch a new revision onto old page numbers or a cached first page.
            await RefreshCoreAsync(debounce: false, invalidate: true, cancellationToken).ConfigureAwait(true);
        }
        catch (Exception) when (version != _refreshVersion && !cancellationToken.IsCancellationRequested)
        {
            // A result, error or half-built unpublished snapshot from an old request is obsolete.
            ObserveHistory(version, "Cancelled", observedPosition, observedFilter, observedSource);
        }
        catch (OperationCanceledException)
        {
            ObserveHistory(version, "Cancelled", observedPosition, observedFilter, observedSource);
            throw;
        }
        catch
        {
            ObserveHistory(version, "Failed", observedPosition, observedFilter, observedSource);
            throw;
        }
        finally
        {
            if (ReferenceEquals(_refreshCts, refresh))
            {
                _refreshCts = null;
                // First load can show this result even while captures keep the follow-up dirty.
                _initialLoad?.TrySetResult();
                if (_refreshPending) FireAndForget(() => RefreshAsync());
                else NotifyHistoryPageCommands();
            }
        }
    }

    private static SnapshotData PrepareSnapshot(QuerySnapshot query, SnapshotContext context,
        ClipItemViewModel.DisplayContext display, CancellationToken token)
    {
        var models = query.Page.Items;
        var capacity = models.Count;
        var rows = capacity == 0 ? [] : new ClipItemViewModel.PreparedItem[capacity];
        var times = capacity == 0 ? [] : new TimeEntry[capacity];
        var count = 0;
        var sources = new Dictionary<string, SourceOption>(StringComparer.OrdinalIgnoreCase);
        (string? Raw, string Id, string Label)? previousSource = null;
        var formatter = new ClipItemViewModel.RowFormatter(display);
        var validUntil = display.NextDayUtc;
        if (query.SourceNames is { } names)
        {
            foreach (var name in names)
            {
                token.ThrowIfCancellationRequested();
                AddSource(name);
            }
        }
        foreach (var model in models)
        {
            token.ThrowIfCancellationRequested();
            var source = AddSource(model.SourceApp);
            if (!string.IsNullOrEmpty(context.Source) && context.Source != SourceAllId
                && !string.Equals(source.Id, context.Source, StringComparison.OrdinalIgnoreCase)) continue;
            var copy = model.Clone();
            var prepared = formatter.Prepare(copy, source.Label,
                copy.CollectionId is { } folder ? query.Metadata.Names.GetValueOrDefault(folder) : null);
            rows[count] = prepared;
            times[count] = new TimeEntry(copy.Id, copy.UpdatedAt, source.Label, prepared.ValidUntil);
            count++;
            if (prepared.ValidUntil < validUntil) validUntil = prepared.ValidUntil;
        }
        if (count != capacity)
        {
            rows = count == 0 ? [] : rows[..count];
            times = count == 0 ? [] : times[..count];
        }
        var options = sources.Values.OrderBy(option => option.Label, StringComparer.Create(display.Culture, true))
            .Prepend(new SourceOption(SourceAllId, display.SourceAll)).ToArray();
        var selected = context.Source == SourceAllId ? options[0] : sources.GetValueOrDefault(context.Source);
        var choices = new SnapshotSources(options, selected?.Id == context.Source ? selected : null);
        return new SnapshotData(query, rows, choices, validUntil, times, display.UtcNow);

        (string Id, string Label) AddSource(string? storedName)
        {
            if (previousSource is { } previous && previous.Raw == storedName) return (previous.Id, previous.Label);
            var name = HistorySource.NormalizeName(storedName);
            var identity = HistorySource.IdentityOfName(name);
            sources.TryGetValue(identity, out var option);
            var label = FormatSourceName(name, display.SourceUnknown, option?.Label);
            if (option is null) sources.Add(identity, new SourceOption(identity, label));
            previousSource = (storedName, identity, label);
            return (identity, label);
        }
    }

    private static TimeRefresh PrepareTimes(FilterSnapshot snapshot,
        ClipItemViewModel.DisplayContext display, CancellationToken token)
    {
        var times = (TimeEntry[])snapshot.Times.Clone();
        var updates = new List<(string, string)>();
        var formatter = new ClipItemViewModel.RowFormatter(display);
        var validUntil = display.NextDayUtc;
        for (var index = 0; index < times.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var entry = times[index];
            if (display.UtcNow >= entry.ValidUntil || display.UtcNow < snapshot.DisplayAt)
            {
                var subtitle = formatter.Subtitle(entry.UpdatedAt, entry.Source, out var deadline, out _);
                updates.Add((entry.Id, subtitle));
                entry = entry with { ValidUntil = deadline };
                times[index] = entry;
            }
            if (entry.ValidUntil < validUntil) validUntil = entry.ValidUntil;
        }
        return new TimeRefresh(times, updates, validUntil);
    }

    private static bool CanReuseRows(FilterSnapshot old, SnapshotData data, List<ClipItemViewModel> desired,
        Dictionary<string, ClipItemViewModel> byId)
    {
        const int maxIncrementalChanges = 32;
        if (old.Rows.Count != old.ById.Count || Math.Abs(old.Rows.Count - desired.Count) > maxIncrementalChanges)
            return false;
        var previous = 0;
        var changes = 0;
        for (var index = 0; index < desired.Count; index++)
        {
            var row = desired[index];
            if (previous == old.Rows.Count || !ReferenceEquals(old.Rows[previous], row))
            {
                if (!old.ById.ContainsKey(row.Id))
                {
                    if (++changes > maxIncrementalChanges) return false;
                    continue;
                }
                while (previous < old.Rows.Count && !byId.ContainsKey(old.Rows[previous].Id))
                {
                    if (++changes > maxIncrementalChanges) return false;
                    previous++;
                }
                if (previous == old.Rows.Count || !ReferenceEquals(old.Rows[previous], row)) return false;
            }
            if (row.NeedsRegroup(data.Rows[index])) return false;
            previous++;
        }
        return changes + old.Rows.Count - previous <= maxIncrementalChanges;
    }

    private async Task<SnapshotBuild> BuildSnapshotAsync(ClipFilter filter, SnapshotData data,
        Action checkCurrent, int generation)
    {
        var byId = new Dictionary<string, ClipItemViewModel>(data.Rows.Length, StringComparer.Ordinal);
        var desired = new List<ClipItemViewModel>(data.Rows.Length);
        var updateIndices = new List<int>();
        var newRows = new List<ClipItemViewModel>();
        var batch = Stopwatch.StartNew();
        foreach (var prepared in data.Rows)
        {
            checkCurrent();
            if (_rowCache.TryGetValue(prepared.Model.Id, out var row)) updateIndices.Add(desired.Count);
            else
            {
                row = new ClipItemViewModel(prepared, _imagePreviewMode);
                newRows.Add(row);
            }
            desired.Add(row);
            byId.Add(row.Id, row);
            // Only private staging is touched between yields; current rows and thumbnail tokens
            // remain unchanged until the last request wins the commit boundary below.
            // Input-priority continuations let queued input run without waiting for it to drain.
            if (batch.Elapsed.TotalMilliseconds >= 4)
            {
                var yieldTiming = FilterSwitchTiming.For(this);
                var yieldStarted = yieldTiming?.Now() ?? 0;
                yieldTiming?.Record(FilterSwitchTimingStage.YieldPosted, filter, generation: generation,
                    count: desired.Count);
                await Dispatcher.Yield(DispatcherPriority.Input);
                yieldTiming?.Record(FilterSwitchTimingStage.YieldResumed, filter, generation: generation,
                    durationTicks: yieldTiming.DurationSince(yieldStarted), count: desired.Count);
                checkCurrent();
                batch.Restart();
            }
        }
        checkCurrent();
        var old = _activeViewReusable ? _activeSnapshot : null;
        var incremental = old is not null && old.Filter == filter && old.Page.PageNumber == data.Query.Page.PageNumber
            && CanReuseRows(old, data, desired, byId);
        return new SnapshotBuild(desired, byId, incremental ? old : null, updateIndices, newRows);
    }

    private FilterSnapshot CommitSnapshot(ClipFilter filter, SnapshotContext context,
        SnapshotData data, SnapshotBuild build, Action checkCurrent)
    {
        _activeViewReusable = false;
        try
        {
            foreach (var index in build.UpdateIndices)
            {
                var row = build.Rows[index];
                row.Update(data.Rows[index]);
                checkCurrent();
                row.SetImagePreviewMode(_imagePreviewMode);
                checkCurrent();
            }
            foreach (var row in build.NewRows)
            {
                row.SetImagePreviewMode(_imagePreviewMode);
                checkCurrent();
            }

            ObservableCollection<ClipItemViewModel> rows;
            ICollectionView view;
            if (build.Incremental is { } old)
            {
                rows = old.Rows;
                view = old.View;
                foreach (var stale in rows.Where(row => !build.ById.ContainsKey(row.Id)).ToArray())
                {
                    rows.Remove(stale);
                    checkCurrent();
                }
                for (var index = 0; index < build.Rows.Count; index++)
                {
                    if (index < rows.Count && ReferenceEquals(rows[index], build.Rows[index])) continue;
                    rows.Insert(index, build.Rows[index]);
                    checkCurrent();
                }
            }
            else
            {
                // Per-item Add to an already-grouped view is quadratic in WPF. Populate privately,
                // then group once; this synchronous commit is included in UI occupancy measurements.
                rows = new ObservableCollection<ClipItemViewModel>(build.Rows);
                view = new ListCollectionView(rows);
                view.GroupDescriptions.Add(new HistoryGroupDescription());
            }
            checkCurrent();
            // Do not let an obsolete observable commit repopulate the new context's row cache.
            foreach (var row in build.NewRows) _rowCache.Add(row.Id, row);
            return new FilterSnapshot(filter, context, rows, view, build.ById,
                data.Sources, data.Query.Metadata, data.ValidUntil, data.Times, data.DisplayAt,
                data.Query.Page);
        }
        catch
        {
            // Only these rows belong to abandoned staging. Shared rows may already be retained
            // by the nested publication and must keep their existing thumbnail lifetime.
            foreach (var row in build.NewRows) row.CancelPendingThumbnail();
            throw;
        }
    }

    private void UpdateSnapshotSources(SnapshotSources sources, int version)
    {
        var available = sources.Options;
        var selected = sources.Selected ?? SelectedSourceOption;
        var extra = sources.Selected is null ? selected : null;
        if (_sources.Count != available.Length + (extra is null ? 0 : 1)
            || !_sources.SequenceEqual(extra is null ? available : available.Append(extra)))
        {
            if (_sources.Count != 0)
            {
                _sourceDuringReset = IsSourceFiltered ? extra ?? SelectedSourceOption : null;
                _sources.ResetTo([]);
                if (version != _refreshVersion) return;
            }
            _sourceDuringReset = null;
            _sources.ResetTo(available, extra);
        }
        if (version == _refreshVersion) NotifySelectedSourceLabel(selected);
    }

    private bool RetainsRows(ObservableCollection<ClipItemViewModel> rows)
    {
        foreach (var cached in _snapshots.Values)
            if (ReferenceEquals(cached.Rows, rows)) return true;
        return false;
    }

    private bool IsUnretainedRow(string id)
    {
        foreach (var cached in _snapshots.Values)
            if (cached.ById.ContainsKey(id)) return false;
        return true;
    }

    internal ClipItemViewModel? FindCurrentItem(string id)
        => _activeSnapshot?.ById.GetValueOrDefault(id);

    private void PublishSnapshot(FilterSnapshot snapshot, int version, bool pruneRows = false)
    {
        var timing = FilterSwitchTiming.For(this);
        var started = timing?.Now() ?? 0;
        timing?.Record(FilterSwitchTimingStage.PublishEntered, snapshot.Filter, generation: version,
            count: snapshot.Rows.Count);
        try
        {
            if (!ReferenceEquals(_publishedMetadata, snapshot.Metadata))
            {
                UpdateCollectionOptions(snapshot.Metadata.Collections, snapshot.Metadata.Total, version);
                if (version != _refreshVersion) return;
                _publishedMetadata = snapshot.Metadata;
            }
            UpdateSnapshotSources(snapshot.Sources, version);
            if (version != _refreshVersion) return;
            var previous = _items;
            var swapped = !ReferenceEquals(previous, snapshot.Rows);
            // Both backing references change before either notification; consumers never see new
            // Items paired with an old ItemsView. A cached view is not refreshed or reset on return.
            _items = snapshot.Rows;
            if (_publishedMatchCount != CollectionMatchCount)
            {
                _publishedMatchCount = CollectionMatchCount;
                _matchCountPending = _matchTooltipPending = true;
            }
            _itemsViewNotificationPending |= !ReferenceEquals(ItemsView, snapshot.View);
            ItemsView = snapshot.View;
            _activeSnapshot = snapshot;
            _activeViewReusable = true;
            // A same-collection publication can still replace row content. Notify its consumers so
            // hover and delayed menus cannot outlive that model revision; no collection Reset occurs.
            OnPropertyChanged(nameof(Items));
            if (version != _refreshVersion) return;
            if (_itemsViewNotificationPending)
            {
                _itemsViewNotificationPending = false;
                OnPropertyChanged(nameof(ItemsView));
                if (version != _refreshVersion) return;
            }
            // Every notification can synchronously publish a newer request, even in this one turn.
            if (SetPublishedValue(version, ref _isEmpty, Items.Count == 0, nameof(IsEmpty)))
                NotifyHistoryEmptyState(_refreshVersion);
            if (version != _refreshVersion) return;
            var count = SelectedCollectionId is null ? L.Format("History.Count", Items.Count)
                : L.Format("Favorites.Matches", Items.Count) + " · " + L.Format("Favorites.Total", CollectionTotalCount);
            if (HasHistoryPages) count = L.Format("History.PageCount", snapshot.Page.PageNumber, count);
            SetPublishedValue(version, ref _countText, count, nameof(CountText));
            if (version != _refreshVersion) return;
            if (_matchCountPending)
            {
                _matchCountPending = false;
                OnPropertyChanged(nameof(CollectionMatchCount));
                if (version != _refreshVersion) return;
            }
            if (_matchTooltipPending)
            {
                NotifyCollectionTooltip();
                if (version != _refreshVersion) return;
            }
            SetPublishedValue(version, ref _hotkeyText, _settings().Hotkey, nameof(HotkeyText));
            if (version != _refreshVersion) return;
            var selected = SelectedItem is { } current ? snapshot.ById.GetValueOrDefault(current.Id) : null;
            SetPublishedValue(version, ref _selectedItem, selected, nameof(SelectedItem));
            if (version != _refreshVersion) return;
            // Only discarded collections are cleared. Retained type snapshots keep their identity,
            // thumbnails, grouping and subscriptions, and warm switching sends no collection events.
            if (swapped && !RetainsRows(previous)) previous.Clear();
            if (version != _refreshVersion) return;
            if (pruneRows)
            {
                foreach (var id in _rowCache.Keys.Where(IsUnretainedRow).ToArray())
                {
                    _rowCache[id].CancelPendingThumbnail();
                    if (version != _refreshVersion) return;
                    _rowCache.Remove(id);
                }
            }
            if (version != _refreshVersion) return;
            _publishedHistoryVersion = version;
            ObserveHistory(version, "Published", new PagePosition(PageDirection.Current, snapshot.Page), snapshot.Filter,
                snapshot.Context.Source, snapshot.Rows.Count);
        }
        finally
        {
            timing?.Record(FilterSwitchTimingStage.PublishExited, snapshot.Filter, generation: version,
                durationTicks: timing.DurationSince(started), count: snapshot.Rows.Count);
        }
    }
}
