using ClipBar.App.Localization;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ClipBar.App.Platform;
using ClipBar.App.Controls;
using ClipBar.App.Services;
using ClipBar.App.ViewModels;
using ClipBar.Core.Clipboard;
using ClipBar.Core.Models;
using Wpf.Ui.Controls;

namespace ClipBar.App;

// Only unsafe presentation effects are replaceable; origin capture, routing and paste stay real.
internal sealed record CompactPresentationEffects(Action<Window?> Reveal, Action Hide,
    Action<PasteOutcome, PasteFailure>? PasteFeedback = null, Action<PasteDiagnostic>? Diagnostic = null,
    Action<Action>? DeferActivation = null, Action? Activate = null, Action? FocusRows = null,
    Func<bool>? IsVisible = null, Action? OwnInsertionRejected = null);

/// <summary>
/// The compact clipboard list the floating bar opens on hover: recent clips only — no search, no
/// filters, no footer actions — anchored next to the pointer. Clicking a row pastes it into the
/// window that was in front when the list appeared, which is what the system clipboard view
/// does. It is deliberately a plain Window with its own surface (same as the other popups), so
/// a missing theme dictionary cannot paint a native caption over it.
/// </summary>
public partial class CompactPanelWindow : Window
{
    internal const int MaxRowsCeiling = 5000;

    private const double ScreenMargin = 6;

    /// <summary>The row includes the button, its 2 DIP margin and 1 DIP hairline.</summary>
    private const double RowHeight = CompactImagePresentation.RowHeight;
    private const int MaxVisibleRows = 12;
    // A dense viewport has up to 14 residents. Only feed enough replacements to keep
    // the shared workers busy, rather than requesting all 14 alongside those residents.
    private const int ConcurrentDpiReplacements = ImageAdmissionLimits.RunningDecodes;

    private readonly IClipRepository _repository;
    private readonly PasteService _pasteService;
    private readonly double _preferredWidth;
    private double _preferredHeight = 260;
    private double _chromeHeight;
    private DpiScale? _thumbnailDpi;
    private Task<PasteOriginEvidence>? _originCapture;
    private PasteOriginEvidence? _origin;
    private long _openingVersion;
    private CancellationTokenSource? _openingCancellation;
    private bool _closing;
    // A normal paste Hide keeps its request alive; closing/replacing this instance does not.
    private readonly CancellationTokenSource _pasteLifetime = new();
    private bool _pasting;
    internal bool IsPasting => _pasting;
    private bool CanPrepareOrShow => !_closing && !_pasting;
    private readonly PointerSelectionController _pointerSelection;
    private long _rowPublicationVersion;
    private HashSet<CompactRow> _thumbnailBand = [];
    private bool _thumbnailViewportHidden;
    private bool _thumbnailViewportRefreshQueued;
    private DpiScale? _pendingDpiRefit;
    private bool _dpiRefitScheduled;

    /// <summary>Click-to-paste span, for the timing line in the log.</summary>
    private readonly System.Diagnostics.Stopwatch _pasteWatch = new();

    /// <summary>
    /// Set when the floating bar opens the list: the list must not activate, or the app the user
    /// was typing in loses focus mid-gesture. The coordinator then owns dismissal for both
    /// windows, so no per-window outside-click hook is installed.
    /// </summary>
    private bool _noActivate;

    private bool _managedByCoordinator;

    public static readonly DependencyProperty KeyboardSelectionEnabledProperty =
        DependencyProperty.Register(
            nameof(KeyboardSelectionEnabled),
            typeof(bool),
            typeof(CompactPanelWindow),
            new PropertyMetadata(false));

    /// <summary>True when this is the activated picker opened by --compact or a second launch.</summary>
    public bool KeyboardSelectionEnabled
    {
        get => (bool)GetValue(KeyboardSelectionEnabledProperty);
        private set => SetValue(KeyboardSelectionEnabledProperty, value);
    }

    /// <summary>Non-null when the gesture started in ClipBar's own search box. A row click then hands the
    /// clip to the panel for direct insertion instead of sending Ctrl+V to our own process.
    /// </summary>
    private Func<ClipItem, bool>? _insertIntoOwnTextInput;

    /// <summary>True once the rows are bound (see <see cref="PrepareAsync"/>).</summary>
    private bool _rowsLoaded;

    /// <summary>True when <see cref="PrepareAsync"/> already measured the content height.</summary>
    private bool _heightPreMeasured;

    /// <summary>
    /// Safety net for the case where Activate() did not take (another app holds the foreground):
    /// Deactivated would never fire, so a click outside is watched directly.
    /// </summary>
    private OutsideClickHook? _outsideClick;

    private readonly Func<FrameworkElement, bool> _pointerInsideRow;
    private readonly Func<Rect>? _dpiWorkArea;
    private readonly CompactPresentationEffects? _presentationEffects;

    public CompactPanelWindow(
        IClipRepository repository,
        PasteService pasteService,
        Func<AppSettings> settings)
        : this(repository, pasteService, settings, PointerInside.HistoryRowBody) { }

    internal CompactPanelWindow(
        IClipRepository repository,
        PasteService pasteService,
        Func<AppSettings> settings,
        Func<FrameworkElement, bool> pointerInsideRow,
        PointerSelectionEnvironment? pointerEnvironment = null,
        Func<Rect>? dpiWorkArea = null,
        CompactPresentationEffects? presentationEffects = null)
    {
        _presentationEffects = presentationEffects;
        _pointerInsideRow = pointerInsideRow;
        _dpiWorkArea = dpiWorkArea;
        InitializeComponent();
        _pointerSelection = new PointerSelectionController(RowList, CompactTargetFromSource,
            IsCurrentCompactTarget, CommitCompactPointerSelection,
            pointerEnvironment ?? PointerSelectionEnvironment.Native with { InsideRowBody = _pointerInsideRow });
        RowList.AddHandler(ScrollViewer.ScrollChangedEvent,
            new ScrollChangedEventHandler((_, _) => QueueThumbnailViewportRefresh()));
        RowList.ItemContainerGenerator.StatusChanged += (_, _) => QueueThumbnailViewportRefresh();
        RowList.ItemContainerGenerator.ItemsChanged += (_, args) =>
        {
            if (args.Action == NotifyCollectionChangedAction.Reset) ReplaceThumbnailBand([]);
            QueueThumbnailViewportRefresh();
        };
        RowList.IsVisibleChanged += (_, args) =>
        {
            _thumbnailViewportHidden = !(bool)args.NewValue;
            if (_thumbnailViewportHidden) ReplaceThumbnailBand([]);
            else QueueThumbnailViewportRefresh();
        };
        RowList.SelectionChanged += (_, _) =>
        {
            if (_pointerSelection.IsActive) _pointerSelection.NotifyInputChanged();
        };
        _preferredWidth = Width;
        _repository = repository;
        _pasteService = pasteService;
        SourceInitialized += (_, _) => ApplyToolWindowStyle();

        Closed += (_, _) =>
        {
            _closing = true;
            _openingCancellation?.Cancel();
            _openingCancellation?.Dispose();
            _openingCancellation = null;
            RowList.LayoutUpdated -= RefreshThumbnailsAfterLayout;
            // Cleanup after a completed paste must not cancel its sequence-guarded text restore.
            // User close/replacement while the request is still active must retire it instead.
            if (_pasting) _pasteLifetime.Cancel();
            _pasteLifetime.Dispose();
            CancelPointerSelection(clearSelection: true);
            _pointerSelection.Dispose();
            ReplaceThumbnailBand([]);
            foreach (var row in RowList.Items.OfType<CompactRow>()) row.Dispose();
            _outsideClick?.Dispose();
            _outsideClick = null;
        };
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (_closing) return;
        if (_heightPreMeasured && _visibleRows > 0
            && (oldDpi.DpiScaleX != newDpi.DpiScaleX || oldDpi.DpiScaleY != newDpi.DpiScaleY))
        {
            _pendingDpiRefit = newDpi;
            QueueDpiRefit();
        }
        UpdateThumbnailDpi(newDpi);
    }

    private void QueueDpiRefit()
    {
        if (_closing || _dpiRefitScheduled) return;
        _dpiRefitScheduled = true;
        // HwndTarget applies its suggested rectangle after this notification, and HwndSource
        // then posts SetLayoutSize at Loaded. Run after both, using the monitor of the moved HWND.
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(ApplyDpiRefit));
    }

    private void ApplyDpiRefit()
    {
        var pending = _pendingDpiRefit;
        _pendingDpiRefit = null;
        try
        {
            if (_closing || pending is not { } dpi) return;
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                var area = _dpiWorkArea?.Invoke() ?? WorkAreaForWindow(hwnd);
                if (area.Width > 0 && area.Height > 0)
                {
                    FitToWorkArea(area.Width / dpi.DpiScaleX, area.Height / dpi.DpiScaleY,
                        workAreaScale: 1, rowScaleY: dpi.DpiScaleY);
                    // Clamp the actual resized frame, not the suggested rectangle or a DIP estimate.
                    if (!_closing && !_pendingDpiRefit.HasValue) ClampToWorkArea(hwnd, area, dpi);
                }
            }
        }
        finally { _dpiRefitScheduled = false; }

        // A size write can deliver another DPI message. Finish that refit before admitting,
        // and let WPF arrange the resulting viewport on a separate dispatcher pass.
        if (_pendingDpiRefit.HasValue) QueueDpiRefit();
        else QueueThumbnailViewportRefresh();
    }

    internal void UpdateThumbnailDpi(DpiScale dpi)
    {
        if (_closing || _thumbnailDpi is { } previous
            && previous.DpiScaleX == dpi.DpiScaleX && previous.DpiScaleY == dpi.DpiScaleY) return;
        _thumbnailDpi = dpi;
        QueueThumbnailViewportRefresh();
    }

    private bool MatchesLatestThumbnailDpi(ImageRequestKey key)
    {
        if (_thumbnailDpi is not { } dpi) return true;
        var bounds = CompactImagePresentation.PixelBounds(dpi);
        return key.PixelWidth == bounds.Width && key.PixelHeight == bounds.Height;
    }

    private void QueueThumbnailViewportRefresh()
    {
        if (_closing || _dpiRefitScheduled || _thumbnailViewportRefreshQueued) return;
        _thumbnailViewportRefreshQueued = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _thumbnailViewportRefreshQueued = false;
            RefreshThumbnailViewport();
        }));
    }

    private void RefreshThumbnailsAfterLayout(object? sender, EventArgs e)
    {
        RowList.LayoutUpdated -= RefreshThumbnailsAfterLayout;
        QueueThumbnailViewportRefresh();
    }

    private static bool LayoutPending(UIElement element) => !element.IsMeasureValid || !element.IsArrangeValid;

    private void ReplaceThumbnailBand(HashSet<CompactRow> admitted)
    {
        var previous = _thumbnailBand;
        _thumbnailBand = admitted;
        foreach (var row in previous)
            if (!admitted.Contains(row)) row.ReleaseUnrealizedThumbnail();
    }

    private void RefreshThumbnailViewport()
    {
        // This pass may have been posted before the DPI notification arrived.
        if (_closing || !_rowsLoaded || _dpiRefitScheduled || _thumbnailViewportHidden) return;
        var viewport = FindVisual<ScrollContentPresenter>(RowList);
        if (viewport is null || RowList.Visibility != Visibility.Visible || RowList.Items.Count == 0)
        {
            ReplaceThumbnailBand([]);
            return;
        }
        var panel = FindVisual<VirtualizingStackPanel>(viewport);
        if (LayoutPending(RowList) || LayoutPending(viewport)
            || viewport.TemplatedParent is ScrollViewer viewer && LayoutPending(viewer)
            || panel is not null && LayoutPending(panel))
        {
            // ScrollViewer can invalidate layout again while applying a queued scroll command.
            // Wait for real layout progress rather than polling a hidden or detached viewport.
            RowList.LayoutUpdated -= RefreshThumbnailsAfterLayout;
            RowList.LayoutUpdated += RefreshThumbnailsAfterLayout;
            return;
        }
        if (panel is null || viewport.ActualHeight <= 0 || viewport.ActualWidth <= 0)
        {
            ReplaceThumbnailBand([]);
            return;
        }
        var admitted = new List<CompactRow>();
        var first = -1;
        var last = -1;
        var clip = new Rect(viewport.RenderSize);
        foreach (var child in panel.Children)
        {
            if (child is not ListBoxItem container) continue;
            var overlap = new Rect(container.TranslatePoint(new Point(), viewport), container.RenderSize);
            overlap.Intersect(clip);
            // Rect.IntersectsWith counts edges touching as visible. That boundary row belongs
            // to overscan, not to the visible band (allowing for DIP conversion roundoff).
            if (overlap.IsEmpty || overlap.Width <= 0 || overlap.Height <= 0.000001) continue;
            var index = RowList.ItemContainerGenerator.IndexFromContainer(container);
            if (index < 0 || index >= RowList.Items.Count || RowList.Items[index] is not CompactRow row) continue;
            admitted.Add(row);
            if (first < 0 || index < first) first = index;
            last = Math.Max(last, index);
        }
        if (first > 0 && RowList.Items[first - 1] is CompactRow previous) admitted.Add(previous);
        if (last >= 0 && last + 1 < RowList.Items.Count && RowList.Items[last + 1] is CompactRow next) admitted.Add(next);

        // First retire off-band leases and superseded requests. A recycled binding may read
        // Thumbnail while this happens, but neither binding reads nor retries admit work.
        var admittedSet = admitted.ToHashSet();
        ReplaceThumbnailBand(admittedSet);
        if (!ReferenceEquals(_thumbnailBand, admittedSet)) return;
        var dpi = _thumbnailDpi ?? VisualTreeHelper.GetDpi(RowList);
        foreach (var row in admitted) row.PrepareThumbnail(dpi);
        // Then submit visible rows before the single overscan row on either side.
        var replacements = ConcurrentDpiReplacements - admitted.Count(row => row.HasPendingReplacement);
        foreach (var row in admitted)
            if (row.StartQueuedThumbnail(allowReplacement: replacements > 0)) replacements--;
    }

    private static T? FindVisual<T>(DependencyObject visual) where T : DependencyObject
    {
        if (visual is T result) return result;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(visual); index++)
            if (FindVisual<T>(VisualTreeHelper.GetChild(visual, index)) is { } child) return child;
        return null;
    }

    /// <summary>Fills the list and shows the popup next to the cursor.</summary>
    public Task ShowAtCursorAsync() => CanPrepareOrShow
        ? ShowAtCursorAsync(_pasteService.SnapshotForeground()) : Task.CompletedTask;

    internal Task ShowAtCursorAsync(PasteWindowSnapshot origin, IReadOnlyList<ClipItem>? preloaded = null,
        Action? beforeReveal = null, Func<bool>? isCurrentOpening = null)
    {
        if (!CanPrepareOrShow || isCurrentOpening?.Invoke() == false) return Task.CompletedTask;
        KeyboardSelectionEnabled = true;
        _openingCancellation?.Cancel();
        _openingCancellation?.Dispose();
        _openingCancellation = new CancellationTokenSource();
        var version = ++_openingVersion;
        _origin = null;
        _originCapture = _pasteService.CaptureOriginAsync(origin,
            () => !_closing && version == _openingVersion && isCurrentOpening?.Invoke() != false, _openingCancellation.Token);
        return ShowCoreAsync(origin.Window, anchor: null, noActivate: false, preloaded, beforeReveal);
    }

    private FloatingPasteSender? _floatingSender;

    internal void SetGestureOrigin(Task<PasteOriginEvidence> evidence, FloatingPasteSender? sender = null)
    {
        if (!CanPrepareOrShow) return;
        _floatingSender = sender;
        if (ReferenceEquals(_originCapture, evidence)) return;
        _openingCancellation?.Cancel();
        _openingCancellation?.Dispose();
        _openingCancellation = new CancellationTokenSource();
        ++_openingVersion;
        _origin = null;
        _originCapture = evidence;
    }

    /// <summary>
    /// Shows the list below the floating bar without activating (the target app keeps focus),
    /// anchored to <paramref name="anchor"/> and pasting into <paramref name="target"/>.
    /// <paramref name="insertIntoOwnTextInput"/> is set when the gesture started in ClipBar's own
    /// search box: the row must then be inserted directly, because a Ctrl+V aimed at our own
    /// process is refused by the self-paste guard.
    /// </summary>
    public async Task ShowBelowAsync(
        Window anchor,
        IntPtr target,
        IReadOnlyList<ClipItem>? preloaded = null,
        Func<ClipItem, bool>? insertIntoOwnTextInput = null)
    {
        if (!CanPrepareOrShow) return;
        _managedByCoordinator = true;
        _insertIntoOwnTextInput = insertIntoOwnTextInput;

        // A hover must not steal foreground (and cancel in-place rename). The guarded handoff
        // may make one normal activation of the already-proven editor when a row commits.
        var noActivate = true;
        await ShowCoreAsync(target, anchor, noActivate, preloaded).ConfigureAwait(true);
    }

    /// <summary>True when the pointer is over the list; the coordinator keeps it open for this.</summary>
    public bool IsPointerOver => IsMouseOver || HistoryHoverPreview.IsPointerOver(this);

    /// <summary>
    /// Marks the window as owned by the floating-bar coordinator, which decides when it closes.
    /// Set when the window is prepared, i.e. before it is ever shown.
    /// </summary>
    public bool ManagedByCoordinator
    {
        get => _managedByCoordinator;
        set => _managedByCoordinator = value;
    }

    internal static async Task<IReadOnlyList<ClipItem>> LoadRowsAsync(IClipRepository repository,
        int limit, CancellationToken token, IReadOnlyList<ClipItem>? preloaded = null)
    {
        limit = Math.Min(limit, MaxRowsCeiling);
        var rows = preloaded ?? await Task.Run(async () =>
        {
            if (repository is IHistoryPageRepository pages)
            {
                var request = new HistoryPageRequest(ClipFilter.All, null, null, null, limit);
                return (await pages.FirstAsync(request, token).ConfigureAwait(false)).Items;
            }
            return await repository.QueryAsync(ClipFilter.All, null, limit, token).ConfigureAwait(false);
        }, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return rows.Count <= limit ? rows : rows.Take(limit).ToArray();
    }

    /// <summary>
    /// Builds the rows and creates the HWND without showing the window, so a later
    /// <see cref="ShowBelowAsync"/> is only a position + show. The coordinator calls this the
    /// moment the floating bar appears: moving the pointer onto the bar takes long enough to hide
    /// this work entirely, which is what makes hover-to-open feel instant.
    /// </summary>
    public async Task PrepareAsync(IntPtr target, IReadOnlyList<ClipItem>? preloaded = null)
    {
        if (!CanPrepareOrShow || _rowsLoaded)
        {
            return;
        }

        var version = _openingVersion;
        var token = _openingCancellation?.Token ?? _pasteLifetime.Token;
        bool MayPublish() => CanPrepareOrShow && version == _openingVersion && !token.IsCancellationRequested;
        if (!MayPublish()) return;

        // Preparation/prewarm is data only. A raw target HWND cannot establish paste authority.
        IReadOnlyList<ClipItem> rows;
        try
        {
            rows = await LoadRowsAsync(_repository, MaxRowsCeiling, token, preloaded).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }

        // Rows are plain data; the ListBox builds only the ones inside the viewport. Building each
        // row as real WPF elements cost ~200 ms per 60 rows, so a 400-clip history kept the UI
        // thread busy for 1.2 s after the list was already on screen.
        // The first row is marked so its separator (drawn on the row's top edge) is skipped.
        if (!MayPublish()) return;
        CancelPointerSelection(clearSelection: true);
        if (!MayPublish()) return;
        _rowPublicationVersion++;
        Action queueViewportRefresh = QueueThumbnailViewportRefresh;
        Func<ImageRequestKey, bool> matchesLatestDpi = MatchesLatestThumbnailDpi;
        var compactRows = rows.Select((row, index) => new CompactRow(row, index == 0,
            Dispatcher, queueViewportRefresh, matchesLatestDpi)).ToList();
        RowList.ItemsSource = compactRows;
        RowList.SelectedIndex = -1;

        // Every kind uses the same row geometry; later fit the complete viewport at its DPI.
        _visibleRows = Math.Min(compactRows.Count, MaxVisibleRows);
        RowList.Height = ViewportHeightAtScale(1, trimDivider: false);

        EmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        FooterText.Text = rows.Count == 0
            ? L.Get("Compact.CopyHint")
            : KeyboardSelectionEnabled
                ? L.Format("Compact.KeyboardHint", rows.Count)
                : L.Format("Compact.ClickHint", rows.Count);

        _rowsLoaded = true;
        QueueThumbnailViewportRefresh();

        // Create the HWND now. The first Show() on a window with no handle builds the window
        // manager object and pays the whole template/layout pass — measured at ~45 ms right on
        // the hover path. With the handle in place, Show() reuses it.
        new WindowInteropHelper(this).EnsureHandle();

        // Measure once here as well: the height depends only on the content, and the content is
        // final. PlaceBelow then only computes coordinates (measured: the measure pass was the
        // other ~28 ms on the hover path).
        MeasurePreferredSize();
    }

    /// <summary>The complete prefix of rows the viewport is sized for.</summary>
    private int _visibleRows;

    private void MeasurePreferredSize()
    {
        if (_heightPreMeasured || Content is not FrameworkElement content)
        {
            return;
        }
        content.Measure(new Size(_preferredWidth, double.PositiveInfinity));
        var desired = Math.Ceiling(content.DesiredSize.Height);
        if (desired > 0)
        {
            Height = _preferredHeight = desired;
            // Capture chrome once, before any target-DPI rounding or work-area cap.
            _chromeHeight = Math.Max(0, desired - ViewportHeightAtScale(1, trimDivider: false));
            _heightPreMeasured = true;
        }
    }

    /// <summary>WPF owns sizing; native placement remains strictly position-only.</summary>
    internal (double Width, double Height) FitToWorkArea(double workWidth, double workHeight, double scale)
        => FitToWorkArea(workWidth, workHeight, scale, scale);

    private (double Width, double Height) FitToWorkArea(double workWidth, double workHeight, double workAreaScale, double rowScaleY)
    {
        MeasurePreferredSize();
        PanelPlacement.ConstrainToWorkArea(this, workWidth, workHeight, workAreaScale, margin: ScreenMargin);
        var fitted = PanelPlacement.FitSize(_preferredWidth, PreferredHeightAtScale(rowScaleY),
            workWidth, workHeight, workAreaScale, ScreenMargin);
        Width = fitted.Width;
        Height = fitted.Height;
        BoundViewportToHeight(fitted.Height);
        return fitted;
    }

    /// <summary>Sizes the viewport for complete rows at the current device scale.</summary>
    private void FitViewportToRows()
    {
        Height = Math.Min(PreferredHeightAtScale(VisualTreeHelper.GetDpi(this).DpiScaleY), MaxHeight);
        BoundViewportToHeight(Height);
    }

    private double PreferredHeightAtScale(double scale)
    {
        if (_visibleRows <= 0)
        {
            return _preferredHeight;
        }
        RowList.Height = ViewportHeightAtScale(scale, trimDivider: true);
        return _chromeHeight + RowList.Height;
    }

    private double ViewportHeightAtScale(double scale, bool trimDivider)
    {
        var targetScale = scale > 0 && double.IsFinite(scale) ? scale : 1;
        // WPF rounds the button and separator separately, but measures the two margins
        // together. At 150% the row is 48 + 3 + 2 = 53 px, not 54 px.
        var dividerPixels = Math.Round(targetScale);
        var rowPixels = Math.Max(1, Math.Round((RowHeight - 3) * targetScale) + Math.Round(2 * targetScale) + dividerPixels);
        var pixels = _visibleRows * rowPixels;
        // Match the panel's rounded -1 DIP margin; don't expose the next row's separator.
        if (trimDivider && _visibleRows > 1) pixels -= dividerPixels;
        return pixels / targetScale;
    }

    private void BoundViewportToHeight(double height)
    {
        // RowList.Height already limits the viewport to twelve DPI-rounded rows. A second
        // fixed 420-DIP cap would clip the twelfth row where chrome rounds up (e.g. 150%).
        RowList.MaxHeight = Math.Max(0, height - _chromeHeight);
    }

    /// <summary>
    /// Renders the window once at a disappearance-free position, so the later reveal at the
    /// pointer is a move rather than a first paint (measured: 69 ms of layout+render on the hover
    /// path).
    /// <para>
    /// Deliberately NOT part of <see cref="PrepareAsync"/>: this blocks the UI thread for a few
    /// hundred milliseconds, and doing it during the hold delayed the button-up long enough that
    /// the gesture was reset before it could fire. The coordinator calls it once the bar is on
    /// screen, which is while the pointer is travelling towards it.
    /// </para>
    /// </summary>
    /// <param name="at">
    /// A screen point on the monitor the list will be shown on. The window is parked inside that
    /// monitor's work area, cloaked, so WPF resolves the same DPI it will use when shown; parking
    /// it at a fixed -32000,-32000 put it nearest a different monitor and made WPF build a
    /// double-sized hand cursor for the 200% screen that was then displayed at 125%.
    /// </param>
    public void WarmRender(ScreenPoint at)
    {
        // Never touch a window that is already on screen.
        if (!CanPrepareOrShow || !_rowsLoaded)
        {
            return;
        }

        RenderOffscreen(at);
    }

    /// <summary>
    /// Shows the window cloaked inside its target monitor, lays it out, and uncloaks nothing: it
    /// stays cloaked until the reveal, so the visual tree is realized while nothing is visible.
    /// </summary>
    private void RenderOffscreen(ScreenPoint at)
    {
        if (_warmRendered)
        {
            return;
        }

        _warmRendered = true;
        try
        {
            var nativePoint = new NativeMethods.Point(at.X, at.Y);
            var monitor = NativeMethods.MonitorFromPoint(nativePoint, NativeMethods.MonitorDefaultToNearest);
            var work = WorkArea(monitor);
            FitToWorkArea(work.Right - work.Left, work.Bottom - work.Top, NativeMethods.MonitorScale(monitor));

            var hwnd = new WindowInteropHelper(this).EnsureHandle();
            NativeMethods.SetWindowPos(
                hwnd,
                IntPtr.Zero,
                work.Left,
                work.Top,
                0,
                0,
                NativeMethods.SwpNoSize | NativeMethods.SwpNoZOrder | NativeMethods.SwpNoActivate);

            ShowActivated = false;
            NativeMethods.SetWindowCloaked(hwnd, true);
            Show();
            UpdateLayout();

            // The rows and the scroll host exist now, so the viewport can be trimmed to a whole
            // row count. Doing it while cloaked means the resize is never seen.
            if (_visibleRows > 0)
            {
                FitViewportToRows();
                UpdateLayout();
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Warm-render the compact list", ex);
            _warmRendered = false;
        }
    }

    private bool _warmRendered;

    private async Task ShowCoreAsync(
        IntPtr target,
        Window? anchor,
        bool noActivate,
        IReadOnlyList<ClipItem>? preloaded = null,
        Action? beforeReveal = null)
    {
        if (!CanPrepareOrShow) return;
        var version = _openingVersion;
        var token = _openingCancellation?.Token ?? _pasteLifetime.Token;
        bool Alive() => !_closing && version == _openingVersion && !token.IsCancellationRequested;
        bool Current() => Alive() && !_pasting;
        var sender = _floatingSender;
        _noActivate = noActivate;

        // The window may have been built by the startup prewarm, which ran before this call chose
        // the activation mode: ApplyToolWindowStyle read _noActivate=false back then and the
        // WS_EX_NOACTIVATE bit is missing. Re-apply now that the flag is known — a click on the
        // list would otherwise activate it, stripping the target app's in-place rename edit of
        // focus and committing the rename before the paste could fill it.
        if (noActivate)
        {
            ApplyToolWindowStyle();
        }

        // Proof is captured before this surface activates or any other app window is hidden.
        // Startup prewarm owns no origin and cannot promote its raw HWND into input authority.
        var capture = _originCapture ?? Task.FromResult(PasteOriginEvidence.Refused(PasteFailure.NoTarget, Alive));
        var evidence = await capture.ConfigureAwait(true);
        if (!Current() || !evidence.IsCurrent()) return;
        var preparation = PrepareAsync(target, preloaded);
        var waitedForRows = !preparation.IsCompleted;
        await preparation.ConfigureAwait(true);
        if (!Current() || !evidence.IsCurrent() || !_rowsLoaded) return;
        var selfWindow = new WindowInteropHelper(this).Handle;
        if (waitedForRows)
            evidence = await _pasteService.ValidateOriginAsync(evidence, token, sender, selfWindow).ConfigureAwait(true);
        if (!Current() || !evidence.IsCurrent()) return;
        if (_pasteService.CheckOrigin(evidence, sender, selfWindow) is { } failure && failure != PasteFailure.None)
            evidence = evidence.Refuse(failure);
        if (!Current() || !evidence.IsCurrent()) return;
        _origin = evidence;
        beforeReveal?.Invoke();
        if (!Current() || !evidence.IsCurrent()) return;
        // Hiding another window must not become a new source of target/field evidence.
        if (_pasteService.CheckOrigin(evidence, sender, selfWindow) is { } afterHide && afterHide != PasteFailure.None)
            _origin = evidence = evidence.Refuse(afterHide);
        if (!Current() || !evidence.IsCurrent()) return;

        if (_presentationEffects is { } effects)
        {
            effects.Reveal(anchor);
            QueueOpeningActivation(Current, evidence);
            return;
        }

        if (anchor is null)
        {
            PlaceNearCursor();
        }
        else
        {
            PlaceBelow(anchor);
        }

        // Standalone supports keyboard activation; a floating hover must retain editor focus.
        if (_noActivate)
        {
            ShowActivated = false;
        }

        // Cloak until the first rendered frame: without it the list appeared as an empty surface
        // for a beat while WPF painted the rows.
        // Positioned BEFORE revealing: moving afterwards lets WPF queue a frame at the park
        // position, which is a one-frame jump.
        ApplyPendingPlacement();
        if (!Current() || !evidence.IsCurrent()) return;

        if (_warmRendered)
        {
            // Already shown and laid out, just invisible: uncloaking is the whole reveal, and it
            // cannot flash an unpainted frame because the content has been rendered once.
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                NativeMethods.SetWindowCloaked(hwnd, false);
            }
        }
        else
        {
            // Cold path (a hover that beat the warm-up): cloak until the first rendered frame.
            FlashFreeShow.PrepareGuarded(this, afterFirstFrame: null, () => Current() && evidence.IsCurrent());
            Show();

            // Laid out for the first time here, so this is the first point the viewport can be
            // measured and trimmed. Still cloaked, so the resize cannot be seen.
            if (_visibleRows > 0)
            {
                FitViewportToRows();
                UpdateLayout();
            }
        }

        // Activation is deferred to the next dispatcher turn: it costs ~25 ms and doing it inline
        // delayed the first painted frame, which is the hitch. Deferred, the list appears at once
        // and takes focus a moment later (Esc and the outside-click handling need it).
        QueueOpeningActivation(Current, evidence);

        if (!_managedByCoordinator && Current() && evidence.IsCurrent())
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            _outsideClick?.Dispose();
            _outsideClick = OutsideClickHook.StartForPopup(
                () => Current() && evidence.IsCurrent() && IsVisible,
                (x, y) => IsPointInside(hwnd, x, y) || HistoryHoverPreview.ContainsPoint(this, x, y),
                () =>
                {
                    if (Current() && evidence.IsCurrent() && IsVisible)
                    {
                        Close();
                    }
                });
        }
    }

    private void QueueOpeningActivation(Func<bool> current, PasteOriginEvidence evidence)
    {
        void ActivateOpening()
        {
            bool MayFocus() => !_pasting && current() && evidence.IsCurrent()
                && (_presentationEffects?.IsVisible?.Invoke() ?? IsVisible);
            if (!MayFocus()) return;
            if (!_noActivate && !_managedByCoordinator)
            {
                if (_presentationEffects is { } effects) effects.Activate?.Invoke();
                else Activate();
                if (MayFocus() && KeyboardSelectionEnabled && RowList.Items.Count > 0)
                {
                    RowList.SelectedIndex = 0;
                    if (!MayFocus()) return;
                    if (_presentationEffects is { } focusEffects) focusEffects.FocusRows?.Invoke();
                    else RowList.Focus();
                }
            }
        }
        if (_presentationEffects is { } presentation) presentation.DeferActivation?.Invoke(ActivateOpening);
        else _ = Dispatcher.BeginInvoke(new Action(ActivateOpening), DispatcherPriority.Background);
    }

    /// <summary>
    /// Places the list directly under the floating bar. Everything here is in physical pixels:
    /// WPF converts Left/Top to device pixels with the DPI of the monitor the window is on, and a
    /// window that has never been shown is treated as being on the primary monitor. On a mixed-DPI
    /// desktop that put the list at the wrong offset (measured on a 100% primary with a 150%
    /// secondary), so it did not sit under the bar and the bar itself sat away from the pointer.
    /// </summary>
    private void PlaceBelow(Window anchor)
    {
        MeasurePreferredSize();

        var anchorHwnd = new WindowInteropHelper(anchor).Handle;
        if (anchorHwnd == IntPtr.Zero || !NativeMethods.GetWindowRect(anchorHwnd, out var anchorRect))
        {
            PlaceNearCursor();
            return;
        }

        var monitor = NativeMethods.MonitorFromWindow(anchorHwnd, NativeMethods.MonitorDefaultToNearest);
        var scale = NativeMethods.MonitorScale(monitor);
        var work = WorkArea(monitor);

        var fitted = FitToWorkArea(work.Right - work.Left, work.Bottom - work.Top, scale);
        var width = (int)Math.Round(fitted.Width * scale);
        var height = (int)Math.Round(fitted.Height * scale);
        var gap = (int)Math.Round(6 * scale);
        var marginX = Math.Min((int)Math.Round(ScreenMargin * scale), Math.Max(0, (work.Right - work.Left - width) / 2));
        var marginY = Math.Min((int)Math.Round(ScreenMargin * scale), Math.Max(0, (work.Bottom - work.Top - height) / 2));

        var left = anchorRect.Left;
        var top = anchorRect.Bottom + gap;

        if (top + height > work.Bottom - marginY)
        {
            // Flip above the bar when there is no room below.
            top = anchorRect.Top - height - gap;
        }

        left = Math.Clamp(left, work.Left + marginX, Math.Max(work.Left + marginX, work.Right - width - marginX));
        top = Math.Clamp(top, work.Top + marginY, Math.Max(work.Top + marginY, work.Bottom - height - marginY));

        _pendingPlacement = (left, top, width, height);
    }

    /// <summary>
    /// Physical placement waiting for the handle to exist. Dimensions are used only to clamp
    /// the position; WPF applies the fitted DIP size, and the native move must use SWP_NOSIZE.
    /// </summary>
    private (int Left, int Top, int Width, int Height)? _pendingPlacement;

    private void ApplyPendingPlacement()
    {
        if (_pendingPlacement is not { } placement)
        {
            return;
        }

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        // Position only: the size stays WPF's business, or the DPI change triggered by the move
        // scales it a second time (measured: a 300x447 DIP list became 600x894 physical).
        NativeMethods.SetWindowPos(
            hwnd,
            IntPtr.Zero,
            placement.Left,
            placement.Top,
            0,
            0,
            NativeMethods.SwpNoSize | NativeMethods.SwpNoZOrder | NativeMethods.SwpNoActivate);
    }

    /// <summary>Row data retains its displayed thumbnail while a new DPI request is pending.</summary>
    private sealed class CompactRow(ClipItem item, bool isFirst, Dispatcher dispatcher,
        Action queueViewportRefresh, Func<ImageRequestKey, bool> matchesLatestDpi) : INotifyPropertyChanged, IDisposable
    {
        private ImageAdmissionSubscription? _displayedThumbnail;
        private ImageAdmissionSubscription? _pendingThumbnail;
        private ImageRequestKey? _requestedThumbnail;
        private bool _thumbnailRequestQueued;
        private BitmapSource? _thumbnail;
        private bool _thumbnailFailed;
        private bool _disposed;
        private bool _unrealized = true;
        private ImageRequestKey? _retriedThumbnail;
        private CancellationTokenSource? _retryCancellation;

        public ClipItem Item { get; } = item;

        public double ButtonHeight => RowHeight - 3; // Two margin DIPs and one separator DIP.

        /// <summary>True for the top row, whose separator is skipped: nothing precedes it.</summary>
        public bool IsFirst { get; } = isFirst;

        public string Title { get; } = ClipItemViewModel.BuildTitle(item);

        public bool IsTruncated => Item.IsTruncated;

        public string TruncationDescription => ClipItemViewModel.DescribeTruncation(Item);

        public string AccessibleName => ClipItemViewModel.BuildAccessibleName(Title, IsTruncated);

        public bool HasThumbnail => _thumbnail is not null;

        /// <summary>Binding only reads published pixels. The viewport owns all admission.</summary>
        public ImageSource? Thumbnail => _thumbnail;

        public event PropertyChangedEventHandler? PropertyChanged;

        private bool CanRequestThumbnail => !_disposed && !_thumbnailFailed && Item.Kind == ClipKind.Image
            && !string.IsNullOrWhiteSpace(Item.ImagePath);

        internal bool HasPendingReplacement => _displayedThumbnail is not null && _pendingThumbnail is not null;

        internal void PrepareThumbnail(DpiScale dpi)
        {
            if (_disposed) return;
            _unrealized = false;
            if (!CanRequestThumbnail) return;
            var bounds = CompactImagePresentation.PixelBounds(dpi);
            var key = new ImageRequestKey(Item.Id, $"{Item.Hash}:{Item.ImageWidth}x{Item.ImageHeight}",
                Item.ImagePath!, ImageUse.CroppedThumbnail, bounds.Width, bounds.Height);
            if (key == _requestedThumbnail) return;

            CancelRetry();
            _retriedThumbnail = null;
            _requestedThumbnail = key;
            _pendingThumbnail?.Dispose();
            _pendingThumbnail = null;
            _thumbnailRequestQueued = _displayedThumbnail?.Request.Key != key;
        }

        /// <returns>True if the request consumes a replacement slot, alongside its displayed lease.</returns>
        internal bool StartQueuedThumbnail(bool allowReplacement)
        {
            if (!_thumbnailRequestQueued || _requestedThumbnail is not { } key) return false;
            var replacing = _displayedThumbnail is not null;
            if (replacing && !allowReplacement) return false;

            _thumbnailRequestQueued = false;
            // PNG can expose 64-bpp pixels: reserve two such target buffers, expressed
            // as four 32-bpp equivalents. Native codec workspace is still separate.
            var subscription = ImageAdmissionController.Shared.SubscribeCroppedThumbnail(
                new ImageDecodeRequest(key, LiveBufferCopies: 4, SourcePath: Item.ImagePath));
            _pendingThumbnail = subscription;
            _ = PublishThumbnailAsync(subscription);
            return replacing;
        }

        private async Task PublishThumbnailAsync(ImageAdmissionSubscription subscription)
        {
            try
            {
                ImageBitmapLease? lease;
                try { lease = await subscription.Completion.ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                catch (Exception) { lease = null; } // Observed failure; publish the same glyph fallback.
                // Always enqueue publication, even for an already-ready shared lease. A binding
                // read must return before a real image is published, and never runs file I/O.
                await dispatcher.InvokeAsync(() =>
                {
                    // The DPI can already be obsolete even if the arranged-band pass hasn't
                    // retired this request yet. Retain the last displayed lease in that gap.
                    if (_disposed || !ReferenceEquals(_pendingThumbnail, subscription)) return;
                    _pendingThumbnail = null;
                    if (!matchesLatestDpi(subscription.Request.Key))
                    {
                        _requestedThumbnail = null;
                        subscription.Dispose();
                        return;
                    }
                    var previous = _displayedThumbnail;
                    try
                    {
                        if (lease is null)
                        {
                            if (previous is null && subscription.State == ImageAdmissionState.NoImage)
                                _thumbnailFailed = true;
                            var retry = subscription.RetryWhenCapacityAvailable;
                            var key = subscription.Request.Key;
                            subscription.Dispose();
                            if (retry is not null && _retriedThumbnail != key)
                            {
                                _retriedThumbnail = key;
                                _retryCancellation = new CancellationTokenSource();
                                _ = RetryThumbnailAsync(retry, key, _retryCancellation.Token);
                            }
                            return; // Keep the bitmap (or badge) instead of flashing an empty slot.
                        }

                        _thumbnail = lease.Bitmap;
                        _displayedThumbnail = subscription;
                        try
                        {
                            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
                            if (previous is null) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasThumbnail)));
                        }
                        finally { previous?.Dispose(); }
                    }
                    finally
                    {
                        if (previous is not null) queueViewportRefresh(); // Advance the next DPI batch even after failure.
                    }
                }, DispatcherPriority.DataBind).Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Close canceled this subscription or shut down its owning Dispatcher.
            }
        }

        private async Task RetryThumbnailAsync(Task capacity, ImageRequestKey key, CancellationToken token)
        {
            try
            {
                await capacity.WaitAsync(token).ConfigureAwait(false);
                await dispatcher.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested || _disposed || _unrealized || _requestedThumbnail != key) return;
                    // Keep the attempted-key marker: a second refusal cannot register another wait.
                    CancelRetry();
                    _thumbnailRequestQueued = true;
                    queueViewportRefresh(); // Retire the old band and respect replacement limits before retrying.
                }, DispatcherPriority.Background).Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
        }

        internal void ReleaseUnrealizedThumbnail()
        {
            if (_unrealized) return;
            _unrealized = true;
            _requestedThumbnail = null;
            _retriedThumbnail = null;
            _thumbnailFailed = false;
            ClearThumbnail();
        }

        public void Dispose()
        {
            dispatcher.VerifyAccess();
            if (_disposed) return;
            _disposed = true;
            ClearThumbnail();
        }

        private void CancelRetry()
        {
            _retryCancellation?.Cancel();
            _retryCancellation?.Dispose();
            _retryCancellation = null;
        }

        private void ClearThumbnail()
        {
            _thumbnailRequestQueued = false;
            // Clear even recycled bindings before retiring their lease.
            var wasDisplayed = _thumbnail is not null;
            _thumbnail = null;
            try
            {
                if (wasDisplayed)
                {
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasThumbnail)));
                }
            }
            finally { ReleaseSubscriptions(); }
        }

        private void ReleaseSubscriptions()
        {
            CancelRetry();
            _pendingThumbnail?.Dispose();
            _pendingThumbnail = null;
            _displayedThumbnail?.Dispose();
            _displayedThumbnail = null;
        }
    }

    private PointerSelectionTarget? CompactTargetFromSource(object? source)
    {
        for (var node = source as DependencyObject; node is not null; node = ElementTree.ParentOf(node))
        {
            if (ReferenceEquals(node, RowList)) break;
            if (node is PointerHistoryRowButton { DataContext: CompactRow row } button)
                return new PointerSelectionTarget(button, row, IdentityOf(row),
                    button.BindingVersion, _rowPublicationVersion);
        }
        return null;
    }

    private bool IsCurrentCompactTarget(PointerSelectionTarget target)
        => !_closing && !_pasting && target.PublicationVersion == _rowPublicationVersion
            && target.Element is PointerHistoryRowButton button && button.BindingVersion == target.BindingVersion
            && target.Row is CompactRow row && ReferenceEquals(button.DataContext, row)
            && RowList.Items.Contains(row) && IdentityOf(row) == target.Identity;

    private void CommitCompactPointerSelection(PointerSelectionTarget target)
    {
        if (!IsCurrentCompactTarget(target)) return;
        RowList.SelectedItem = target.Row;
        if (IsCurrentCompactTarget(target) && ReferenceEquals(RowList.SelectedItem, target.Row))
            _ = PasteAsync(((CompactRow)target.Row).Item);
    }

    private async void Row_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not PointerHistoryRowButton { IsNonPointerInvocation: true, DataContext: CompactRow row } button
            || !RowList.Items.Contains(row) || _closing || _pasting) return;
        var target = new PointerSelectionTarget(button, row, IdentityOf(row),
            button.BindingVersion, _rowPublicationVersion);
        _pointerSelection.NotifyInputChanged();
        if (!IsCurrentCompactTarget(target)) return;
        RowList.SelectedItem = row;
        if (!IsCurrentCompactTarget(target) || !ReferenceEquals(RowList.SelectedItem, row)) return;
        await PasteAsync(row.Item).ConfigureAwait(true);
    }

    private static PointerRowIdentity IdentityOf(CompactRow row)
        => new(row.Item.Id, row.Item.Hash, row.Item.UpdatedAt, row.Item.IsPinned, row.Item.CollectionId);

    private void CancelPointerSelection(bool clearSelection)
    {
        _pointerSelection.Cancel();
        if (clearSelection && RowList is not null) RowList.SelectedIndex = -1;
    }

    private async Task PasteAsync(ClipItem item)
    {
        if (_pasting || _closing)
        {
            return;
        }

        var cancellationToken = _pasteLifetime.Token;
        var keepOpen = false;
        _pasting = true;
        _pasteWatch.Restart();

        try
        {
            var insert = _insertIntoOwnTextInput;
            var version = _openingVersion;
            var capture = _originCapture;
            var evidence = _origin;
            if (insert is null && evidence is null && capture is not null)
                evidence = await capture.ConfigureAwait(true);
            var selfWindow = new WindowInteropHelper(this).Handle;
            var sender = _floatingSender;
            bool Current() => !_closing && version == _openingVersion && !cancellationToken.IsCancellationRequested
                && (evidence?.IsCurrent() ?? true) && (sender is null || sender.IsPairCurrent(selfWindow));
            if (!Current()) return;

            // Own-search insertion never uses the desktop or clipboard transaction.
            if (insert is not null)
            {
                var inserted = insert(item);
                AppLog.Write($"Compact list: inserted into own text input = {inserted}");
                if (!inserted && Current())
                {
                    keepOpen = true;
                    RowList.SelectedIndex = -1;
                    if (_presentationEffects is { } feedback) feedback.OwnInsertionRejected?.Invoke();
                    else FluentMessageWindow.Toast(L.Get("Compact.SearchInsertionUnavailable"), SymbolRegular.Info24);
                }
                return;
            }

            if (evidence is { Failure: PasteFailure.None } && !_pasteService.IsForeground(selfWindow))
            {
                evidence = await _pasteService.ValidateOriginAsync(evidence, cancellationToken, sender, selfWindow)
                    .ConfigureAwait(true);
                if (!Current()) return;
            }

            // Keep the picker (and the exact sender HWND) alive through the guarded handoff.
            // Hide/fade must not hand foreground to an unrelated window before the transaction.
            var target = evidence?.Target ?? default;
            PasteFailure CheckWrite() => !Current() ? PasteFailure.SessionCancelled
                : evidence?.CheckWrite(_pasteService.ClipboardSequence) ?? PasteFailure.None;
            var reason = PasteFailure.None;
            var outcome = await _pasteService.PasteCompactAsync(item, target, selfWindow, cancellationToken,
                version, Current, CheckWrite, evidence?.Failure ?? PasteFailure.NoTarget,
                diagnostic => { reason = diagnostic.Reason; ReportPasteDiagnostic(diagnostic); }, sender)
                .ConfigureAwait(true);
            AppLog.Write($"Compact list: paste outcome {outcome} (click->outcome {_pasteWatch.ElapsedMilliseconds} ms)");
            if (Current() && outcome != PasteOutcome.Pasted)
                ReportPasteFeedback(outcome, reason);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // An external close/replacement retires this request, including while queued.
        }
        catch (Exception ex)
        {
            AppLog.Write($"Compact paste exception: type={ex.GetType().Name}");
        }
        finally
        {
            _pasting = false;
            if (!_closing && !keepOpen)
            {
                if (_presentationEffects is { } effects) effects.Hide();
                else Hide();
                Close();
            }
        }
    }

    private void ReportPasteFeedback(PasteOutcome outcome, PasteFailure reason)
    {
        if (_presentationEffects is { } feedback) feedback.PasteFeedback?.Invoke(outcome, reason);
        else FluentMessageWindow.ToastPasteOutcome(outcome, automaticPaste: true, reason);
    }

    private void ReportPasteDiagnostic(PasteDiagnostic diagnostic)
    {
        try { _presentationEffects?.Diagnostic?.Invoke(diagnostic); }
        catch { }
        AppLog.Write($"Compact paste surface={(_managedByCoordinator ? "floating" : "standalone")} stage={diagnostic.Stage} reason={diagnostic.Reason}");
    }

    private static bool IsPointInside(IntPtr hwnd, int x, int y)
    {
        if (hwnd == IntPtr.Zero || !NativeMethods.GetWindowRect(hwnd, out var rect))
        {
            return false;
        }

        return x >= rect.Left && x < rect.Right && y >= rect.Top && y < rect.Bottom;
    }

    /// <summary>Places the list next to the pointer, clamped to the monitor's work area.</summary>
    private void PlaceNearCursor()
    {
        if (!NativeMethods.GetCursorPos(out var cursor))
        {
            return;
        }

        // Measure after the rows exist so the placement uses the preferred content height.
        MeasurePreferredSize();

        var monitor = NativeMethods.MonitorFromPoint(cursor, NativeMethods.MonitorDefaultToNearest);
        var scale = NativeMethods.MonitorScale(monitor);
        var work = WorkArea(monitor);

        var fitted = FitToWorkArea(work.Right - work.Left, work.Bottom - work.Top, scale);
        var width = (int)Math.Round(fitted.Width * scale);
        var height = (int)Math.Round(fitted.Height * scale);
        var marginX = Math.Min((int)Math.Round(ScreenMargin * scale), Math.Max(0, (work.Right - work.Left - width) / 2));
        var marginY = Math.Min((int)Math.Round(ScreenMargin * scale), Math.Max(0, (work.Bottom - work.Top - height) / 2));

        var left = Math.Clamp(cursor.X, work.Left + marginX, Math.Max(work.Left + marginX, work.Right - width - marginX));
        var top = Math.Clamp(cursor.Y, work.Top + marginY, Math.Max(work.Top + marginY, work.Bottom - height - marginY));

        _pendingPlacement = (left, top, width, height);
    }

    private static Rect WorkAreaForWindow(IntPtr hwnd)
    {
        var work = WorkArea(NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MonitorDefaultToNearest));
        return new Rect(work.Left, work.Top, work.Right - work.Left, work.Bottom - work.Top);
    }

    private static void ClampToWorkArea(IntPtr hwnd, Rect work, DpiScale dpi)
    {
        if (!NativeMethods.GetWindowRect(hwnd, out var frame)) return;
        var width = frame.Right - frame.Left;
        var height = frame.Bottom - frame.Top;
        var marginX = Math.Min(Math.Round(ScreenMargin * dpi.DpiScaleX), Math.Max(0, Math.Floor((work.Width - width) / 2)));
        var marginY = Math.Min(Math.Round(ScreenMargin * dpi.DpiScaleY), Math.Max(0, Math.Floor((work.Height - height) / 2)));
        var left = (int)Math.Clamp(frame.Left, work.Left + marginX, Math.Max(work.Left + marginX, work.Right - width - marginX));
        var top = (int)Math.Clamp(frame.Top, work.Top + marginY, Math.Max(work.Top + marginY, work.Bottom - height - marginY));
        if (left == frame.Left && top == frame.Top) return;

        NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, left, top, 0, 0,
            NativeMethods.SwpNoSize | NativeMethods.SwpNoZOrder | NativeMethods.SwpNoActivate);
    }

    /// <summary>The monitor's work area in physical pixels, matching GetCursorPos and SetWindowPos.</summary>
    private static NativeMethods.Rect WorkArea(IntPtr monitor)
    {
        var info = new NativeMethods.MonitorInfo
        {
            Size = Marshal.SizeOf<NativeMethods.MonitorInfo>(),
        };

        if (monitor == IntPtr.Zero || !NativeMethods.GetMonitorInfo(monitor, ref info))
        {
            var fallback = SystemParameters.WorkArea;
            var scale = NativeMethods.MonitorScale(monitor);
            return new NativeMethods.Rect
            {
                Left = (int)Math.Round(fallback.Left * scale),
                Top = (int)Math.Round(fallback.Top * scale),
                Right = (int)Math.Round(fallback.Right * scale),
                Bottom = (int)Math.Round(fallback.Bottom * scale),
            };
        }

        return info.Work;
    }

    private void ApplyToolWindowStyle()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var style = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GwlExStyle).ToInt64();
        var extra = (long)NativeMethods.WsExToolWindow;
        if (_noActivate)
        {
            extra |= NativeMethods.WsExNoActivate;
            ShowActivated = false;
        }

        NativeMethods.SetWindowLongPtr(
            hwnd,
            NativeMethods.GwlExStyle,
            new IntPtr(style | extra));

        NativeMethods.SetNonClientRendering(hwnd, enabled: false);
        NativeMethods.SetRoundCorners(hwnd);
        FrameBorder.Pin(this);
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        // The coordinator owns dismissal for the floating pair (bar + list): it closes them when
        // the pointer leaves both, so a transient deactivation must not close just the list.
        if (_managedByCoordinator)
        {
            return;
        }

        // A window that was only prepared (handle created, never shown) must not close itself:
        // creating the handle can deliver a transient deactivation, and closing there threw away
        // the warmed-up list before the hover could use it.
        if (!IsVisible)
        {
            return;
        }

        if (!_closing && !_pasting)
        {
            AppLog.Write("Compact list: closed by deactivation");
            Close();
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        _pointerSelection.Cancel();
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
            return;
        }

        if (KeyboardSelectionEnabled
            && PanelKeyRouting.ShouldPasteOnCompactKey(e.Key, e.IsRepeat)
            && RowList.SelectedItem is CompactRow row)
        {
            _ = PasteAsync(row.Item);
            e.Handled = true;
        }
    }
}
