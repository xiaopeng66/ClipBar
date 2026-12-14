using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ClipBar.App.Localization;
using ClipBar.App.Services;
using ClipBar.App.ViewModels;
using ClipBar.Core.Models;

namespace ClipBar.App;

public partial class MainWindow
{
    private readonly object _filterTimingOperationsGate = new();
    private readonly Dictionary<DispatcherOperation, FilterTimingOperation> _filterTimingOperations = [];
    private FilterSwitchTimingSession? _filterTiming;
    private DispatcherTimer? _filterTimingTimer;
    private long _filterTimingNextOperation;
    private long _filterTimingLayoutRevision;
    private long _filterTimingReadyRevision = -1;
    private long _filterTimingPublishedVersion;
    private int _filterTimingPublishedGeneration = -1;
    private ClipFilter _filterTimingPublishedFilter;
    private bool _filterTimingHasDown;
    private ClipFilter _filterTimingDownFilter;
    private bool _filterTimingExporting;
    private readonly record struct FilterTimingOperation(long Sequence, long PostedAt, long StartedAt = 0);

    // Tests replace only the file/notification boundary, never input, command or layout behavior.
    internal Func<FilterSwitchTimingSnapshot, Task<string>> FilterTimingExport { get; set; } = ExportFilterTimingAsync;
    internal Action<string?>? FilterTimingExportNotice { get; set; }

    private bool TryHandleFilterTimingKey(Key key, ModifierKeys modifiers, bool repeated)
    {
        if (key != Key.F12 || modifiers != (ModifierKeys.Control | ModifierKeys.Shift)) return false;
        if (!repeated)
        {
            if (_filterTiming is null) StartFilterTiming();
            else _ = StopFilterTimingAsync();
        }
        return true;
    }

    internal bool StartFilterTiming()
    {
        Dispatcher.VerifyAccess();
        if (_isClosed || _filterTiming is not null || _filterTimingExporting) return false;
        var timing = FilterSwitchTiming.Start(ViewModel);
        if (timing is null) return false;
        _filterTiming = timing;
        _filterTimingHasDown = false;
        _filterTimingPublishedGeneration = -1;
        _filterTimingLayoutRevision = 0;
        _filterTimingReadyRevision = -1;
        _filterTimingNextOperation = 0;
        AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(FilterTimingPreviewDown), true);
        AddHandler(Mouse.PreviewMouseUpEvent, new MouseButtonEventHandler(FilterTimingPreviewUp), true);
        AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(FilterTimingClick), true);
        AddHandler(Mouse.MouseUpEvent, new MouseButtonEventHandler(FilterTimingMouseUp), true);
        AddHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler(FilterTimingKeyInput), true);
        HistoryList.Display.ProjectionObserved += FilterTimingProjection;
        HistoryList.LayoutObserved += FilterTimingLayout;
        ViewModel.HistoryRefreshObserved += FilterTimingRefresh;
        LayoutUpdated += FilterTimingNaturalLayout;
        Dispatcher.Hooks.OperationPosted += FilterTimingOperationPosted;
        Dispatcher.Hooks.OperationStarted += FilterTimingOperationStarted;
        Dispatcher.Hooks.OperationCompleted += FilterTimingOperationCompleted;
        Dispatcher.Hooks.OperationAborted += FilterTimingOperationAborted;
        _filterTimingTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(15),
        };
        _filterTimingTimer.Tick += FilterTimingTimeout;
        _filterTimingTimer.Start();
        FilterTimingStatus.Text = L.Get("Diagnostics.FilterTiming.Recording");
        FilterTimingStatus.Visibility = Visibility.Visible;
        PanelHotkeyText.Visibility = Visibility.Collapsed;
        timing.Record(FilterSwitchTimingStage.CaptureStarted);
        return true;
    }

    private void FilterTimingTimeout(object? sender, EventArgs e) => _ = StopFilterTimingAsync();

    internal async Task StopFilterTimingAsync()
    {
        Dispatcher.VerifyAccess();
        if (_filterTiming is not { } timing) return;
        timing.Record(FilterSwitchTimingStage.CaptureStopped);
        DetachFilterTiming();
        var snapshot = FilterSwitchTiming.Stop(ViewModel);
        if (snapshot is null) return;
        _filterTimingExporting = true;
        try
        {
            string? path;
            try { path = await FilterTimingExport(snapshot).ConfigureAwait(true); }
            catch { path = null; }
            NotifyFilterTimingExport(path);
        }
        finally { _filterTimingExporting = false; }
    }

    private void NotifyFilterTimingExport(string? path)
    {
        // Even a failed notification must stay outside normal input/refresh behavior.
        try
        {
            if (FilterTimingExportNotice is { } notice) notice(path);
            else if (!_isClosed && IsVisible)
                FluentMessageWindow.Toast(path is null ? L.Get("Diagnostics.FilterTiming.Failed")
                    : L.Format("Diagnostics.FilterTiming.Saved", path), owner: this,
                    duration: TimeSpan.FromSeconds(12));
        }
        catch { }
    }

    private void DetachFilterTiming()
    {
        _filterTiming = null;
        if (_filterTimingTimer is { } timer)
        {
            timer.Stop();
            timer.Tick -= FilterTimingTimeout;
            _filterTimingTimer = null;
        }
        RemoveHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(FilterTimingPreviewDown));
        RemoveHandler(Mouse.PreviewMouseUpEvent, new MouseButtonEventHandler(FilterTimingPreviewUp));
        RemoveHandler(ButtonBase.ClickEvent, new RoutedEventHandler(FilterTimingClick));
        RemoveHandler(Mouse.MouseUpEvent, new MouseButtonEventHandler(FilterTimingMouseUp));
        RemoveHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler(FilterTimingKeyInput));
        HistoryList.Display.ProjectionObserved -= FilterTimingProjection;
        HistoryList.LayoutObserved -= FilterTimingLayout;
        ViewModel.HistoryRefreshObserved -= FilterTimingRefresh;
        LayoutUpdated -= FilterTimingNaturalLayout;
        Dispatcher.Hooks.OperationPosted -= FilterTimingOperationPosted;
        Dispatcher.Hooks.OperationStarted -= FilterTimingOperationStarted;
        Dispatcher.Hooks.OperationCompleted -= FilterTimingOperationCompleted;
        Dispatcher.Hooks.OperationAborted -= FilterTimingOperationAborted;
        lock (_filterTimingOperationsGate) _filterTimingOperations.Clear();
        FilterTimingStatus.Visibility = Visibility.Collapsed;
        PanelHotkeyText.Visibility = Visibility.Visible;
    }

    private void CancelFilterTiming()
    {
        if (_filterTiming is null) return;
        DetachFilterTiming();
        _ = FilterSwitchTiming.Stop(ViewModel);
    }

    private static Task<string> ExportFilterTimingAsync(FilterSwitchTimingSnapshot snapshot)
        => Task.Run(async () =>
        {
            var directory = Path.Combine(AppPaths.DataDirectory, "diagnostics");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "filter-switch-timing-" + Guid.NewGuid().ToString("N") + ".json");
            await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 4096, useAsync: true);
            await using var writer = new StreamWriter(file, new System.Text.UTF8Encoding(false));
            await writer.WriteAsync(FilterSwitchTiming.Serialize(snapshot)).ConfigureAwait(false);
            return path;
        });

    private static FilterOption? TimingFilter(object? source)
    {
        for (var node = source as DependencyObject; node is not null;)
        {
            if (node is ButtonBase { DataContext: FilterOption filter }) return filter;
            node = node is Visual ? VisualTreeHelper.GetParent(node)
                : node is FrameworkContentElement content ? content.Parent : null;
        }
        return null;
    }

    private void FilterTimingPreviewDown(object sender, MouseButtonEventArgs e)
    {
        if (_filterTiming is not { } timing || e.ChangedButton != MouseButton.Left) return;
        _filterTimingHasDown = false;
        if (TimingFilter(e.OriginalSource) is not { } filter) return;
        timing.NextInput();
        _filterTimingHasDown = true;
        _filterTimingDownFilter = filter.Value;
        timing.Record(FilterSwitchTimingStage.PreviewDown, filter.Value);
    }

    private void FilterTimingPreviewUp(object sender, MouseButtonEventArgs e)
    {
        if (_filterTiming is not { } timing || e.ChangedButton != MouseButton.Left) return;
        if (TimingFilter(e.OriginalSource) is not { } filter)
        {
            _filterTimingHasDown = false;
            return;
        }
        if (filter.Value != _filterTimingDownFilter) _filterTimingHasDown = false;
        timing.Record(FilterSwitchTimingStage.PreviewUp, filter.Value);
    }

    private void FilterTimingMouseUp(object sender, MouseButtonEventArgs e)
    {
        // ButtonBase invokes Click before this window's bubbling Up handler. A release
        // without Click must not lend its ordinal to a later keyboard/automation input.
        if (e.ChangedButton == MouseButton.Left) _filterTimingHasDown = false;
    }

    private void FilterTimingKeyInput(object sender, KeyEventArgs e) => _filterTimingHasDown = false;

    private void FilterTimingClick(object sender, RoutedEventArgs e)
    {
        if (_filterTiming is not { } timing || TimingFilter(e.OriginalSource) is not { } filter) return;
        if (!_filterTimingHasDown || _filterTimingDownFilter != filter.Value) timing.NextInput();
        _filterTimingHasDown = false;
        timing.Record(FilterSwitchTimingStage.Click, filter.Value);
    }

    private void FilterTimingRefresh(MainViewModel.HistoryRefreshObservation observation)
    {
        if (observation.Stage != "Published"
            || observation.Generation != ViewModel.RequestedHistoryGeneration
            || observation.Generation != ViewModel.PublishedHistoryGeneration
            || !ReferenceEquals(HistoryList.Display.PublishedSourceView, ViewModel.ItemsView)) return;
        _filterTimingPublishedGeneration = observation.Generation;
        _filterTimingPublishedFilter = observation.Filter;
        _filterTimingPublishedVersion = HistoryList.Display.PublicationVersion;
        _filterTimingReadyRevision = -1;
        _filterTiming?.Record(FilterSwitchTimingStage.PublicationLinked, observation.Filter,
            observation.Generation, _filterTimingPublishedVersion, count: HistoryList.Display.FullRows.Count);
    }

    private void FilterTimingProjection(FlatHistoryDisplay.ProjectionObservation observation)
    {
        var stage = observation.Stage switch
        {
            "Started" => FilterSwitchTimingStage.ProjectionStarted,
            "Built" => FilterSwitchTimingStage.ProjectionBuilt,
            "Published" => FilterSwitchTimingStage.ProjectionPublished,
            _ => (FilterSwitchTimingStage?)null,
        };
        if (_filterTiming is { } timing && stage is { } value)
            timing.Record(value, ViewModel.SelectedFilter, generation: -1,
                publication: observation.Version, count: HistoryList.Display.FullRows.Count);
    }

    private void FilterTimingLayout(ClipBar.App.Controls.FlatHistoryListBox.LayoutObservation observation)
    {
        if (_filterTiming is not { } timing) return;
        var stage = observation.Stage switch
        {
            "Measure" => FilterSwitchTimingStage.Measure,
            "Arrange" => FilterSwitchTimingStage.Arrange,
            _ => (FilterSwitchTimingStage?)null,
        };
        if (stage is not { } value) return;
        _filterTimingLayoutRevision++;
        var generation = observation.Version == _filterTimingPublishedVersion
            ? _filterTimingPublishedGeneration : -1;
        var filter = generation >= 0 ? _filterTimingPublishedFilter : ViewModel.SelectedFilter;
        timing.Record(value, filter, generation,
            observation.Version, durationTicks: (long)(observation.Milliseconds * Stopwatch.Frequency / 1000),
            count: observation.Cells, detailCount: observation.ReboundCells);
    }

    private void FilterTimingNaturalLayout(object? sender, EventArgs e)
    {
        // LayoutUpdated is only a layout-ready proxy, never a DWM/presented-frame timestamp.
        // In particular, forcing layout on hidden Content must not manufacture a natural frame.
        if (_filterTiming is not { } timing || !IsVisible || !IsLoaded || _showTransitionActive
            || WindowState == WindowState.Minimized
            || PresentationSource.FromVisual(HistoryList) is not HwndSource { IsDisposed: false } source
            || !ReferenceEquals(source.RootVisual, this)
            || _filterTimingPublishedGeneration != ViewModel.RequestedHistoryGeneration
            || ViewModel.PublishedHistoryGeneration != _filterTimingPublishedGeneration
            || !ViewModel.CanInteractWithHistory || HistoryList.Display.IsPublishing
            || HistoryList.Display.PublicationVersion != _filterTimingPublishedVersion
            || !ReferenceEquals(HistoryList.Display.PublishedSourceView, ViewModel.ItemsView)
            || !HistoryList.IsMeasureValid || !HistoryList.IsArrangeValid
            || HistoryList.ActualWidth <= 0 || HistoryList.ActualHeight <= 0
            || _filterTimingReadyRevision == _filterTimingLayoutRevision) return;
        _filterTimingReadyRevision = _filterTimingLayoutRevision;
        timing.Record(FilterSwitchTimingStage.NaturalLayoutReady, ViewModel.SelectedFilter,
            _filterTimingPublishedGeneration, _filterTimingPublishedVersion,
            count: HistoryList.Display.ActiveSlotCount);
    }

    private void FilterTimingOperationPosted(object? sender, DispatcherHookEventArgs e)
    {
        if (_filterTiming is not { IsRecording: true } timing) return;
        lock (_filterTimingOperationsGate)
        {
            if (!ReferenceEquals(_filterTiming, timing)) return;
            if (_filterTimingOperations.Count >= 4096)
            {
                timing.Record(FilterSwitchTimingStage.DispatcherPosted, detailCount: 1);
                return;
            }
            var sequence = ++_filterTimingNextOperation;
            // A worker's Posted hook may run after the UI has started/completed the operation.
            // Mark the missing boundary explicitly; never retain a terminal operation or invent its queue time.
            if (e.Operation.Status != DispatcherOperationStatus.Pending)
            {
                timing.Record(FilterSwitchTimingStage.DispatcherPosted, operation: sequence,
                    count: (int)e.Operation.Priority, detailCount: 1);
                return;
            }
            _filterTimingOperations[e.Operation] = new(sequence, timing.Now());
            timing.Record(FilterSwitchTimingStage.DispatcherPosted, operation: sequence,
                count: (int)e.Operation.Priority);
        }
    }

    private void FilterTimingOperationStarted(object? sender, DispatcherHookEventArgs e)
    {
        if (_filterTiming is not { IsRecording: true } timing) return;
        lock (_filterTimingOperationsGate)
        {
            if (!ReferenceEquals(_filterTiming, timing)) return;
            if (!_filterTimingOperations.TryGetValue(e.Operation, out var operation))
            {
                timing.Record(FilterSwitchTimingStage.DispatcherStarted,
                    count: (int)e.Operation.Priority, detailCount: 1);
                return;
            }
            _filterTimingOperations[e.Operation] = operation with { StartedAt = timing.Now() };
            timing.Record(FilterSwitchTimingStage.DispatcherStarted, operation: operation.Sequence,
                durationTicks: timing.DurationSince(operation.PostedAt), count: (int)e.Operation.Priority);
        }
    }

    private void FilterTimingOperationCompleted(object? sender, DispatcherHookEventArgs e)
        => CompleteFilterTimingOperation(e, FilterSwitchTimingStage.DispatcherCompleted);

    private void FilterTimingOperationAborted(object? sender, DispatcherHookEventArgs e)
        => CompleteFilterTimingOperation(e, FilterSwitchTimingStage.DispatcherAborted);

    private void CompleteFilterTimingOperation(DispatcherHookEventArgs e, FilterSwitchTimingStage stage)
    {
        if (_filterTiming is not { IsRecording: true } timing) return;
        lock (_filterTimingOperationsGate)
        {
            if (!ReferenceEquals(_filterTiming, timing)) return;
            if (!_filterTimingOperations.Remove(e.Operation, out var operation))
            {
                timing.Record(stage, count: (int)e.Operation.Priority, detailCount: 1);
                return;
            }
            timing.Record(stage, operation: operation.Sequence,
                durationTicks: timing.DurationSince(operation.StartedAt == 0 ? operation.PostedAt : operation.StartedAt),
                count: (int)e.Operation.Priority);
        }
    }
}
