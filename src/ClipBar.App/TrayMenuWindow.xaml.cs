using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using ClipBar.App.Platform;
using ClipBar.App.Services;
using Wpf.Ui.Controls;

namespace ClipBar.App;

/// <summary>
/// Fluent popup used as the tray/clip context menu: a solid-surface window that honours the
/// monitor DPI, instead of the default WPF ContextMenu popup (flat gray, blurry at 125%+).
/// Deliberately a plain <see cref="Window"/>, NOT a WPF-UI FluentWindow: the menu is a borderless
/// WS_EX_TOOLWINDOW popup that draws its whole surface itself, and the FluentWindow chrome came
/// only from the Application-level theme dictionary — when a menu was created during a theme
/// dictionary swap, the implicit style resolved to nothing, the WindowChrome never applied, and
/// DWM painted a native (light, system-themed) caption bar over the first menu row. With
/// WindowStyle=None on a plain Window there is no caption to paint, so that failure class is
/// structurally gone.
/// </summary>
public partial class TrayMenuWindow : Window
{
    private const double ScreenMargin = 6;

    private bool _autoWidth;
    private double _preferredWidth = 176;
    private bool _interactive;

    /// <summary>
    /// Focus the first enabled row once the menu is visible. Only for keyboard-invoked menus:
    /// a mouse right-click must not paint a "selected" row the user never selected (measured
    /// complaint), while Shift+F10 / menu-key users need a visible starting point.
    /// </summary>
    public bool FocusFirstRowOnShow { get; set; }

    /// <summary>Optional request-lifetime check before delayed menu activation.</summary>
    public Func<bool>? CanActivateOnShow { get; set; }

    /// <summary>
    /// Mouse-opened menus never take activation: the panel stays the active window, so its
    /// DWM frame/shadow never changes. The menu still receives mouse input; keyboard-invoked
    /// menus (Shift+F10 / menu key) activate normally so they can own keyboard focus.
    /// </summary>
    private bool _noActivate;

    // Deactivation fires *during* a close as focus leaves; calling Close() from inside that
    // notification throws "cannot call Close while the window is closing" (measured in the
    // automation harness), so every close trigger checks this flag first.
    private bool _closing;

    /// <summary>
    /// Dismisses a mouse-opened menu on any click outside it. The menu is WS_EX_NOACTIVATE on
    /// purpose (the panel keeps the foreground), so it never receives Deactivated and the
    /// window used to stay on screen when the user clicked elsewhere.
    /// </summary>
    private OutsideClickHook? _outsideClick;

    /// <summary>True once the window started closing; a queued ShowAt must not resurrect it.</summary>
    public bool IsClosingOrClosed => _closing;

    /// <summary>Vetoes both implicit and explicit owner activation on close.</summary>
    public bool PreventOwnerActivationOnClose { get; set; }

    internal Func<bool>? CanActivateOwnerOnClose { get; set; }

    public bool ClosedByOutsideClick { get; private set; }
    public bool ClosedOutside => ClosedByOutsideClick || ClosedByDeactivation;

    internal void CloseWithoutOwnerActivation()
    {
        if (!_closing)
        {
            PreventOwnerActivationOnClose = true;
            Close();
        }
    }

    internal void CloseFromOutsideClick()
    {
        ClosedByOutsideClick = true;
        CloseWithoutOwnerActivation();
    }

    private TrayMenuWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ApplyToolWindowStyle();
        Closed += (_, _) =>
        {
            _closing = true;
            _outsideClick?.Dispose();
            _outsideClick = null;
        };
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        _closing = true;
        PreventOwnerActivationOnClose = PreventOwnerActivationOnClose || CanActivateOwnerOnClose?.Invoke() == false;
        if (PanelDismissPolicy.ShouldDetachMenuOwner(PreventOwnerActivationOnClose, ClosedOutside))
        {
            Owner = null;
        }

        base.OnClosing(e);
    }

    /// <summary>Builds the menu from the supplied commands and shows it next to <paramref name="anchor"/>.</summary>
    /// <param name="entries">Rows to show; an entry without an action renders disabled.</param>
    /// <param name="width">Fixed window width in DIP, or 0 to size the window to its content.</param>
    public static TrayMenuWindow Create(IReadOnlyList<TrayMenuEntry> entries, double width = 176)
    {
        var window = new TrayMenuWindow
        {
            _autoWidth = width <= 0,
            _preferredWidth = width > 0 ? width : 176,
        };
        if (width > 0)
        {
            window.Width = width;
        }
        // Menus that mix icon and icon-less rows (e.g. the source menu: check-marked current
        // item + plain items) read aligned only if every label starts at the same x, so
        // icon-less rows reserve the same 24 DIP icon slot.
        var anyIcon = entries.Any(e => e.Icon is not null);
        if (width <= 0)
        {
            // Content-sized rows (the clip context menu): bounded so a long community action
            // title cannot stretch the popup across the panel. The width stays unset; ShowAt
            // measures the content and assigns both dimensions before the first frame.
            window.Width = double.NaN;
            window.MinWidth = 176;
            window.MaxWidth = 300;
        }

        foreach (var entry in entries)
        {
            if (entry.IsSeparator)
            {
                window.MenuPanel.Children.Add(new Border
                {
                    Height = 1,
                    Margin = new Thickness(6, 3, 6, 3),
                    Background = ThemeBrushes.Resolve("DividerStrokeColorDefaultBrush", ThemeBrushes.Divider),
                });
                continue;
            }

            var label = new System.Windows.Controls.TextBlock
            {
                Text = entry.Header,
                FontSize = AppTypography.BodySize,
                FontWeight = entry.Bold ? AppTypography.SemiBoldWeight : AppTypography.NormalWeight,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
                VerticalAlignment = VerticalAlignment.Center,
            };
            // A finite star column, not a horizontal StackPanel, measures the label at
            // the width actually left after icon/padding/gutter on narrow monitors.
            var content = new Grid();
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(anyIcon ? 24 : 0) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            if (entry.Icon is { } icon)
            {
                var iconSlot = new Border { ClipToBounds = true, Child = icon, HorizontalAlignment = HorizontalAlignment.Left };
                content.Children.Add(iconSlot);
            }
            Grid.SetColumn(label, 1);
            content.Children.Add(label);

            // Labels follow the row's state foreground, including the paired high-contrast
            // highlight text; a once-resolved brush would remain the normal text color.
            label.SetBinding(System.Windows.Controls.TextBlock.ForegroundProperty, new Binding(nameof(Control.Foreground))
            {
                RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(System.Windows.Controls.Button), 1),
            });
            // Monochrome glyphs need the same paired highlight foreground; leave image icons alone.
            if (entry.Icon is SymbolIcon symbolIcon)
            {
                symbolIcon.SetBinding(SymbolIcon.ForegroundProperty, new Binding(nameof(Control.Foreground))
                {
                    RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(System.Windows.Controls.Button), 1),
                });
            }
            var item = new System.Windows.Controls.Button
            {
                // TryFindResource instead of the indexer: a miss yields null and the button falls
                // back to the default style instead of throwing while the tray menu is opening.
                Style = window.TryFindResource("TrayMenuItem") as Style,
                Content = content,
                // An entry without an action (the "no actions fit" placeholder) is disabled.
                IsEnabled = entry.Action is not null || entry.PrepareAction is not null,
            };
            // The finite content Grid does not propagate its label as a UIA name.
            // Keep the full untrimmed name explicit for screen readers and UIA clients.
            System.Windows.Automation.AutomationProperties.SetName(item, entry.Header);

            var handler = entry.Action;
            var prepare = entry.PrepareAction;
            item.Click += (_, _) =>
            {
                if (window.IsClosingOrClosed)
                {
                    return;
                }

                var invoke = prepare?.Invoke() ?? handler;
                if (window.IsClosingOrClosed) return;
                window.Close();
                invoke?.Invoke();
            };
            window.MenuPanel.Children.Add(item);
        }

        return window;
    }

    /// <summary>Shows the menu anchored to the cursor, clamped to the cursor's monitor work area.</summary>
    /// <param name="cursorX">Cursor X in physical screen pixels (as returned by GetCursorPos).</param>
    /// <param name="cursorY">Cursor Y in physical screen pixels.</param>
    /// <param name="aboveCursor">Tray menus open above the cursor; a row context menu opens below-right.</param>
    public void ShowAt(int cursorX, int cursorY, bool aboveCursor = true)
    {
        if (_closing)
        {
            return;
        }

        var monitor = NativeMethods.MonitorFromPoint(
            new NativeMethods.Point(cursorX, cursorY),
            NativeMethods.MonitorDefaultToNearest);

        // Cursor and work area are physical pixels; WPF places windows in DIPs.
        var scale = NativeMethods.MonitorScale(monitor);
        var work = WorkAreaFor(monitor, scale);
        var anchorX = cursorX / scale;
        var anchorY = cursorY / scale;

        // Both dimensions, including the actual WPF maximums, are final before the first frame.
        FitToWorkArea(work.Width, work.Height);

        var width = double.IsNaN(Width) ? 176 : Width;
        var height = double.IsNaN(Height) ? 220 : Height;

        // Margins yield on work areas smaller than two margins plus one DIP.
        var marginX = Math.Min(ScreenMargin, Math.Max(0, (work.Width - width) / 2));
        var marginY = Math.Min(ScreenMargin, Math.Max(0, (work.Height - height) / 2));
        var left = aboveCursor ? anchorX - width : anchorX;
        var top = aboveCursor ? anchorY - height - marginY : anchorY + marginY;
        if (!aboveCursor && top + height > work.Bottom - marginY)
        {
            top = anchorY - height - marginY;
        }
        left = Math.Clamp(left, work.Left + marginX, Math.Max(work.Left + marginX, work.Right - width - marginX));
        top = Math.Clamp(top, work.Top + marginY, Math.Max(work.Top + marginY, work.Bottom - height - marginY));

        ShowPositioned(left, top);
    }

    /// <summary>
    /// Shows a footer source/collection menu relative to the entire button rectangle in
    /// physical screen pixels. Unlike ShowAt, only this entry uses the eight-row limit.
    /// </summary>
    public void ShowForButton(Rect buttonScreenRect)
    {
        if (_closing || buttonScreenRect.IsEmpty || !double.IsFinite(buttonScreenRect.X)
            || !double.IsFinite(buttonScreenRect.Y) || !double.IsFinite(buttonScreenRect.Width)
            || !double.IsFinite(buttonScreenRect.Height)) return;
        var monitor = NativeMethods.MonitorFromPoint(new NativeMethods.Point(
            (int)Math.Round(buttonScreenRect.Left + buttonScreenRect.Width / 2),
            (int)Math.Round(buttonScreenRect.Top + buttonScreenRect.Height / 2)), NativeMethods.MonitorDefaultToNearest);
        var scale = NativeMethods.MonitorScale(monitor);
        var workDips = WorkAreaFor(monitor, scale);
        var workPixels = new Rect(workDips.X * scale, workDips.Y * scale, workDips.Width * scale, workDips.Height * scale);
        var placement = FitForButton(buttonScreenRect, workPixels, scale);
        ShowPositioned(placement.Left, placement.Top);
    }

    /// <summary>Deterministic pre-show layout; inputs are physical pixels, output is WPF DIP.</summary>
    internal Rect FitForButton(Rect buttonScreenRect, Rect workPixels, double scale)
    {
        scale = double.IsFinite(scale) && scale > 0 ? scale : 1;
        var work = new Rect(workPixels.X / scale, workPixels.Y / scale, workPixels.Width / scale, workPixels.Height / scale);
        var button = new Rect(buttonScreenRect.X / scale, buttonScreenRect.Y / scale,
            buttonScreenRect.Width / scale, buttonScreenRect.Height / scale);
        FitToWorkArea(work.Width, work.Height); // Width first, at the destination monitor's DPI.
        var marginX = Math.Min(ScreenMargin, Math.Max(0, (work.Width - 1) / 2));
        var marginY = Math.Min(ScreenMargin, Math.Max(0, (work.Height - 1) / 2));
        var target = Math.Min(Height, 10 + 8 * 30d); // Border+padding and eight 30-DIP rows.
        var above = Math.Max(0, Math.Min(work.Height - 2 * marginY, button.Top - ScreenMargin - work.Top - marginY));
        var below = Math.Max(0, Math.Min(work.Height - 2 * marginY, work.Bottom - marginY - button.Bottom - ScreenMargin));
        var openAbove = target <= above || (target > below && above >= below);
        BoundHeightTo(Math.Max(1, Math.Min(target, openAbove ? above : below)));
        var left = Math.Clamp(button.Right - Width, work.Left + marginX, Math.Max(work.Left + marginX, work.Right - marginX - Width));
        var top = openAbove ? button.Top - ScreenMargin - Height : button.Bottom + ScreenMargin;
        top = Math.Clamp(top, work.Top + marginY, Math.Max(work.Top + marginY, work.Bottom - marginY - Height));
        return new Rect(left, top, Width, Height);
    }

    private void ShowPositioned(double left, double top)
    {
        // Both entry points retain the exact same activation, first-frame and dismissal path.
        foreach (var row in MenuPanel.Children.OfType<System.Windows.Controls.Button>())
        {
            row.Focusable = FocusFirstRowOnShow;
        }

        _noActivate = !FocusFirstRowOnShow;
        if (_noActivate)
        {
            ShowActivated = false;
        }

        // Position and size are final before the first frame; the window is also DWM-cloaked
        // until its content has rendered, so no half-painted frame can be seen. Activation is
        // deferred to after the uncloak (activating a cloaked window does nothing).
        Left = left;
        Top = top;
        Topmost = true;
        FlashFreeShow.Prepare(this, OnFirstFrameShown);
        Show();

        if (_noActivate)
        {
            // No activation means no Deactivated; watch the mouse instead. A click that is not
            // inside our rect (including one on the panel or the taskbar) closes the menu.
            var hwnd = new WindowInteropHelper(this).Handle;
            _outsideClick = OutsideClickHook.StartForPopup(
                () => !_closing && IsVisible,
                (x, y) => IsPointInside(hwnd, x, y),
                () =>
                {
                    if (!_closing)
                    {
                        AppLog.Write("Tray menu closed by outside click");
                        CloseFromOutsideClick();
                    }
                });
        }
    }

    /// <summary>
    /// Runs once the window is uncloaked: verify activation (the right-button-up can hand focus
    /// back to the owner), then give the first row keyboard focus. A menu that cannot become
    /// active is closed instead of being left on screen inert.
    /// </summary>
    private void OnFirstFrameShown()
    {
        // FlashFreeShow can deliver this after the originating request was invalidated.
        // Check even while hidden: stale requests must close without WPF owner hand-back.
        if (!MayCompleteShow() || !IsVisible)
        {
            return;
        }

        if (_noActivate)
        {
            // Mouse menu: leave the panel active; the menu works without owning the foreground.
            _interactive = true;
            return;
        }

        var hwnd = new WindowInteropHelper(this).Handle;
        CompleteShowActivation(ForceForeground,
            () => NativeMethods.GetForegroundWindow() == hwnd,
            () =>
            {
                if (MenuPanel.Children.OfType<System.Windows.Controls.Button>().FirstOrDefault(b => b.IsEnabled) is { } first)
                {
                    first.Focus();
                }
            });
    }

    private bool MayCompleteShow()
    {
        if (_closing)
        {
            return false;
        }

        var allowed = false;
        try
        {
            allowed = CanActivateOnShow?.Invoke() ?? true;
        }
        catch (Exception ex)
        {
            AppLog.Error("Menu activation request check", ex);
        }

        if (!allowed)
        {
            CloseWithoutOwnerActivation();
            return false;
        }

        // A predicate can run application code and close the menu reentrantly.
        return !_closing;
    }

    /// <summary>The shared activation sequence; native effects stay at the caller boundary.</summary>
    internal void CompleteShowActivation(Func<bool> forceForeground, Func<bool> hasForeground, Action focusFirstRow)
    {
        if (!MayCompleteShow())
        {
            return;
        }

        if (!forceForeground())
        {
            if (!MayCompleteShow())
            {
                return;
            }

            forceForeground();
        }

        // Activation can pump native messages and invalidate/close the request reentrantly.
        // A stale failed activation must not use the ordinary close path and hand back focus.
        if (!MayCompleteShow())
        {
            return;
        }

        _interactive = true;
        if (!hasForeground())
        {
            AppLog.Write("Menu shown but activation failed; closing instead of leaving it inert");
            CloseWithoutOwnerActivation();
            return;
        }

        // Keyboard focus: only menus opened from the keyboard get a highlighted first row.
        if (FocusFirstRowOnShow && MayCompleteShow())
        {
            focusFirstRow();
        }
    }

    /// <summary>Fits an unshown menu to a work area already converted to destination DIPs.</summary>
    internal void FitToWorkArea(double workWidth, double workHeight)
    {
        PanelPlacement.ConstrainToWorkArea(this, workWidth, workHeight, 1,
            minWidth: _autoWidth ? 176 : 0, margin: ScreenMargin);
        if (_autoWidth)
        {
            MaxWidth = Math.Min(300, MaxWidth);
        }

        // Re-measure from the preference, not a previous monitor's transient fitted width.
        MenuScroll.MaxHeight = double.PositiveInfinity;
        Width = Math.Min(_preferredWidth, MaxWidth);
        if (Content is FrameworkElement root)
        {
            root.Measure(new Size(_autoWidth ? MaxWidth : Width, double.PositiveInfinity));
            if (_autoWidth)
            {
                Width = Math.Clamp(Math.Ceiling(root.DesiredSize.Width), MinWidth, MaxWidth);
            }
        }

        BoundHeightTo(MenuHeightBound(workHeight));
    }

    /// <summary>
    /// F-08: the largest on-screen height a menu may take on a monitor whose work area is
    /// <paramref name="workAreaHeight"/> DIP tall — the placement margins stay free on both
    /// sides so the clamped menu still fits where ShowAt wants to put it.
    /// </summary>
    internal static double MenuHeightBound(double workAreaHeight)
        => Math.Max(1, workAreaHeight - (2 * ScreenMargin));

    /// <summary>
    /// Caps the menu at <paramref name="maxHeight"/>: taller content scrolls inside the bound
    /// instead of running off the screen. Called before the first frame, so no oversized
    /// flash is visible.
    /// </summary>
    internal void BoundHeightTo(double maxHeight)
    {
        MinHeight = Math.Min(MinHeight, maxHeight);
        MaxHeight = maxHeight;
        MenuScroll.MaxHeight = maxHeight;
        if (Content is FrameworkElement root)
        {
            root.Measure(new Size(double.IsNaN(Width) ? MaxWidth : Width, maxHeight));
            // Ceil can exceed a fractional-DIP cap; include the entire border/padding too.
            Height = Math.Min(maxHeight, Math.Max(1, Math.Ceiling(root.DesiredSize.Height)));
        }
        else
        {
            Height = maxHeight;
        }
    }

    /// <summary>True when a physical screen point falls inside the window's client frame.</summary>
    private static bool IsPointInside(IntPtr hwnd, int x, int y)
    {
        if (hwnd == IntPtr.Zero || !NativeMethods.GetWindowRect(hwnd, out var rect))
        {
            return false;
        }

        return x >= rect.Left && x < rect.Right && y >= rect.Top && y < rect.Bottom;
    }

    /// <summary>Monitor work area converted to DIPs with the monitor's own scale.</summary>
    private static Rect WorkAreaFor(IntPtr monitor, double scale)
    {
        var info = new NativeMethods.MonitorInfo
        {
            Size = Marshal.SizeOf<NativeMethods.MonitorInfo>(),
        };

        if (monitor == IntPtr.Zero || !NativeMethods.GetMonitorInfo(monitor, ref info))
        {
            var fallback = SystemParameters.WorkArea;
            return new Rect(fallback.Left, fallback.Top, fallback.Width, fallback.Height);
        }

        var work = info.Work;
        return new Rect(
            work.Left / scale,
            work.Top / scale,
            (work.Right - work.Left) / scale,
            (work.Bottom - work.Top) / scale);
    }

    private void ApplyToolWindowStyle()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var style = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GwlExStyle).ToInt64();
        if (_noActivate)
        {
            style |= NativeMethods.WsExNoActivate;
        }

        NativeMethods.SetWindowLongPtr(
            hwnd,
            NativeMethods.GwlExStyle,
            new IntPtr(style | NativeMethods.WsExToolWindow));

        // No DWM non-client rendering: a tool menu does not need the extra system frame and
        // drop shadow. On the acrylic panel that shadow read as the panel's border "growing"
        // when a menu opened over it. The menu draws its own 1 DIP rounded border instead.
        NativeMethods.SetNonClientRendering(hwnd, enabled: false);

        // The WPF-UI corner-preference attached property went away with FluentWindow; round
        // the corners directly through DWM so the menu keeps the system silhouette.
        NativeMethods.SetRoundCorners(hwnd);

        // White-edge fix: COLOR_NONE (the old RemoveSystemBorder) left the frame transparent,
        // so the light taskbar right under the tray menu shone through as a light band — the
        // panel's original defect. Pin the frame colour like the panel does; FrameBorder also
        // re-pins it on activation transitions, which repaint the frame with the default
        // (light) colour.
        FrameBorder.Pin(this);
    }

    /// <summary>
    /// Brings the menu to the foreground; the return value says whether it actually got there
    /// (checked against the real foreground window, not assumed from the call not throwing).
    /// </summary>
    private bool ForceForeground()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        var foreground = NativeMethods.GetForegroundWindow();
        var foregroundThread = NativeMethods.GetWindowThreadProcessId(foreground, out _);
        var currentThread = NativeMethods.GetCurrentThreadId();
        var attached = foregroundThread != currentThread
            && NativeMethods.AttachThreadInput(currentThread, foregroundThread, true);

        NativeMethods.BringWindowToTop(hwnd);
        NativeMethods.SetForegroundWindow(hwnd);

        if (attached)
        {
            NativeMethods.AttachThreadInput(currentThread, foregroundThread, false);
        }

        Activate();
        return NativeMethods.GetForegroundWindow() == hwnd;
    }

    /// <summary>
    /// True when the menu closed because it lost focus (click outside, app switch). The panel's
    /// owner-activation hand-back makes the panel active again even in that case, so the panel
    /// cannot decide from IsActive alone whether the user is still working in it.
    /// </summary>
    public bool ClosedByDeactivation { get; private set; }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        AppLog.Write($"Menu deactivated: interactive={_interactive}, closing={_closing}");
        if (_interactive && !_closing)
        {
            ClosedByDeactivation = true;
            CloseWithoutOwnerActivation();
        }
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape && !_closing)
        {
            AppLog.Write("Menu closed by Esc");
            Close();
            e.Handled = true;
        }
    }
}

/// <summary>One row of the tray menu; separators carry no action, and so does a disabled placeholder.</summary>
public sealed record TrayMenuEntry(string Header, Action? Action, bool IsSeparator = false, bool Bold = false, UIElement? Icon = null)
{
    // Capture synchronous request evidence before closing without running the command early.
    internal Func<Action>? PrepareAction { get; init; }

    public static TrayMenuEntry Separator() => new(string.Empty, null, IsSeparator: true);

    public static TrayMenuEntry Item(string header, Action action, bool bold = false, UIElement? icon = null) =>
        new(header, action, Bold: bold, Icon: icon);
}
