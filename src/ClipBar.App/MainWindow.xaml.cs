using System.Diagnostics;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ClipBar.App.Platform;
using ClipBar.App.Localization;
using ClipBar.App.Services;
using ClipBar.App.ViewModels;
using ClipBar.Core.Clipboard;
using ClipBar.Core.Models;
using ClipBar.Core.Security;
using Wpf.Ui.Controls;

namespace ClipBar.App;

public partial class MainWindow : Window
{
    /// <summary>
    /// How image clips are previewed: "Large" fills the card's content width, "Medium" caps the
    /// preview to a compact box, "Small" draws it in the 40 DIP icon slot. A dependency property
    /// rather than a plain field so the per-item bindings re-run when 设置 applies a new value.
    /// </summary>
    public static readonly DependencyProperty ImagePreviewModeProperty =
        DependencyProperty.Register(
            nameof(ImagePreviewMode),
            typeof(string),
            typeof(MainWindow),
            new PropertyMetadata("Large"));

    /// <summary>Device pixels per DIP on this window's monitor; thumbnails size against it.</summary>
    public static readonly DependencyProperty DpiScaleProperty =
        DependencyProperty.Register(
            nameof(DpiScale),
            typeof(double),
            typeof(MainWindow),
            new PropertyMetadata(1.0));

    private readonly PasteService _pasteService;
    private readonly Func<AppSettings> _settings;
    private readonly Action<double, double, double, double>? _noteGeometry;
    private readonly double _normalMinWidth;
    private readonly double _normalMinHeight;
    private bool _allowClose;
    private bool _isClosed;
    /// <summary>Incremented on every show; queued geometry saves from the previous hide no-op
    /// when the epoch moved on (R12-F-06).</summary>
    private int _geometryEpoch;
    private object? _selectionBeforeRightClick;
    private ClipItemViewModel? _menuAnchorItem;
    private TrayMenuWindow? _openMenu;
    private ObservableCollection<ClipItemViewModel>? _observedHistoryItems;
    private long _historyEpoch;
    /// <summary>
    /// Diagnostic mode enabled by <c>--hold-open</c>: the panel ignores automatic dismissal
    /// (outside click, deactivation, focus watchdog) so an isolated UI test can observe it.
    /// User actions such as Escape and the close button still work.
    /// </summary>
    private readonly bool _holdOpen;
    private bool _searchCompositionActive;
    private bool _workAreaRefreshQueued;
    private bool _nativeSizeMoveActive;
    private bool _refreshingWorkArea;
    private double _preferredPanelWidth;
    private double _preferredPanelHeight;

    public MainWindow(
        IClipRepository repository,
        Func<AppSettings> settings,
        PasteService pasteService,
        Action settingsRequested,
        Action<double, double, double, double>? noteGeometry = null,
        bool holdOpen = false)
    {
        InitializeComponent();
        _normalMinWidth = MinWidth;
        _normalMinHeight = MinHeight;
        _settings = settings;
        _pasteService = pasteService;
        _holdOpen = holdOpen;
        if (_holdOpen)
        {
            // WS_EX_TOOLWINDOW (the normal tray-popup style from ShowInTaskbar=false) is not
            // enumerated as a bindable top-level window by the UI automation broker. The
            // diagnostic mode opts into taskbar presence so an isolated test can observe it.
            ShowInTaskbar = true;
            AppLog.Write("Diagnostic hold-open enabled: automatic panel dismissal disabled");
        }

        // The window tunnel runs before the search box. Tracking composition here lets it leave
        // Enter/Escape/Up/Down to the IME when an input method delivers them as ordinary keys.
        TextCompositionManager.AddPreviewTextInputStartHandler(
            SearchBox, (_, _) => _searchCompositionActive = true);
        TextCompositionManager.AddPreviewTextInputUpdateHandler(
            SearchBox, (_, e) => _searchCompositionActive = e.TextComposition.CompositionText.Length > 0);
        TextCompositionManager.AddPreviewTextInputHandler(
            SearchBox, (_, _) => _searchCompositionActive = false);
        ViewModel = new MainViewModel(
            repository,
            settings,
            PasteItem,
            settingsRequested,
            ReportRefreshFailure,
            ReportMutationFailure);
        DataContext = ViewModel;
        HistoryList.AttachOwner(this);
        AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(TraceMainHistoryInput), true);
        AddHandler(Mouse.PreviewMouseUpEvent, new MouseButtonEventHandler((sender, e) =>
        {
            TraceMainHistoryInput(sender, e);
            if (e.ChangedButton == MouseButton.Left) _mouseActivationCandidate = null;
        }), true);
        HistoryList.PointerInput.Pressed = ObserveRoutedRowPress;
        HistoryList.PointerInput.Cancelled = () =>
        {
            TraceMainPaste(new()
            {
                Stage = MainPasteTraceStage.RowCancelled, Reason = MainPasteTraceReason.Cancelled,
                Ticket = _pinnedRowPress is not null, Bound = _pinnedRowPress?.BoundToRoutedDown == true,
            });
            _pinnedRowPress = null;
        };
        HistoryList.PointerSelectionCommitted += (_, args) =>
        {
            var press = _pinnedRowPress;
            _pinnedRowPress = null;
            if (press is not null && !ReferenceEquals(press.Row.Row, args.Row))
            {
                TraceMainRowRelease(MainPasteTraceReason.RowMismatch, press);
                return;
            }
            if (!ViewModel.CanInteractWithHistory || !HistoryList.Display.ContainsRow(args.Row))
            {
                TraceMainRowRelease(MainPasteTraceReason.HistoryUnavailable, press);
                return;
            }
            var publication = HistoryList.Display.PublicationVersion;
            ViewModel.SelectedItem = args.Row;
            if (!ViewModel.CanInteractWithHistory || publication != HistoryList.Display.PublicationVersion
                || !HistoryList.Display.ContainsRow(args.Row) || !ReferenceEquals(ViewModel.SelectedItem, args.Row))
            {
                TraceMainRowRelease(MainPasteTraceReason.HistoryChanged, press);
                return;
            }
            TraceMainRowRelease(press is null ? MainPasteTraceReason.OrdinaryRoute : MainPasteTraceReason.TicketRoute, press);
            if (press is null)
                ViewModel.PasteSelectedCommand.Execute(null);
            else
                _ = PasteItemCore(args.Row.Model, plainTextOnly: false, press);
        };

        ViewModel.PropertyChanged += HistoryViewModel_PropertyChanged;
        ObserveHistoryItems();
        var initial = settings();
        Width = _preferredPanelWidth = initial.PanelWidth;
        Height = _preferredPanelHeight = initial.PanelHeight;
        _noteGeometry = noteGeometry;
        InitializePanelSession();
        ImagePreviewMode = initial.ImagePreview;
        ViewModel.SetImagePreviewMode(ImagePreviewMode);
        // Warm the first frame: the panel must open with its history already bound, not as an
        // empty shell that fills in a beat later. The single-flight task created here is shared
        // by every later ShowPanel call (hotkey, tray, --show), so nothing re-queries.
        _ = ViewModel.EnsureInitialLoadedAsync();
        SourceInitialized += OnSourceInitialized;
        Closing += OnClosing;
        Closed += (_, _) =>
        {
            _isClosed = true;
            CancelFilterTiming();
            ViewModel.PropertyChanged -= HistoryViewModel_PropertyChanged;
            if (_observedHistoryItems is not null)
                _observedHistoryItems.CollectionChanged -= HistoryItems_CollectionChanged;
            InvalidateHistoryInteraction();
            StopPanelSession();
        };
    }

    public MainViewModel ViewModel { get; }

    /// <summary>True once the window has closed; a queued show must not touch it after that.</summary>
    public bool IsClosed => _isClosed;

    public double DpiScale
    {
        get => (double)GetValue(DpiScaleProperty);
        set => SetValue(DpiScaleProperty, value);
    }

    public string ImagePreviewMode
    {
        get => (string)GetValue(ImagePreviewModeProperty);
        set => SetValue(ImagePreviewModeProperty, value);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        DpiScale = newDpi.DpiScaleX > 0 ? newDpi.DpiScaleX : 1.0;
        RefreshWorkAreaConstraint();
    }

    protected override void OnLocationChanged(EventArgs e)
    {
        base.OnLocationChanged(e);
        QueueWorkAreaRefresh();
    }

    private void QueueWorkAreaRefresh()
    {
        if (!IsVisible || _isClosed || _workAreaRefreshQueued || _nativeSizeMoveActive || _refreshingWorkArea)
        {
            return;
        }

        _workAreaRefreshQueued = true;
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                if (IsVisible && !_isClosed)
                {
                    // Also catches transitions between same-DPI monitors whose work areas differ.
                    RefreshWorkAreaConstraint();
                }
            }
            finally
            {
                // Keep the guard set while applying geometry: our own location changes must not
                // enqueue another refresh and feed back into the native move/size loop.
                _workAreaRefreshQueued = false;
            }
        }), DispatcherPriority.ApplicationIdle);
    }

    private IntPtr PanelWindowProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        var timing = message is 0x0006 or 0x0021 or 0x0201 or 0x0202 or 0x0231 or 0x0232
            ? FilterSwitchTiming.For(ViewModel) : null;
        var started = timing?.Now() ?? 0;
        timing?.Record(FilterSwitchTimingStage.NativeEnter, message: message);
        _mainPasteTraceNativeDepth++;
        try
        {
            switch (message)
            {
                case 0x0006: // WM_ACTIVATE
                    ObservePanelActivation(wParam, lParam);
                    break;
                case 0x0021: // WM_MOUSEACTIVATE arrives before the panel takes the input focus.
                    if (ObservePanelMouseActivation(hwnd, wParam, lParam))
                    {
                        handled = true;
                        return new IntPtr(3); // MA_NOACTIVATE, not MA_NOACTIVATEANDEAT: WPF must get the press.
                    }
                    break;
                case 0x0231: // WM_ENTERSIZEMOVE: Windows owns geometry until the matching exit.
                    RememberPreferredPanelSize();
                    _nativeSizeMoveActive = true;
                    HistoryList.BeginNativeResize();
                    break;
                case 0x0232: // WM_EXITSIZEMOVE: refit once, after native dragging/resizing has ended.
                    _nativeSizeMoveActive = false;
                    QueueWorkAreaRefresh();
                    HistoryList.EndNativeResize();
                    break;
            }

            return IntPtr.Zero;
        }
        finally
        {
            _mainPasteTraceNativeDepth--;
            timing?.Record(FilterSwitchTimingStage.NativeExit, message: message,
                durationTicks: timing.DurationSince(started));
        }
    }

    private void RememberPreferredPanelSize()
    {
        if (WindowState != WindowState.Normal || ActualWidth <= 0 || ActualHeight <= 0)
        {
            return;
        }

        (_preferredPanelWidth, _preferredPanelHeight) = PanelPlacement.PreferredSizeForSave(
            ActualWidth, ActualHeight, _preferredPanelWidth, _preferredPanelHeight, MaxWidth, MaxHeight);
    }

    private void RefreshWorkAreaConstraint()
    {
        if (_nativeSizeMoveActive || _refreshingWorkArea)
        {
            return;
        }

        var hwnd = new WindowInteropHelper(this).Handle;
        var monitor = hwnd == IntPtr.Zero
            ? IntPtr.Zero
            : NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MonitorDefaultToNearest);
        var info = new NativeMethods.MonitorInfo
        {
            Size = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MonitorInfo>(),
        };
        if (monitor == IntPtr.Zero || !NativeMethods.GetMonitorInfo(monitor, ref info))
        {
            return;
        }

        // Settings are saved on hide, so they can be stale after a visible user resize. Retain
        // the live preference before changing temporary caps, including a capped axis's size.
        RememberPreferredPanelSize();
        _refreshingWorkArea = true;
        try
        {
            var scale = NativeMethods.MonitorScale(monitor);
            var fitted = FitPanelToWorkArea(info.Work, scale);
            var work = info.Work;
            var clamped = PanelPlacement.ClampIn(
                Left,
                Top,
                fitted.Width,
                fitted.Height,
                work.Left,
                work.Top,
                work.Right - work.Left,
                work.Bottom - work.Top,
                scale);
            Left = clamped.Left;
            Top = clamped.Top;
        }
        finally
        {
            _refreshingWorkArea = false;
        }
    }

    /// <summary>
    /// Restores the saved geometry (Remember), centres on the cursor's monitor
    /// (MonitorCenter) or opens next to the pointer (CursorAnchor). A saved position is clamped
    /// to the target monitor's work area, so an unplugged monitor or a resolution change never
    /// strands the panel off-screen.
    /// </summary>
    private void RestorePlacement(int cursorX, int cursorY)
    {
        var saved = _settings();
        _preferredPanelWidth = saved.PanelWidth;
        _preferredPanelHeight = saved.PanelHeight;
        var mode = AppSettings.CanonicalPanelPositionMode(saved.PanelPositionMode);
        if (mode == "Remember" && saved.HasPanelPosition)
        {
            // MonitorFromPoint expects PHYSICAL screen pixels. Older files stored DIPs, so convert
            // with the window's current scale before choosing a monitor. Mixing units can select
            // the wrong monitor near screen edges on mixed-DPI setups.
            var scaleNow = DpiScale > 0 ? DpiScale : 1.0;
            var point = saved.PanelPositionInPixels
                ? new NativeMethods.Point(saved.PanelLeft, saved.PanelTop)
                : new NativeMethods.Point(
                    (int)Math.Round(saved.PanelLeft * scaleNow),
                    (int)Math.Round(saved.PanelTop * scaleNow));
            var savedMonitor = NativeMethods.MonitorFromPoint(point, NativeMethods.MonitorDefaultToNearest);
            var savedInfo = new NativeMethods.MonitorInfo
            {
                Size = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MonitorInfo>(),
            };

            if (savedMonitor != IntPtr.Zero && NativeMethods.GetMonitorInfo(savedMonitor, ref savedInfo))
            {
                var savedWork = savedInfo.Work;
                var savedScale = NativeMethods.MonitorScale(savedMonitor);
                var fitted = FitPanelToWorkArea(savedWork, savedScale);
                var (restoredLeft, restoredTop) = PanelPlacement.ClampIn(
                    point.X / savedScale,
                    point.Y / savedScale,
                    fitted.Width,
                    fitted.Height,
                    savedWork.Left,
                    savedWork.Top,
                    savedWork.Right - savedWork.Left,
                    savedWork.Bottom - savedWork.Top,
                    savedScale);

                Left = restoredLeft;
                Top = restoredTop;
                return;
            }
        }

        // MonitorCenter and CursorAnchor both need the cursor's monitor; Remember without a
        // usable saved spot falls back here too.
        var monitor = NativeMethods.MonitorFromPoint(
            new NativeMethods.Point(cursorX, cursorY),
            NativeMethods.MonitorDefaultToNearest);
        var info = new NativeMethods.MonitorInfo
        {
            Size = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MonitorInfo>(),
        };

        if (monitor == IntPtr.Zero || !NativeMethods.GetMonitorInfo(monitor, ref info))
        {
            return;
        }

        // Monitor rects are physical pixels; WPF positions windows in DIPs of the target
        // monitor's DPI. The conversion lives in PanelPlacement so the mixed-DPI arithmetic is
        // testable.
        var work = info.Work;
        var targetScale = NativeMethods.MonitorScale(monitor);
        var (width, height) = FitPanelToWorkArea(work, targetScale);
        var (left, top) = mode == "CursorAnchor"
            ? PanelPlacement.PlaceNearCursor(
                cursorX,
                cursorY,
                work.Left,
                work.Top,
                work.Right - work.Left,
                work.Bottom - work.Top,
                width,
                height,
                targetScale)
            : PanelPlacement.CenterIn(
                work.Left,
                work.Top,
                work.Right - work.Left,
                work.Bottom - work.Top,
                width,
                height,
                targetScale);

        Left = left;
        Top = top;
    }

    private (double Width, double Height) FitPanelToWorkArea(NativeMethods.Rect work, double scale)
    {
        PanelPlacement.ConstrainToWorkArea(this, work.Right - work.Left, work.Bottom - work.Top,
            scale, _normalMinWidth, _normalMinHeight);
        // Apply after replacing the old cap, so a larger destination can restore the preference.
        Width = _preferredPanelWidth;
        Height = _preferredPanelHeight;
        return PanelPlacement.FitSize(_preferredPanelWidth, _preferredPanelHeight,
            work.Right - work.Left, work.Bottom - work.Top, scale);
    }

    /// <summary>Persists position and preferred size, never a temporary monitor fit (A5).</summary>
    private void SaveGeometry()
    {
        if (WindowState != WindowState.Normal || ActualWidth <= 0 || ActualHeight <= 0)
        {
            return;
        }

        // A work-area cap can resize the HWND (and WPF's Width/Height) without a user resize.
        // Keep the saved preference on each capped axis, but remember genuine smaller resizes.
        RememberPreferredPanelSize();
        // Position remains physical pixels; preferred size remains DPI-independent DIPs.
        var scale = DpiScale > 0 ? DpiScale : 1.0;
        _noteGeometry?.Invoke(Left * scale, Top * scale, _preferredPanelWidth, _preferredPanelHeight);
    }

    /// <summary>
    /// Fits and centres <paramref name="window"/> on the panel's monitor. The settings window
    /// appears before the panel's hide is composited; fitting before that first frame avoids
    /// exposing an oversized settings window during the transition.
    /// </summary>
    public void CenterOverPanel(Window window)
    {
        var scale = DpiScale > 0 ? DpiScale : 1.0;
        var point = new NativeMethods.Point((int)(Left * scale), (int)(Top * scale));
        var monitor = NativeMethods.MonitorFromPoint(point, NativeMethods.MonitorDefaultToNearest);
        var info = new NativeMethods.MonitorInfo
        {
            Size = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MonitorInfo>(),
        };

        if (monitor == IntPtr.Zero || !NativeMethods.GetMonitorInfo(monitor, ref info))
        {
            return;
        }

        var targetScale = NativeMethods.MonitorScale(monitor);
        var work = info.Work;
        var (width, height) = window is SettingsWindow settingsWindow
            ? settingsWindow.FitToWorkArea(work.Right - work.Left, work.Bottom - work.Top, targetScale)
            : PanelPlacement.ConstrainToWorkArea(window,
                work.Right - work.Left, work.Bottom - work.Top, targetScale);
        var (left, top) = PanelPlacement.CenterIn(
            work.Left, work.Top, work.Right - work.Left, work.Bottom - work.Top,
            width, height, targetScale);
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = left;
        window.Top = top;
    }

    /// <summary>Window inventory for the save-dialog flash reports (positions only, no content).</summary>
    private void LogVisibleWindows(string context)
    {
        try
        {
            var list = Application.Current.Windows
                .OfType<Window>()
                .Where(w => w.IsVisible)
                .Select(w => $"{w.GetType().Name}@{w.Left:0},{w.Top:0} topmost={w.Topmost}");
            AppLog.Write($"{context}: {string.Join(" | ", list)}");
        }
        catch (Exception ex)
        {
            AppLog.Error("Log windows", ex);
        }
    }

    /// <summary>右键图片条目：把历史里的 PNG 另存为文件（A4）。</summary>
    private void SaveImageAs(ClipItem item)
    {
        if (string.IsNullOrWhiteSpace(item.ImagePath) || !System.IO.File.Exists(item.ImagePath))
        {
            FluentMessageWindow.Toast(L.Get("ImageSave.Missing"), SymbolRegular.Warning24, L.Get("ImageSave.Failed"), owner: this);
            return;
        }

        var name = item.ImageWidth > 0 && item.ImageHeight > 0
            ? L.Format("ImageSave.NameDimensions", item.ImageWidth, item.ImageHeight)
            : L.Get("ImageSave.Name");

        // Open the dialog only after the menu has fully closed and the panel is idle again:
        // doing it inside the menu click made the menu, the panel and the dialog flash over each
        // other at different screen positions.
        var generation = _panelSession.Generation;
        Dispatcher.BeginInvoke(
            new Action(() =>
            {
                if (IsCurrentPanelSession(generation))
                {
                    ShowSaveImageDialog(item, name);
                }
            }),
            DispatcherPriority.ApplicationIdle);
    }

    private void ShowSaveImageDialog(ClipItem item, string fileName)
    {
        if (!IsVisible)
        {
            return;
        }

        var generation = _panelSession.Generation;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = L.Get("ImageSave.Title"),
            Filter = L.Get("ImageSave.Filter"),
            DefaultExt = ".png",
            FileName = fileName,
            AddExtension = true,
            OverwritePrompt = true,
        };

        // The save dialog deactivates the panel; without the suppression the panel hides behind
        // it and stays hidden after the dialog closes (same mechanism as the old D-C-01).
        using var scope = SuppressAutoHide();

        // A topmost panel over a shell dialog fights the dialog for the top of the z-order, which
        // shows up as windows flashing between monitors. Drop topmost for the dialog's lifetime.
        var wasTopmost = Topmost;
        Topmost = false;
        LogVisibleWindows("before save dialog");
        try
        {
            if (!IsPanelPinned)
            {
                ForceForeground();
            }

            var confirmed = SaveImageDialogOwner.Show(IsPanelPinned, this, owner => dialog.ShowDialog(owner));
            if (confirmed != true)
            {
                return;
            }

            if (ImageStore.SaveAs(item.ImagePath!, dialog.FileName))
            {
                AppLog.Write("Image saved");
                FluentMessageWindow.Toast(
                    L.Format("ImageSave.SavedMessage", System.IO.Path.GetFileName(dialog.FileName)),
                    SymbolRegular.Checkmark24,
                    L.Get("ImageSave.Saved"), owner: this);
            }
            else
            {
                FluentMessageWindow.Toast(
                    L.Get("ImageSave.FailedMessage"),
                    SymbolRegular.Warning24,
                    L.Get("ImageSave.Failed"), owner: this);
            }
        }
        finally
        {
            LogVisibleWindows("after save dialog");
            if (IsCurrentPanelSession(generation))
            {
                Topmost = wasTopmost;
                RestoreOwnerFocusIfAllowed(generation, closedOutside: false);
            }
        }
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(hwnd)?.AddHook(PanelWindowProc);
        var style = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GwlExStyle).ToInt64();
        NativeMethods.SetWindowLongPtr(
            hwnd,
            NativeMethods.GwlExStyle,
            new IntPtr(style | NativeMethods.WsExToolWindow));
        // The panel starts in the ordinary activatable band. Once a pinned panel loses the
        // foreground, PanelSession enables WS_EX_NOACTIVATE until a deliberate panel control
        // interaction or explicit re-show restores activation.
        SetPanelNoActivate(false);

        // Keep DWM's frame area, but pin its colour to the panel surface: the default border
        // colour differs between active and inactive windows (the 8px light band that appeared
        // after right-clicking), while DWMWA_COLOR_NONE made that area transparent and let the
        // desktop shine through. A fixed colour keeps the frame identical in every state.
        // Fix the system border colour so an inactive frame cannot turn into a light line; the
        // acrylic surface stays the window background.
        NativeMethods.SetBorderColor(hwnd, Platform.FrameBorder.CurrentColor);
        NativeMethods.SetRoundCorners(hwnd);

        // The WPF-UI FluentWindow internals applied the acrylic backdrop and the resize chrome;
        // with the plain Window both are explicit. CaptionHeight stays 0: the panel is never
        // dragged by a title bar (it has its own placement modes), so the caption can never
        // turn into a draggable native title area.
        System.Windows.Shell.WindowChrome.SetWindowChrome(this, new System.Windows.Shell.WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = new Thickness(6),
            GlassFrameThickness = new Thickness(0),
            UseAeroCaptionButtons = false,
        });
        try
        {
            WindowBackdrop.ApplyBackdrop(this, WindowBackdropType.Acrylic);
        }
        catch (Exception ex)
        {
            // Losing the acrylic is cosmetic; the panel surface brush still paints.
            AppLog.Error("Apply panel acrylic", ex);
        }

        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        DpiScale = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_allowClose)
        {
            HistoryList.StopThumbnailUpdates();
            // Real close (app exit): the idle-path save queued on hide can be dropped by
            // shutdown, so persist the final geometry synchronously (R12-F-03).
            SaveGeometry();
            return;
        }

        e.Cancel = true;
        RequestPanelHide(PanelHideReason.Explicit);
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // While the IME owns the key, Enter/Escape/Down belong to the composition (commit,
        // cancel, candidate selection). Do not run a panel command over it.
        if (PanelKeyRouting.ShouldLetImeHandle(e.Key, _searchCompositionActive))
        {
            return;
        }

        if (TryHandleFilterTimingKey(e.Key, Keyboard.Modifiers, e.IsRepeat))
        {
            e.Handled = true;
            return;
        }

        var mouseMenuOpen = _openMenu is { FocusFirstRowOnShow: false, IsClosingOrClosed: false };
        switch (e.Key)
        {
            case Key.Escape:
                if (_openMenu is { IsClosingOrClosed: false } openMenu && (mouseMenuOpen || openMenu.IsVisible))
                {
                    openMenu.Close();
                    e.Handled = true;
                    break;
                }

                RequestPanelHide(PanelHideReason.Explicit);
                e.Handled = true;
                break;
            case Key.Enter:
                // A focused button (settings/close/filter/row action) owns Enter: without this
                // guard the tunnel pasted the selected row instead of invoking the button.
                var button = FindAncestor<ButtonBase>(e.OriginalSource as DependencyObject)
                    ?? FindAncestor<ButtonBase>(Keyboard.FocusedElement as DependencyObject);
                if (mouseMenuOpen)
                {
                    e.Handled = button is null or Controls.HistoryActionButton;
                }
                else if (ViewModel.CanInteractWithHistory && PanelKeyRouting.ShouldPasteOnEnter(
                        _searchCompositionActive, button is not null, e.IsRepeat))
                {
                    ViewModel.PasteSelectedCommand.Execute(null);
                    e.Handled = true;
                }

                break;
            // F-01: the tunnel runs before the search box sees the key, so an unscoped Delete
            // deleted the selected history row while the user was only editing the query.
            case Key.Delete when ViewModel.SelectedItem is not null
                && !PanelKeyScoping.IsRoutedToTextEditor(e.OriginalSource, Keyboard.FocusedElement):
                if (!mouseMenuOpen) ViewModel.DeleteCommand.Execute(ViewModel.SelectedItem);
                e.Handled = true;
                break;
            case Key.F when Keyboard.Modifiers == ModifierKeys.Control:
                SearchBox.Focus();
                SearchBox.SelectAll();
                e.Handled = true;
                break;
            case Key.P when Keyboard.Modifiers == ModifierKeys.Control && ViewModel.SelectedItem is not null:
                if (!mouseMenuOpen) ViewModel.TogglePinCommand.Execute(ViewModel.SelectedItem);
                e.Handled = true;
                break;
            case Key.Apps when ViewModel.SelectedItem is not null:
            // F10 arrives as a system key in WPF (Key.System + SystemKey), so both forms are
            // required; the Key.F10 case alone never fired.
            case Key.F10 when Keyboard.Modifiers == ModifierKeys.Shift && ViewModel.SelectedItem is not null:
            case Key.System when e.SystemKey == Key.F10
                && Keyboard.Modifiers == ModifierKeys.Shift
                && ViewModel.SelectedItem is not null:
                if (!mouseMenuOpen) OpenClipMenuForSelectedItem();
                e.Handled = true;
                break;
        }
    }

    private void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // The IME draws its composition glyphs over the box while TextBox.Text is still empty,
        // so waiting for TextChanged would leave the hint showing through the composing text.
        if (e.Key == Key.ImeProcessed)
        {
            if (PanelKeyRouting.IsCompositionCancellation(e.Key, e.ImeProcessedKey, _searchCompositionActive))
            {
                _searchCompositionActive = false;
                UpdateSearchPlaceholder();
            }
            else
            {
                SearchPlaceholder.Visibility = Visibility.Collapsed;
            }

            return;
        }

        if (PanelKeyRouting.IsCompositionCancellation(e.Key, e.ImeProcessedKey, _searchCompositionActive))
        {
            // Some IMEs route Escape as ImeProcessed and do not raise a final TextInput event for
            // cancellation. Clear composition state and restore the empty-search hint either way.
            _searchCompositionActive = false;
            UpdateSearchPlaceholder();
            return;
        }

        if (PanelKeyRouting.ShouldLetImeHandle(e.Key, _searchCompositionActive))
        {
            return;
        }

        if (e.Key == Key.Down)
        {
            e.Handled = true;
            if (!ViewModel.CanInteractWithHistory) return;
            HistoryList.Focus();
            if (ViewModel.SelectedItem is null)
            {
                HistoryList.SelectFirstRow();
            }
        }

        // Esc/Enter are handled by Window_PreviewKeyDown, which tunnels before this handler
        // ever runs — the old branches here were dead code (D-C-07).
    }

    /// <summary>
    /// Keeps the search hint in sync with what the box actually contains. This covers committed
    /// typing, pasting and programmatic clears; the IME composition case is handled in
    /// <see cref="SearchBox_PreviewKeyDown"/> because a composition does not touch
    /// <c>TextBox.Text</c> until the user commits it.
    /// </summary>
    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateSearchPlaceholder();

    /// <summary>
    /// A cancelled composition leaves the text unchanged, and with it the hint hidden; restoring
    /// on focus loss keeps an empty box from looking blank.
    /// </summary>
    private void SearchBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // A composition abandoned by a focus change may never raise its final TextInput event.
        _searchCompositionActive = false;
        UpdateSearchPlaceholder();
    }

    private void UpdateSearchPlaceholder()
        => SearchPlaceholder.Visibility = SearchBox.Text.Length == 0
            ? Visibility.Visible
            : Visibility.Collapsed;

    /// <summary>
    /// True when the pointer is over this panel's search box, in screen pixels. Used by the
    /// floating-bar coordinator: inside our own process the UIA gate cannot classify the target,
    /// so the panel answers for it. Without this the search box was the one text field in the app
    /// where press-and-hold did nothing.
    /// </summary>
    public bool IsPointerOverSearchBox()
    {
        if (!IsVisible || !SearchBox.IsVisible)
        {
            return false;
        }

        if (!NativeMethods.GetCursorPos(out var cursor))
        {
            return false;
        }

        try
        {
            // Both corners go through PointToScreen so the rectangle is physical on every monitor
            // scale; mixing a physical origin with DIP extents mis-answered at 125%/150% (F-010).
            var topLeft = SearchBox.PointToScreen(new System.Windows.Point(0, 0));
            var bottomRight = SearchBox.PointToScreen(new System.Windows.Point(SearchBox.ActualWidth, SearchBox.ActualHeight));
            var left = Math.Min(topLeft.X, bottomRight.X);
            var right = Math.Max(topLeft.X, bottomRight.X);
            var top = Math.Min(topLeft.Y, bottomRight.Y);
            var bottom = Math.Max(topLeft.Y, bottomRight.Y);
            return cursor.X >= left && cursor.X <= right && cursor.Y >= top && cursor.Y <= bottom;
        }
        catch (InvalidOperationException)
        {
            // The box has no presentation source yet (panel closing): treat as "not over it".
            return false;
        }
    }

    /// <summary>
    /// Inserts a clip into the search box at the caret, replacing the selection. This is the
    /// paste path for a gesture that started in this panel's own search box: sending Ctrl+V to
    /// ourselves is refused by the self-paste guard, and the box already has the focus, so the
    /// text goes in directly. Returns false for clips that cannot become search text.
    /// </summary>
    public bool InsertIntoSearchBox(ClipItem item)
    {
        if (!IsVisible)
        {
            return false;
        }

        var text = item.Kind switch
        {
            ClipKind.Text => item.Text,
            ClipKind.Files when item.FilePaths.Count > 0 => item.FilePaths[0],
            _ => null,
        };

        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        // One line only: the search treats the text as a single query, and a pasted multi-line
        // clip would otherwise put line breaks in a single-line box.
        var newline = text.IndexOfAny(['\r', '\n']);
        var single = (newline < 0 ? text : text[..newline]).Trim();
        if (single.Length == 0)
        {
            return false;
        }

        var start = SearchBox.SelectionStart;
        var length = SearchBox.SelectionLength;
        SearchBox.Text = SearchBox.Text.Remove(start, length).Insert(start, single);
        SearchBox.CaretIndex = start + single.Length;
        SearchBox.Focus();
        return true;
    }

    private void HistoryViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.Items)) ObserveHistoryItems();
        if (e.PropertyName == nameof(MainViewModel.CanInteractWithHistory) && !ViewModel.CanInteractWithHistory)
            InvalidateHistoryInteraction();
    }

    private void ObserveHistoryItems()
    {
        if (!ReferenceEquals(_observedHistoryItems, ViewModel.Items))
        {
            if (_observedHistoryItems is not null)
                _observedHistoryItems.CollectionChanged -= HistoryItems_CollectionChanged;
            _observedHistoryItems = ViewModel.Items;
            _observedHistoryItems.CollectionChanged += HistoryItems_CollectionChanged;
        }
        InvalidateHistoryInteraction();
    }

    private void HistoryItems_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => InvalidateHistoryInteraction();

    private void InvalidateHistoryInteraction()
    {
        _historyEpoch++;
        // Keep an unclaimed native press so Down can reject its old history epoch.
        _pinnedRowPress = null;
        HistoryList.CancelPointerGesture();
        HistoryHoverPreview.Cancel(this);
        ClearPointerOver();
        _selectionBeforeRightClick = null;
        ClosePanelMenuWithoutActivation();
    }

    private ClipItemViewModel? _pointerOverItem;

    /// <summary>
    /// Drops the one tracked hover when the list shifts or the panel shows. Scanning every row
    /// on every collection notification made a type switch quadratic, and missed a removed
    /// row entirely. Keep the instance so recycling/removal clears that row too.
    /// </summary>
    private void ClearPointerOver()
    {
        if (_pointerOverItem is { } row)
        {
            row.IsPointerOver = false;
            _pointerOverItem = null;
        }
    }

    private void HistoryItem_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (sender is System.Windows.Controls.ListBoxItem { Content: ClipItemViewModel row }
            && ReferenceEquals(ViewModel.FindCurrentItem(row.Id), row))
        {
            ClearPointerOver();
            _pointerOverItem = row;
            row.IsPointerOver = true;
        }
    }

    private void HistoryItem_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (sender is System.Windows.Controls.ListBoxItem { Content: ClipItemViewModel row }
            && ReferenceEquals(_pointerOverItem, row))
        {
            ClearPointerOver();
        }
    }

    /// <summary>
    /// WPF's ListBoxItem selects itself on right-button-down before any of our handlers run.
    /// A right-click is only a menu request, so the previous selection is captured here and
    /// restored when the menu opens — otherwise every right-click repainted the panel (the
    /// selected card moved to the row under the cursor).
    /// </summary>
    private void HistoryList_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        _selectionBeforeRightClick = HistoryList.SelectedRow;

        // Swallow the down event: ListBoxItem's default handler would select the row right now,
        // painting the panel before the menu even exists. The menu itself opens from
        // ContextMenuOpening on right-button-up, which is unaffected.
        e.Handled = true;
    }

    private void HistoryList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (!ViewModel.CanInteractWithHistory)
        {
            e.Handled = true;
            return;
        }
        if (e.OriginalSource is not DependencyObject source)
        {
            return;
        }

        // Walk to the row through ElementTree: highlighted titles are Runs (ContentElements),
        // which ContainerFromElement cannot always bridge — right-clicking the highlighted text
        // used to silently produce no menu.
        if (FindAncestor<ListBoxItem>(source) is not ListBoxItem container
            || container.DataContext is not ClipItemViewModel item)
        {
            // Outside any row (group header, empty list): no menu. Keyboard invocation is handled
            // in Window_PreviewKeyDown for the selected row instead.
            return;
        }

        e.Handled = true;
        if (NativeMethods.GetCursorPos(out var cursor))
        {
            OpenClipContextMenu(item, cursor.X, cursor.Y);
            return;
        }

        // GetCursorPos can fail while the input queue is busy; fall back to the row's on-screen
        // position instead of swallowing the right-click without a trace.
        AppLog.Write("ContextMenu: GetCursorPos failed, falling back to the row rect");
        var atRow = container.PointToScreen(new Point(container.ActualWidth / 2, container.ActualHeight / 2));
        OpenClipContextMenu(item, (int)atRow.X, (int)atRow.Y);
    }

    /// <summary>
    /// Opens the action menu for one specific clip, anchored at a physical-pixel screen point.
    /// The actions and the clip are captured now: by the time an entry is clicked the selection
    /// may have moved on, and the runner must act on the clip the user right-clicked. The menu is
    /// a TrayMenuWindow; activating it deactivates this panel, so auto-hide is suppressed for
    /// exactly the menu's lifetime — FluentWindow.Closed is a reliable release point, unlike the
    /// native ContextMenu's Closed (measured: never raised for programmatic closes).
    /// </summary>
    private TrayMenuWindow? OpenClipContextMenu(ClipItemViewModel item, int anchorX, int anchorY, bool fromKeyboard = false)
    {
        var generation = _panelSession.Generation;
        var showRequest = _panelShowRequestVersion;
        var historyEpoch = _historyEpoch;
        var menuVersion = _clipMenuRequestVersion;
        bool IsRequestCurrent() => IsCurrentPanelShow(generation, showRequest) && historyEpoch == _historyEpoch
            && menuVersion == _clipMenuRequestVersion
            && ViewModel.CanInteractWithHistory && ReferenceEquals(ViewModel.FindCurrentItem(item.Id), item);
        if (!IsRequestCurrent()) return null;
        menuVersion = ++_clipMenuRequestVersion;
        var model = item.Model;
        var settings = _settings();
        var plainText = model.Kind == ClipKind.Text
            ? BindPlainTextPaste(model, settings.PasteOnClick, fromKeyboard, IsRequestCurrent) : default;

        // A recycled container/right-click must never put an old snapshot's row back into
        // the new list. Preserve only a selection that is still in the active snapshot.
        if (!fromKeyboard && _selectionBeforeRightClick is ClipItemViewModel previous)
        {
            HistoryList.SelectedRow = ViewModel.FindCurrentItem(previous.Id);
        }

        _selectionBeforeRightClick = null;
        AppLog.Write($"Clip menu open: clip={item.Id}, kind={item.Kind}, anchor={anchorX},{anchorY}");

        // The rows come from a pure builder so the menu contents (including the optional Bing
        // action) are covered by tests instead of a desktop run.
        var entries = new List<TrayMenuEntry>();
        foreach (var row in ClipMenuBuilder.Build(model, settings))
        {
            switch (row.Kind)
            {
                case ClipMenuActionKind.PasteAsPlainText:
                    entries.Add(TrayMenuEntry.Item(
                        row.Title,
                        plainText.Dispatch,
                        icon: MenuGlyph(SymbolRegular.TextDescription24)) with { PrepareAction = plainText.Prepare });
                    break;
                case ClipMenuActionKind.SaveImageAs:
                    entries.Add(TrayMenuEntry.Item(
                        row.Title,
                        () => SaveImageAs(model),
                        icon: MenuGlyph(SymbolRegular.Save24)));
                    break;
                case ClipMenuActionKind.SearchWithBing:
                    entries.Add(TrayMenuEntry.Item(
                        row.Title,
                        () => SearchWithBing(model.Text ?? string.Empty),
                        icon: MenuGlyph(SymbolRegular.Search24)));
                    break;
            }
        }

        entries.AddRange(BuildCollectionItemMenuEntries(item.Id));
        // Close raises synchronous notifications before TrayMenuWindow invokes an Action.
        // Recheck the captured request there too, including every collection entry, without
        // tying the captured row to whatever happens to be selected when the action runs.
        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            if (entry.Action is { } action)
                entries[index] = entry with { Action = () => { if (IsRequestCurrent()) action(); } };
        }

        // Replace the current menu instead of stacking a new one: with non-activating menus no
        // Deactivated closes the old window, and the old one's ShowAt may still be queued.
        if (_openMenu is { } previousMenu)
        {
            previousMenu.Close();
        }
        if (!IsRequestCurrent()) return null;

        var menu = TrayMenuWindow.Create(entries, width: 0);
        menu.Owner = this;
        menu.FocusFirstRowOnShow = fromKeyboard;
        // No selection change: right-clicking is only a request for the menu. Selecting the row
        // painted its card lighter (measured 38 -> 47), which read as the panel changing under
        // the cursor. The menu actions capture the item directly, so selection is not needed.

        QueuePanelMenuShow(menu, new Point(anchorX, anchorY), aboveCursor: false,
            IsRequestCurrent, "Open clip menu");
        if (!fromKeyboard && item.IsPointerOver && ReferenceEquals(_openMenu, menu) && !menu.IsClosingOrClosed)
        {
            _menuAnchorItem = item;
            item.IsMenuAnchor = true;
        }

        return menu;
    }

    /// <summary>Keyboard invocation (menu key / Shift+F10) anchors at the selected row's right edge.</summary>
    private void OpenClipMenuForSelectedItem()
    {
        var item = ViewModel.SelectedItem is { } selected ? ViewModel.FindCurrentItem(selected.Id) : null;
        if (item is null)
        {
            return;
        }

        NativeMethods.Point anchor;
        if (HistoryList.ContainerFromRow(item) is ListBoxItem container)
        {
            var screen = container.PointToScreen(new Point(container.ActualWidth, 0));
            anchor = new NativeMethods.Point((int)screen.X, (int)screen.Y);
        }
        else if (!NativeMethods.GetCursorPos(out anchor))
        {
            return;
        }

        OpenClipContextMenu(item, anchor.X, anchor.Y, fromKeyboard: true);
    }

    /// <summary>Compact source filter: a funnel button with a menu instead of a wide dropdown.</summary>
    private void SourceFilter_Click(object sender, RoutedEventArgs e)
    {
        var generation = _panelSession.Generation;
        var showRequest = _panelShowRequestVersion;
        var historyEpoch = _historyEpoch;
        var publication = ViewModel.PublishedHistoryGeneration;
        bool Current() => IsCurrentPanelShow(generation, showRequest) && historyEpoch == _historyEpoch
            && ViewModel.CanInteractWithHistory && publication == ViewModel.PublishedHistoryGeneration;
        if (sender is not FrameworkElement anchor || !Current()) return;
        // Anchor at the top-left footer corner before taking a menu lifetime. A disconnected
        // button cannot be placed on screen and must not suppress auto-hide.
        Rect buttonBounds;
        try
        {
            buttonBounds = new Rect(anchor.PointToScreen(new Point()),
                anchor.PointToScreen(new Point(anchor.ActualWidth, anchor.ActualHeight)));
        }
        catch (InvalidOperationException exception)
        {
            AppLog.Error("Resolve source menu anchor", exception);
            return;
        }

        var entries = new List<TrayMenuEntry>();
        foreach (var source in ViewModel.SourceOptions)
        {
            // Selection is a semantic ID; labels are startup-localized display text only.
            var value = source.Id;
            var selected = ViewModel.SelectedSource == value;
            entries.Add(TrayMenuEntry.Item(source.Label, () =>
                {
                    if (Current()) ViewModel.SelectedSource = value;
                },
                bold: selected,
                icon: selected ? MenuGlyph(SymbolRegular.Checkmark24) : null));
        }

        if (_openMenu is { } previousSourceMenu)
        {
            previousSourceMenu.Close();
        }

        var menu = TrayMenuWindow.Create(entries, width: 0);
        menu.Owner = this;
        var fromKeyboard = System.Windows.Input.InputManager.Current.MostRecentInputDevice
            is System.Windows.Input.KeyboardDevice;
        menu.FocusFirstRowOnShow = fromKeyboard;
        QueuePanelMenuShow(menu, buttonBounds.TopLeft, aboveCursor: true, Current, "Open source menu", buttonBounds);
    }

    /// <summary>Opens the clip's text as a Bing query in the default browser.</summary>
    private static void SearchWithBing(string text)
    {
        try
        {
            // The query is fully escaped, so the result is always an https URL; it still goes
            // through the scheme allow list because UseShellExecute honours any registered
            // protocol handler, and this is the one place ClipBar hands data to the shell.
            var url = SafeUrl.Normalize("https://www.bing.com/search?q=" + Uri.EscapeDataString(text));
            if (url is null)
            {
                AppLog.Write("Bing search refused: the composed URL did not pass the scheme check");
                return;
            }

            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Error("Open Bing search", ex);
        }
    }

    /// <summary>Built-in menu rows use the same 16 DIP symbol treatment as the tray menu.</summary>
    /// <remarks>
    /// The explicit size keeps the menu's pre-show measurement deterministic: a SymbolIcon's
    /// desired size before the window is loaded can fall back to zero, which would make the
    /// content-sized menu narrower than its rows.
    /// </remarks>
    private static UIElement MenuGlyph(SymbolRegular symbol) => new SymbolIcon
    {
        Symbol = symbol,
        Glyph = char.ConvertFromUtf32((int)symbol),
        FontSize = 16,
        Width = 16,
        Height = 16,
        Margin = new Thickness(0, 0, 8, 0),
        Foreground = ThemeBrushes.Resolve("TextFillColorSecondaryBrush", ThemeBrushes.SecondaryText),
    };

    /// <summary>
    /// Rounds the thumbnail's corners. A Border's CornerRadius cannot clip a child, so the
    /// clip geometry is rebuilt here whenever the image settles on a new size.
    /// </summary>
    private void Thumbnail_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Image image)
        {
            return;
        }

        var width = image.ActualWidth;
        var height = image.ActualHeight;
        if (width <= 0 || height <= 0)
        {
            image.Clip = null;
            return;
        }

        var radius = Math.Min(8, Math.Min(width, height) / 2);
        image.Clip = new System.Windows.Media.RectangleGeometry(
            new Rect(0, 0, width, height),
            radius,
            radius);
    }

    /// <summary>Drag the panel by any non-interactive area of its chrome.</summary>
    private void Panel_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        if (_openMenu is { IsVisible: true } openMenu)
        {
            // The mouse menu does not take activation, so clicking the panel must close it.
            openMenu.Close();
        }

        if (e.OriginalSource is DependencyObject source && IsInteractive(source))
        {
            return;
        }

        try
        {
            DragMove();

            // A drag only moves the panel for this session; "follow the mouse" still centres on
            // the cursor's monitor the next time it opens, and "remember" persists the new spot
            // through SaveGeometry. The old session-wide _userMoved pin made one click on the
            // panel chrome silently disable follow mode until restart.
        }
        catch (InvalidOperationException)
        {
        }
    }

    /// <summary>True when the click landed on something that must keep its own mouse handling.</summary>
    private static bool IsInteractive(DependencyObject source)
    {
        var current = source;
        while (current is not null && current is not Grid { Name: "RootPanel" })
        {
            switch (current)
            {
                case System.Windows.Controls.Primitives.ButtonBase:
                case System.Windows.Controls.Primitives.TextBoxBase:
                case System.Windows.Controls.Primitives.ScrollBar:
                case System.Windows.Controls.Primitives.Thumb:
                case ListBoxItem:
                case System.Windows.Controls.Primitives.Popup:
                // A group caption is chrome, not a drag handle: clicking it used to start
                // DragMove and swallow the click (D-C-04, measured 120,72 px drift).
                case GroupItem:
                    return true;
            }

            current = ElementTree.ParentOf(current);
        }

        return false;
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        // Keep the panel visible while the settings window prepares its first frame; it is
        // hidden by the settings window's reveal callback, not by this activation.
        using var scope = SuppressAutoHide();
        CancelPendingPanelOperations();
        ViewModel.OpenSettingsCommand.Execute(null);
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        RequestPanelHide(PanelHideReason.Explicit);
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match)
            {
                return match;
            }

            current = ElementTree.ParentOf(current);
        }

        return null;
    }
}
