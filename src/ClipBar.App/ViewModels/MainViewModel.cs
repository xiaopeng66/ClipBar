using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.ComponentModel;
using System.Windows.Data;
using ClipBar.App.Services;
using ClipBar.App.Localization;
using ClipBar.Core.Clipboard;
using ClipBar.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipBar.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly IClipRepository _repository;
    private readonly Func<AppSettings> _settings;
    private readonly Action<ClipItem> _pasteRequested;
    private readonly Action _settingsRequested;
    private readonly Action<Exception> _refreshFailed;
    private readonly Action<Exception> _mutationFailed;
    private readonly Action<string> _log;
    private readonly ImageReleaseCoordinator _images;
    private readonly SemaphoreSlim _mutationGate = new(1, 1);
    private readonly SemaphoreSlim _queryGate = new(1, 1);
    private HistoryItems _items = [];
    private CancellationTokenSource? _refreshCts;
    private bool _refreshPending;
    private int _refreshVersion;

    private int _refreshFailureReported;
    private int _refreshFailureEpoch;
    private bool _hasVisibleRefresh;

    public MainViewModel(
        IClipRepository repository,
        Func<AppSettings> settings,
        Action<ClipItem> pasteRequested,
        Action settingsRequested,
        Action<Exception>? refreshFailed = null,
        Action<Exception>? mutationFailed = null,
        IImageTrashOperations? imageTrash = null,
        Action<string>? log = null)
    {
        _repository = repository;
        _settings = settings;
        _pasteRequested = pasteRequested;
        _settingsRequested = settingsRequested;
        _refreshFailed = refreshFailed ?? (_ => { });
        _mutationFailed = mutationFailed ?? (_ => { });
        _images = imageTrash is null ? ImageReleaseCoordinator.For(repository) : new ImageReleaseCoordinator(repository, imageTrash);
        _log = log ?? AppLog.Write;
        _hotkeyText = settings().Hotkey;

        ItemsView = CollectionViewSource.GetDefaultView(Items);
        ItemsView.GroupDescriptions.Add(new HistoryGroupDescription());
    }

    public ObservableCollection<ClipItemViewModel> Items => _items;

    internal event EventHandler? HistoryChanged;

    private sealed class HistoryItems : ObservableCollection<ClipItemViewModel>
    {
        public HistoryItems() { }
        public HistoryItems(IEnumerable<ClipItemViewModel> rows) : base(rows) { }

        public void ReplaceAll(IReadOnlyList<ClipItemViewModel> rows)
        {
            CheckReentrancy();
            Items.Clear();
            foreach (var row in rows)
            {
                Items.Add(row);
            }

            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            // WPF's grouped ListCollectionView supports Reset, not range Add/Remove events.
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }

    /// <summary>
    /// Image preview size from 设置. Pushed into every row so its layout is decided in the view
    /// model (plain boolean bindings) instead of by a MultiBinding that has to reach the window
    /// from inside the item template.
    /// </summary>
    private string _imagePreviewMode = "Large";

    /// <summary>Applies a new preview size to the existing rows; new rows pick it up as they appear.
    /// The value goes through the same canonical mapping as settings, so a raw legacy value
    /// ("Thumbnail") cannot split the window, the rows and the converter onto two mappings (G-24).</summary>
    public void SetImagePreviewMode(string mode)
    {
        _imagePreviewMode = ClipBar.Core.Models.AppSettings.CanonicalImagePreview(mode);

        // Retained type views share these rows. Updating the cache also applies settings to
        // types that are not currently visible; in-flight commits read the current mode.
        foreach (var item in _rowCache.Values)
        {
            item.SetImagePreviewMode(_imagePreviewMode);
        }
        foreach (var item in Items)
        {
            item.SetImagePreviewMode(_imagePreviewMode);
        }
    }

    public ObservableCollection<FilterOption> Filters { get; } =
    [
        new(L.Get("History.Filter.All"), ClipFilter.All),
        new(L.Get("History.Filter.Text"), ClipFilter.Text),
        new(L.Get("History.Filter.Image"), ClipFilter.Image),
        new(L.Get("History.Filter.Files"), ClipFilter.Files),
    ];

    public const string SourceAllId = HistorySource.All;
    public const string SourceUnknownId = HistorySource.Unknown;

    /// <summary>Display labels never participate in source-filter identity.</summary>
    public ObservableCollection<SourceOption> SourceOptions { get; } = [new(SourceAllId, L.Get("Source.All"))];

    [ObservableProperty]
    private string _selectedSource = SourceAllId;

    private bool _updatingSources;

    public bool IsSourceFiltered => !string.IsNullOrEmpty(SelectedSource) && SelectedSource != SourceAllId;

    public string SelectedSourceLabel => SourceOptions.FirstOrDefault(option => option.Id == SelectedSource)?.Label
        ?? SourceLabelForIdentity(SelectedSource);

    partial void OnSelectedSourceChanged(string value)
    {
        OnPropertyChanged(nameof(IsSourceFiltered));
        OnPropertyChanged(nameof(SelectedSourceLabel));
        if (!_updatingSources) FireAndForget(() => RefreshCoreAsync(debounce: false, invalidate: false));
    }

    public static string SourceIdentity(ClipItem item) => HistorySource.GetIdentity(item.SourceApp);

    /// <summary>Source-app display name, matching the subtitle's capitalisation.</summary>
    public static string SourceDisplayName(ClipItem item)
        => FormatSourceName(HistorySource.NormalizeName(item.SourceApp), L.Get("Source.Unknown"));

    private static string FormatSourceName(string? name, string unknown)
        => name is null ? unknown : char.ToUpperInvariant(name[0]) + name[1..];

    private static string SourceLabelForIdentity(string? id)
        => string.IsNullOrEmpty(id) || id == SourceAllId ? L.Get("Source.All")
            : id == SourceUnknownId ? L.Get("Source.Unknown")
            : id.StartsWith("app:", StringComparison.Ordinal) ? id[4..] : id;

    public static bool MatchesSourceFilter(ClipItem item, string? selected)
        => string.IsNullOrEmpty(selected) || selected == SourceAllId
            || string.Equals(SourceIdentity(item), selected, StringComparison.OrdinalIgnoreCase);

    public ObservableCollection<CollectionOption> CollectionOptions { get; } = [new(null, L.Get("Favorites.All"), 0)];

    [ObservableProperty]
    private string? _selectedCollectionId;

    [ObservableProperty]
    private int _collectionTotalCount;

    public int CollectionMatchCount => Items.Count;
    public bool IsCollectionFiltered => SelectedCollectionId is not null;
    public string SelectedCollectionLabel => CollectionOptions.FirstOrDefault(option => option.Id == SelectedCollectionId)?.Label
        ?? L.Get("Favorites.All");
    public string CollectionFilterTooltip => L.Format("Favorites.FilterTooltip", SelectedCollectionLabel, CollectionTotalCount, CollectionMatchCount);

    internal IClipRepository Repository => _repository;

    partial void OnSelectedCollectionIdChanged(string? value)
    {
        OnPropertyChanged(nameof(IsCollectionFiltered));
        OnPropertyChanged(nameof(SelectedCollectionLabel));
        OnPropertyChanged(nameof(CollectionFilterTooltip));
        FireAndForget(() => RefreshCoreAsync(debounce: false, invalidate: false));
    }

    partial void OnCollectionTotalCountChanged(int value) => OnPropertyChanged(nameof(CollectionFilterTooltip));

    private void UpdateCollectionOptions(IReadOnlyList<ClipCollection> collections, int total)
    {
        var desired = new List<CollectionOption> { new(null, L.Get("Favorites.All"), total) };
        desired.AddRange(collections.Select(collection => new CollectionOption(collection.Id, collection.Name, collection.ItemCount)));
        if (!CollectionOptions.SequenceEqual(desired))
        {
            CollectionOptions.Clear();
            foreach (var option in desired) CollectionOptions.Add(option);
        }
        if (SelectedCollectionId is not null && !collections.Any(collection => collection.Id == SelectedCollectionId))
        {
            // Deleting a folder leaves its content in history. Only this scope falls back;
            // source, search, type and explicit selection continue through the normal refresh.
            SelectedCollectionId = null;
        }
        CollectionTotalCount = CollectionOptions.FirstOrDefault(option => option.Id == SelectedCollectionId)?.ItemCount ?? total;
        OnPropertyChanged(nameof(SelectedCollectionLabel));
        OnPropertyChanged(nameof(CollectionFilterTooltip));
    }

    public ICollectionView ItemsView { get; private set; }

    [ObservableProperty]
    private string _searchText = string.Empty;

    private ClipFilter _selectedFilter = ClipFilter.All;

    public ClipFilter SelectedFilter
    {
        get => _selectedFilter;
        set => SetSelectedFilter(value, yieldToInput: false);
    }

    private void SetSelectedFilter(ClipFilter value, bool yieldToInput)
    {
        if (_selectedFilter == value)
        {
            if (FilterSwitchTiming.For(this) is { } timing)
                timing.Record(FilterSwitchTimingStage.SameFilterNoOp, value, generation: _refreshVersion);
            return;
        }
        OnPropertyChanging(nameof(SelectedFilter));
        _selectedFilter = value;
        FireAndForget(() => RefreshCoreAsync(debounce: false, invalidate: false,
            notifyFilterChanged: true, yieldToInput: yieldToInput));
    }

    [ObservableProperty]
    private ClipItemViewModel? _selectedItem;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HistoryEmptyText), nameof(ShowHistoryEmptyHints), nameof(IsHistoryEmptyStateVisible))]
    private bool _isEmpty;

    /// <summary>Only the successfully published, current history scope may explain an empty list.</summary>
    public bool IsHistoryEmptyStateVisible => IsEmpty && CanInteractWithHistory;

    private bool HasHistoryFilter => SelectedFilter != ClipFilter.All || !string.IsNullOrWhiteSpace(SearchText)
        || IsSourceFiltered || IsCollectionFiltered;

    public bool ShowHistoryEmptyHints => IsHistoryEmptyStateVisible && !HasHistoryFilter;

    public string HistoryEmptyText => !IsHistoryEmptyStateVisible ? string.Empty
        : L.Get(HasHistoryFilter ? "Main.NoMatches" : "Main.EmptyHistory");

    /// <summary>Inline "已删除 · 撤销" bar inside the panel (replaces the separate toast window).</summary>
    [ObservableProperty]
    private bool _undoVisible;

    [ObservableProperty]
    private string _undoMessage = string.Empty;

    private sealed record PendingUndo(ClipItem Snapshot, ImageUndoLease? ImageLease)
    {
        public int ExpiryPauseDepth { get; set; }
    }

    private PendingUndo? _pendingUndo;
    private CancellationTokenSource? _undoCts;

    [ObservableProperty]
    private string _countText = L.Format("History.Count", 0);

    [ObservableProperty]
    private string _hotkeyText;

    partial void OnSearchTextChanged(string value)
    {
        FireAndForget(RefreshDebouncedAsync);
    }

    /// <summary>Programmatic selection retains the synchronous fresh-snapshot contract.</summary>
    [RelayCommand]
    private void SelectFilter(FilterOption? option)
    {
        if (option is not null)
        {
            SelectedFilter = option.Value;
        }
    }

    /// <summary>Chip feedback is immediate; queued input may supersede its page work.</summary>
    [RelayCommand]
    private void SelectFilterFromInput(FilterOption? option)
    {
        var timing = FilterSwitchTiming.For(this);
        var started = timing?.Now() ?? 0;
        var filter = option?.Value ?? SelectedFilter;
        var generation = _refreshVersion;
        timing?.Record(FilterSwitchTimingStage.CommandEnter, filter, generation: generation);
        try
        {
            if (option is not null) SetSelectedFilter(option.Value, yieldToInput: true);
        }
        finally
        {
            timing?.Record(FilterSwitchTimingStage.CommandExit, filter, generation: generation,
                durationTicks: timing.DurationSince(started));
        }
    }

    /// <summary>
    /// Starts a refresh nobody awaits, and makes sure its failure is reported instead of
    /// disappearing.
    /// <para>
    /// Measured (not assumed): .NET does <b>not</b> terminate the process on an unobserved task
    /// exception — a probe with three faulted fire-and-forget tasks produced two
    /// <c>UnobservedTaskException</c> events and the process stayed alive through every GC round.
    /// So the danger here is not a crash but silence: <c>QueryAsync</c> does throw
    /// (<c>SqliteException: no such table: clips</c> when the history file is lost under a running
    /// instance), and without this wrapper the panel would keep showing the old list with no
    /// indication that the history became unreadable.
    /// </para>
    /// Reports at most once per failure streak so a persistently broken database does not write a
    /// log line and raise a dialog on every keystroke; the flag resets on the next success.
    /// </summary>
    private void FireAndForget(Func<Task> work)
    {
        _ = ObserveAsync(work, Volatile.Read(ref _refreshFailureEpoch));
    }

    /// <summary>
    /// Marks captured data dirty without cancelling work for the same user intent. At most one
    /// follow-up refresh is retained; filter/search changes still supersede the running request.
    /// </summary>
    public void RefreshInBackground()
    {
        _refreshPending = true;
        if (_refreshCts is null) FireAndForget(() => RefreshAsync());
    }

    private TaskCompletionSource? _initialLoad;

    /// <summary>
    /// Single-flight first load: startup, the hotkey, the tray and <c>--show</c> all await the
    /// same task, so the panel's first visible frame already carries the history instead of an
    /// empty shell that fills in a beat later. A failure still completes the gate — an
    /// unreadable database must not keep the panel hidden forever — and goes through the same
    /// once-per-streak reporter as <see cref="RefreshInBackground"/>.
    /// </summary>
    public Task EnsureInitialLoadedAsync()
    {
        if (_initialLoad is { } load)
        {
            return load.Task;
        }

        _initialLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = InitialLoadAsync(Volatile.Read(ref _refreshFailureEpoch));
        return _initialLoad.Task;
    }

    private async Task InitialLoadAsync(int reportEpoch)
    {
        try
        {
            await RefreshAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            if (reportEpoch != Volatile.Read(ref _refreshFailureEpoch)) return;
            // Hidden startup reports are log-only. A callback may open the panel, so do not
            // re-arm a newer visible epoch after returning from it.
            WithUndoExpiryPaused(() => _refreshFailed(ex));
            if (reportEpoch == Volatile.Read(ref _refreshFailureEpoch))
                Volatile.Write(ref _refreshFailureReported, 0);
        }
    }

    private async Task ObserveAsync(Func<Task> work, int reportEpoch)
    {
        try
        {
            await work().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // A cancelled search is not a failure or a successful query. Only a current,
            // readable result re-arms the failure reporter.
        }
        catch (Exception ex)
        {
            if (reportEpoch == Volatile.Read(ref _refreshFailureEpoch)
                && Interlocked.Exchange(ref _refreshFailureReported, 1) == 0)
            {
                WithUndoExpiryPaused(() => _refreshFailed(ex));
            }
        }
    }

    /// <summary>True when the built-in 用 Bing 搜索 action is enabled in settings.</summary>
    public bool ShowBingSearch => _settings().ShowBingSearch;

    public void UpdateHotkey(string hotkey)
    {
        HotkeyText = hotkey;
    }

    public Task RefreshAsync(CancellationToken cancellationToken = default)
        => RefreshCoreAsync(debounce: false, invalidate: true, cancellationToken);

    private Task RefreshDebouncedAsync() => RefreshCoreAsync(debounce: true, invalidate: false);

    [RelayCommand(CanExecute = nameof(CanInteractWithHistory))]
    private void PasteSelected()
    {
        if (CanInteractWithHistory && SelectedItem is not null
            && ReferenceEquals(FindCurrentItem(SelectedItem.Id), SelectedItem))
        {
            _pasteRequested(SelectedItem.Model);
        }
    }

    [RelayCommand]
    private async Task TogglePinAsync(ClipItemViewModel? item)
    {
        if (item is null || !CanInteractWithHistory || !ReferenceEquals(FindCurrentItem(item.Id), item))
        {
            return;
        }

        try
        {
            await _repository.SetPinnedAsync(item.Id, !item.IsPinned).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ReportMutationFailure(ex);
            return;
        }

        await RefreshAfterMutationAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task DeleteAsync(ClipItemViewModel? item)
    {
        if (item is null || !CanInteractWithHistory || !ReferenceEquals(FindCurrentItem(item.Id), item))
        {
            return;
        }

        Exception? mutationFailure = null;
        PendingUndo? undoToStart = null;
        var refreshAfterRelease = false;
        var intentVersion = _refreshVersion;
        await _mutationGate.WaitAsync().ConfigureAwait(true);
        await ImageReferenceMutationGate.Semaphore.WaitAsync().ConfigureAwait(true);
        try
        {
            if (intentVersion != _refreshVersion || !CanInteractWithHistory
                || !ReferenceEquals(FindCurrentItem(item.Id), item)) return;
            ClipItem? snapshot;
            try
            {
                // Reading and removing must share the repository's transaction. A separate Get
                // could preserve stale pin/collection/content metadata while deleting a newer row.
                snapshot = await _repository.DeleteSnapshotAsync(item.Id).ConfigureAwait(true);
                if (snapshot is null)
                {
                    refreshAfterRelease = true;
                    return;
                }
            }
            catch (Exception ex)
            {
                RenewPendingUndoExpiry();
                mutationFailure = ex;
                return;
            }

            // Acquire first: replacing an undo for the same managed path must never leave a gap
            // in protection while the old lease is finalized.
            var lease = snapshot.Kind == ClipKind.Image ? _images.AcquireUndoLeaseUnderGate(snapshot.ImagePath) : null;
            await FinalizePendingUndoAsync().ConfigureAwait(true);
            _pendingUndo = undoToStart = new PendingUndo(snapshot, lease);
            if (lease is not null)
            {
                try { await _images.MoveToTrashUnderGateAsync(lease).ConfigureAwait(true); }
                catch (Exception ex) { mutationFailure = ex; }
            }

            UndoMessage = L.Format("Favorites.UndoDeleted", item.Title);
            UndoVisible = true;
            refreshAfterRelease = true;
        }
        finally
        {
            ImageReferenceMutationGate.Semaphore.Release();
            _mutationGate.Release();
            // Feedback can open a modal window; it must not retain either history gate.
            if (mutationFailure is not null) ReportMutationFailure(mutationFailure);
            // Give this deletion its full undo window after feedback. A nested action may
            // already have consumed or replaced it while the modal message loop was running.
            if (undoToStart is not null && ReferenceEquals(_pendingUndo, undoToStart)) StartUndoExpiry();
            if (refreshAfterRelease) await RefreshAfterMutationAsync().ConfigureAwait(true);
        }
    }

    /// <summary>Restores the last deleted row without leaving the panel.</summary>
    [RelayCommand]
    private async Task UndoDeleteAsync()
    {
        Exception? mutationFailure = null;
        var refreshAfterRelease = false;
        await _mutationGate.WaitAsync().ConfigureAwait(true);
        await ImageReferenceMutationGate.Semaphore.WaitAsync().ConfigureAwait(true);
        try
        {
            if (_pendingUndo is not { } pending)
            {
                UndoVisible = false;
                return;
            }

            var restoredFromTrash = false;
            if (pending.Snapshot.Kind == ClipKind.Image)
            {
                try
                {
                    if (pending.ImageLease is not { } imageLease)
                    {
                        throw new IOException("The image file is unavailable; the history row was not restored.");
                    }
                    restoredFromTrash = _images.RestoreImageUnderGate(imageLease);
                }
                catch (Exception ex)
                {
                    RenewPendingUndoExpiry();
                    mutationFailure = ex;
                    return;
                }
            }

            try
            {
                // Restore is insert-only: a recaptured hash or a reused id belongs to its current
                // resident. Neither case may replay a stale timestamp, pin, folder or content.
                await _repository.RestoreAsync(pending.Snapshot).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                Exception? compensationError = null;
                if (restoredFromTrash && pending.ImageLease is { } imageLease)
                {
                    try
                    {
                        // Recheck references even on rollback: the provider may have committed
                        // before throwing, or another surviving row may now own this path.
                        await _images.MoveToTrashUnderGateAsync(imageLease).ConfigureAwait(true);
                    }
                    catch (Exception moveBackError)
                    {
                        compensationError = moveBackError;
                    }
                }

                RenewPendingUndoExpiry();
                mutationFailure = compensationError is null
                    ? ex
                    : new AggregateException("Undo failed and its image could not be moved back to trash.", ex, compensationError);
                return;
            }

            await FinalizePendingUndoAsync().ConfigureAwait(true);
            refreshAfterRelease = true;
            try { _log("Undo delete: " + pending.Snapshot.Id); }
            catch { /* Diagnostics cannot suppress a committed restore's notification or refresh. */ }
        }
        finally
        {
            ImageReferenceMutationGate.Semaphore.Release();
            _mutationGate.Release();
            if (mutationFailure is not null) ReportMutationFailure(mutationFailure);
            if (refreshAfterRelease) await RefreshAfterMutationAsync().ConfigureAwait(true);
        }
    }

    private void StopUndoExpiry()
    {
        _undoCts?.Cancel();
        _undoCts?.Dispose();
        _undoCts = null;
    }

    private void StartUndoExpiry()
    {
        StopUndoExpiry();
        if (_pendingUndo is not { ExpiryPauseDepth: 0 }) return;
        _undoCts = new CancellationTokenSource();
        var token = _undoCts.Token;
        FireAndForget(() => ExpireUndoAsync(token));
    }

    private void WithUndoExpiryPaused(Action notification)
    {
        var pending = _pendingUndo;
        if (pending is null)
        {
            notification();
            return;
        }

        pending.ExpiryPauseDepth++;
        try
        {
            StopUndoExpiry();
            notification();
        }
        finally
        {
            pending.ExpiryPauseDepth--;
            // Nested modal loops may report again, consume undo or install a replacement.
            if (ReferenceEquals(_pendingUndo, pending) && pending.ExpiryPauseDepth == 0) StartUndoExpiry();
        }
    }

    private void RenewPendingUndoExpiry()
    {
        if (_pendingUndo is not null)
        {
            StartUndoExpiry();
        }
    }

    private async Task ExpireUndoAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(6), token).ConfigureAwait(true);
            await _mutationGate.WaitAsync(token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            await ImageReferenceMutationGate.Semaphore.WaitAsync(token).ConfigureAwait(true);
            try
            {
                if (_undoCts is null || _undoCts.Token != token) return;
                await FinalizePendingUndoAsync().ConfigureAwait(true);
            }
            finally { ImageReferenceMutationGate.Semaphore.Release(); }
        }
        catch (OperationCanceledException)
        {
            // A replaced undo may have been waiting behind capture or another mutation.
        }
        finally { _mutationGate.Release(); }
    }

    /// <summary>Caller holds both mutation gates. A committed replacement alone invalidates undo.</summary>
    private async Task FinalizePendingUndoAsync()
    {
        StopUndoExpiry();
        var pending = _pendingUndo;
        _pendingUndo = null;
        UndoVisible = false;
        try
        {
            await _images.ReleaseUndoLeaseUnderGateAsync(pending?.ImageLease).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            // The undo lease was consumed; unknown references retain the image for a later sweep.
            ReportCleanupFailure(ex);
        }
    }

    private async Task RefreshAfterMutationAsync()
    {
        // Full-history readers must not depend on this filtered list query succeeding.
        // Callers have already released their mutation gates before notifying observers.
        if (HistoryChanged is { } historyChanged)
        {
            foreach (EventHandler observer in historyChanged.GetInvocationList())
            {
                try { observer(this, EventArgs.Empty); }
                catch (Exception ex)
                {
                    try { _log("History notification failed after committed mutation: " + ex); }
                    catch { /* Diagnostics cannot suppress the remaining observers or refresh. */ }
                }
            }
        }
        try
        {
            await RefreshAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            try { WithUndoExpiryPaused(() => _refreshFailed(ex)); }
            catch (Exception feedbackError)
            {
                // A notification failure cannot reclassify a committed write as a failed mutation.
                try { _log("Refresh failed after committed mutation: " + ex + "; feedback failed: " + feedbackError); }
                catch { }
            }
        }
    }

    private void ReportCleanupFailure(Exception exception)
    {
        try { _log("Image cleanup deferred after committed mutation: " + exception); }
        catch { /* Cleanup diagnostics cannot suppress the committed mutation's refresh. */ }
    }

    private void ReportMutationFailure(Exception exception)
    {
        try
        {
            WithUndoExpiryPaused(() => _mutationFailed(exception));
        }
        catch (Exception reportError)
        {
            try
            {
                _log($"ERROR reporting history mutation failure: {reportError}");
            }
            catch
            {
            }
        }
    }

    /// <summary>Clears all history, including pinned rows, and invalidates pending undo on success.</summary>
    public Task ClearAllAsync() => ClearHistoryAsync(includePinned: true);

    [RelayCommand]
    private async Task ClearAsync()
    {
        try
        {
            await ClearHistoryAsync(includePinned: false).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ReportMutationFailure(ex);
        }
    }

    private async Task ClearHistoryAsync(bool includePinned)
    {
        await _mutationGate.WaitAsync().ConfigureAwait(true);
        await ImageReferenceMutationGate.Semaphore.WaitAsync().ConfigureAwait(true);
        try
        {
            IReadOnlyList<string> images;
            try
            {
                images = await _repository.ClearAsync(includePinned).ConfigureAwait(true);
            }
            catch
            {
                RenewPendingUndoExpiry();
                throw;
            }

            // Keep the prior undo available unless the clear actually committed.
            await FinalizePendingUndoAsync().ConfigureAwait(true);
            try
            {
                await _images.ReleaseUnreferencedUnderGateAsync(images).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                // Unknown references still retain the files, but the database clear succeeded.
                ReportCleanupFailure(ex);
            }
        }
        finally
        {
            ImageReferenceMutationGate.Semaphore.Release();
            _mutationGate.Release();
        }

        await RefreshAfterMutationAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private void OpenSettings() => _settingsRequested();
}

public sealed record FilterOption(string Label, ClipFilter Value);

public sealed record SourceOption(string Id, string Label);

public sealed record CollectionOption(string? Id, string Label, int ItemCount);
