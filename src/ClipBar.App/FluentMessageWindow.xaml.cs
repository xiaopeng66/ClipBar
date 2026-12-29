using ClipBar.App.Localization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using ClipBar.App.Platform;
using ClipBar.App.Services;
using Wpf.Ui.Controls;

namespace ClipBar.App;

/// <summary>
/// In-app confirmation / notice dialog. Replaces the native Win32 MessageBox, whose grey
/// bevel-and-OK button chrome looks foreign next to the Fluent panel and settings window.
/// </summary>
public partial class FluentMessageWindow : Window
{
    private FluentMessageWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ApplyToolWindowStyle();
        // SizeToContent height is unbounded by itself: a long message could exceed the work area
        // and land partly off-screen. Cap to the monitor and let the body scroll (F-006).
        Loaded += (_, _) => ApplyWorkAreaHeightCap();
    }

    private void ApplyWorkAreaHeightCap()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            var monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MonitorDefaultToNearest);
            var info = new NativeMethods.MonitorInfo { Size = Marshal.SizeOf<NativeMethods.MonitorInfo>() };
            if (monitor == IntPtr.Zero || !NativeMethods.GetMonitorInfo(monitor, ref info))
            {
                return;
            }

            var scale = NativeMethods.MonitorScale(monitor);
            var workHeight = (info.Work.Bottom - info.Work.Top) / (scale <= 0 ? 1.0 : scale);
            MaxHeight = Math.Max(120, workHeight * 0.85);
        }
        catch (Exception)
        {
            // Placement must never break the dialog; the uncapped default still works.
        }
    }

    /// <summary>
    /// Set for a non-modal toast (D-C-06): DialogResult may only be assigned on a modal window,
    /// so the button handlers close the window instead.
    /// </summary>
    private bool _modal = true;

    /// <summary>
    /// The heading used to render inside the FluentWindow caption strip; the plain Window has
    /// no caption, so it is a visible row instead (collapsed when absent).
    /// </summary>
    private void SetHeading(string? heading)
    {
        if (string.IsNullOrWhiteSpace(heading))
        {
            HeadingText.Visibility = Visibility.Collapsed;
            return;
        }

        HeadingText.Text = heading;
        HeadingText.Visibility = Visibility.Visible;
    }

    /// <summary>Yes/No style confirmation; returns true only when the primary button is pressed.</summary>
    public static bool Confirm(Window? owner, string message, string? primary = null, string? secondary = null)
    {
        return ShowCore(owner, message, primary ?? L.Get("Common.OK"), secondary ?? L.Get("Common.Cancel"), SymbolRegular.Question24, null) == true;
    }

    /// <summary>
    /// Destructive confirmation scoped to clearing history. Enter and the default button
    /// choose the non-destructive action; the caller still receives true only on Clear.
    /// </summary>
    internal static bool ConfirmClearHistory(Window? owner, string message, string primary, string secondary)
        => ShowCore(owner, message, primary, secondary, SymbolRegular.Question24, null,
            cancelDefaultForClear: true) == true;

    internal void PrepareClearHistoryConfirmation()
    {
        PrimaryButton.IsDefault = false;
        SecondaryButton.IsDefault = true;
        PrimaryButton.Appearance = ControlAppearance.Secondary;
        PrimaryButton.SetResourceReference(StyleProperty, "AppDestructiveDialogButton");
        System.Windows.Input.FocusManager.SetFocusedElement(this, SecondaryButton);
        Glyph.Symbol = SymbolRegular.Warning24;
        Glyph.SetResourceReference(ForegroundProperty, "DestructiveActionForegroundBrush");
    }

    /// <summary>Single-button notice.</summary>
    public static void Notify(
        Window? owner,
        string message,
        SymbolRegular symbol = SymbolRegular.Info24,
        string? heading = null)
    {
        ShowCore(owner, message, L.Get("Common.OK"), null, symbol, heading);
    }

    /// <summary>
    /// Non-modal toast that closes itself after a few seconds. Used for paste failures: a modal
    /// dialog here would disable every thread window, including a panel the user re-opened while
    /// the paste was awaiting (D-C-06).
    /// </summary>
    internal static void ToastPasteOutcome(PasteOutcome outcome, bool automaticPaste, PasteFailure reason,
        Window? owner = null)
    {
        switch (outcome)
        {
            case PasteOutcome.CopyFailed:
                Toast(L.Get("Panel.CopyFailedMessage"), SymbolRegular.Warning24, L.Get("Panel.CopyFailedTitle"), owner: owner);
                break;
            case PasteOutcome.Cancelled:
                Toast(L.Get(reason == PasteFailure.KeysChanged ? "Panel.PasteCancelledKeys" : "Panel.PasteCancelledMessage"),
                    SymbolRegular.Warning24, L.Get("Panel.PasteCancelledTitle"), owner: owner);
                break;
            case PasteOutcome.CopiedOnly when automaticPaste:
                Toast(L.Get(CopyOnlyMessageKey(reason)), SymbolRegular.Info24, L.Get("Panel.CopiedTitle"), owner: owner);
                break;
        }
    }

    private static string CopyOnlyMessageKey(PasteFailure reason) => reason switch
    {
        PasteFailure.FocusUnavailable or PasteFailure.FocusChanged => "Panel.CopiedOnly.Focus",
        PasteFailure.FocusProbeUnavailable or PasteFailure.EnvironmentUnavailable => "Panel.CopiedOnly.FocusProbe",
        PasteFailure.TargetChanged or PasteFailure.ForegroundChanged or PasteFailure.ForegroundDenied => "Panel.CopiedOnly.Window",
        PasteFailure.PermissionDenied or PasteFailure.PermissionUnknown => "Panel.CopiedOnly.Permission",
        PasteFailure.KeysTimeout => "Panel.CopiedOnly.Keys",
        PasteFailure.SendFailed or PasteFailure.SendPartial => "Panel.CopiedOnly.Input",
        _ => "Panel.CopiedOnlyMessage",
    };

    public static void Toast(
        string message,
        SymbolRegular symbol = SymbolRegular.Info24,
        string? heading = null,
        TimeSpan? duration = null,
        string? actionLabel = null,
        Action? action = null,
        Window? owner = null)
    {
        // Z-order and activation are independent: feedback stays above a pinned panel without
        // taking the foreground from the paste target. A visible owner preserves that ordering
        // when the panel is activated or restores Topmost after a shell dialog.
        var window = new FluentMessageWindow { _modal = false, Topmost = true, ShowActivated = false };
        if (owner is { IsVisible: true } && new WindowInteropHelper(owner).Handle != IntPtr.Zero)
        {
            window.Owner = owner;
            if (owner is MainWindow panel)
            {
                var generation = panel.PanelSessionGeneration;
                window.TrackPassivePress(() => panel.IsVisible && panel.PanelSessionGeneration == generation
                    ? panel.SuppressAutoHideForOwnedInteraction() : null);
            }
        }
        window.Glyph.Symbol = symbol;
        window.MessageText.Text = message;
        window.PrimaryButton.Content = actionLabel ?? L.Get("Common.OK");
        if (action is not null)
        {
            // Runs after the built-in handler closed the (non-modal) window.
            window.PrimaryButton.Click += (_, _) => action();
        }
        window.SecondaryButton.Visibility = Visibility.Collapsed;
        window.SetHeading(heading);
        window.WindowStartupLocation = window.Owner is null
            ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;

        var timer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = duration ?? TimeSpan.FromSeconds(4),
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            window.Close();
        };
        window.Loaded += (_, _) => timer.Start();
        window.Closed += (_, _) => timer.Stop();
        FlashFreeShow.Prepare(window);
        // CenterScreen otherwise creates the HWND at a default monitor's DPI before moving
        // it to the mouse monitor. WPF's resulting DPI SetWindowPos omits NOACTIVATE, even
        // before SourceInitialized. Seed that monitor in DIP so creation starts at its DPI;
        // CenterScreen still determines the final position after SizeToContent has run.
        if (window.Owner is null && NativeMethods.GetCursorPos(out var pointer))
        {
            var monitor = NativeMethods.MonitorFromPoint(pointer, NativeMethods.MonitorDefaultToNearest);
            var info = new NativeMethods.MonitorInfo { Size = Marshal.SizeOf<NativeMethods.MonitorInfo>() };
            if (monitor != IntPtr.Zero && NativeMethods.GetMonitorInfo(monitor, ref info))
            {
                var scale = NativeMethods.MonitorScale(monitor);
                window.Left = (info.Work.Left + 1.0) / scale;
                window.Top = (info.Work.Top + 1.0) / scale;
            }
        }
        window.Show();
    }

    internal void TrackPassivePress(Func<IDisposable?> beginInteraction)
    {
        // A visible toast is not itself an interaction. Hold the frame only while its
        // action button has mouse capture, and release on cancellation as well as click.
        IDisposable? press = null;
        void Release()
        {
            var finished = press;
            press = null;
            finished?.Dispose();
        }

        PrimaryButton.GotMouseCapture += (_, args) =>
        {
            if (ReferenceEquals(args.OriginalSource, PrimaryButton)) press ??= beginInteraction();
        };
        PrimaryButton.LostMouseCapture += (_, args) =>
        {
            if (ReferenceEquals(args.OriginalSource, PrimaryButton)) Release();
        };
        Closed += (_, _) => Release();
    }

    private static bool? ShowCore(
        Window? owner,
        string message,
        string primary,
        string? secondary,
        SymbolRegular symbol,
        string? heading,
        bool cancelDefaultForClear = false)
    {
        var window = new FluentMessageWindow();
        window.Glyph.Symbol = symbol;
        if (cancelDefaultForClear)
        {
            window.PrepareClearHistoryConfirmation();
        }
        window.MessageText.Text = message;
        window.PrimaryButton.Content = primary;
        window.SetHeading(heading);

        if (secondary is null)
        {
            window.SecondaryButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            window.SecondaryButton.Content = secondary;
        }

        // The panel hides itself on deactivation; keep the dialog owned so the panel
        // does not vanish behind it.
        FlashFreeShow.Prepare(window);
        if (owner is not null && owner.IsVisible)
        {
            window.Owner = owner;
            return window.ShowDialog();
        }

        window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return window.ShowDialog();
    }

    private void ApplyToolWindowStyle()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var style = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GwlExStyle).ToInt64();
        // Passive feedback must remain nonactivating on mouse press too, not merely on
        // Show(). Confirmations retain normal activation and keyboard/accessibility focus.
        if (!_modal) style |= NativeMethods.WsExNoActivate;
        NativeMethods.SetWindowLongPtr(
            hwnd,
            NativeMethods.GwlExStyle,
            new IntPtr(style | NativeMethods.WsExToolWindow));

        if (!_modal && HwndSource.FromHwnd(hwnd) is { } source)
        {
            source.AddHook(PassiveNoticeWndProc);
            source.DpiChanged += (_, args) =>
            {
                // WPF clears RootVisual only after Closing handlers accept the close,
                // then removes the hidden owner. That can trigger another activating DPI
                // SetWindowPos on the dying HWND. There is no visual left to scale; keep
                // normal DPI handling while open, after canceled closes, and for dialogs.
                if (source.RootVisual is null) args.Handled = true;
            };
        }

        // Same policy as the menus/panel: draw the surface ourselves, so a temporary
        // active/inactive change cannot repaint a system frame over the panel behind it.
        NativeMethods.SetNonClientRendering(hwnd, enabled: false);
        NativeMethods.SetRoundCorners(hwnd);

        // White-edge fix (same as the tray menu): COLOR_NONE left the frame transparent and
        // the desktop shone through as a light band. Pin it like the panel does.
        FrameBorder.Pin(this);
    }

    private IntPtr PassiveNoticeWndProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (!_modal && message == 0x0021) // WM_MOUSEACTIVATE
        {
            handled = true;
            return new IntPtr(3); // MA_NOACTIVATE, not MA_NOACTIVATEANDEAT: deliver the action click.
        }
        return IntPtr.Zero;
    }

    private void Primary_Click(object sender, RoutedEventArgs e)
    {
        // Assigning DialogResult closes the modal window; calling Close() as well would
        // be a redundant second close. A toast is non-modal: DialogResult is illegal there.
        if (_modal)
        {
            DialogResult = true;
        }
        else
        {
            Close();
        }
    }

    private void Secondary_Click(object sender, RoutedEventArgs e)
    {
        if (_modal)
        {
            DialogResult = false;
        }
        else
        {
            Close();
        }
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape)
        {
            if (_modal)
            {
                DialogResult = false;
            }
            else
            {
                Close();
            }

            e.Handled = true;
        }
    }
}
