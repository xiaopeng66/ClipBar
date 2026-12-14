using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Shell;
using ClipBar.App.Localization;
using ClipBar.App.Platform;
using ClipBar.App.Services;
using ClipBar.App.ViewModels;
using ClipBar.Core.Clipboard;

namespace ClipBar.App;

public partial class CollectionManagerWindow : Window
{
    public CollectionManagerWindow(IClipRepository repository, Func<Task> changed)
    {
        InitializeComponent();
        ViewModel = new CollectionDialogViewModel(repository, changed);
        DataContext = ViewModel;
        CollectionDialogChrome.Attach(this);
        Loaded += async (_, _) => await ViewModel.RefreshAsync();
        Closing += (_, args) => args.Cancel = ViewModel.IsBusy;
    }

    public CollectionDialogViewModel ViewModel { get; }

    private async void Create_Click(object sender, RoutedEventArgs args)
    {
        args.Handled = true;
        await ViewModel.CreateAsync();
    }

    private async void Rename_Click(object sender, RoutedEventArgs args)
    {
        args.Handled = true;
        await ViewModel.RenameAsync();
    }

    private async void Delete_Click(object sender, RoutedEventArgs args)
    {
        args.Handled = true;
        if (ViewModel.HasSelection && FluentMessageWindow.Confirm(this, L.Get("Favorites.DeleteHint"), L.Get("Favorites.Delete")))
            await ViewModel.DeleteAsync();
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs args)
        => CollectionDialogChrome.TryDrag(this, args);

    private void Close_Click(object sender, RoutedEventArgs args) => Close();
}

internal static class CollectionDialogChrome
{
    private sealed record Minimums(double Width, double Height);
    private static readonly ConditionalWeakTable<Window, Minimums> NormalMinimums = new();

    internal static void TryDrag(Window window, MouseButtonEventArgs args)
    {
        if (args.ChangedButton != MouseButton.Left || args.ButtonState != MouseButtonState.Pressed
            || IsButtonSource(args.OriginalSource))
        {
            return;
        }

        try
        {
            window.DragMove();
        }
        catch (InvalidOperationException)
        {
            // Synthetic/late mouse routes can reach the surface after WPF has released the
            // native button state. A failed DragMove must never surface as an unhandled UI error.
        }
    }

    private static bool IsButtonSource(object? source)
    {
        if (source is not DependencyObject node)
        {
            return false;
        }

        for (DependencyObject? current = node; current is not null; current = ElementTree.ParentOf(current))
        {
            if (current is ButtonBase)
            {
                return true;
            }
        }

        return false;
    }

    internal static (double Width, double Height) FitToWorkArea(Window window,
        double workWidth, double workHeight, double scale)
    {
        var minimums = NormalMinimums.GetValue(window, candidate => new Minimums(candidate.MinWidth, candidate.MinHeight));
        var fitted = PanelPlacement.ConstrainToWorkArea(window, workWidth, workHeight, scale, minimums.Width, minimums.Height);
        // Collection dialogs are not eight-row menus and must not grow to the full monitor.
        // Keep their distinct reading heights, yielding minimums on a smaller work area.
        var heightCap = window is CollectionPickerWindow ? 440d : window is CollectionManagerWindow ? 520d : window.MaxHeight;
        window.MaxHeight = Math.Min(window.MaxHeight, heightCap);
        window.MinHeight = Math.Min(minimums.Height, window.MaxHeight);
        return (fitted.Width, Math.Min(fitted.Height, window.MaxHeight));
    }

    internal static void Attach(Window window)
    {
        _ = NormalMinimums.GetValue(window, candidate => new Minimums(candidate.MinWidth, candidate.MinHeight));
        FrameBorder.Pin(window);
        window.SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(window).Handle;
            var anchor = window.Owner is { } owner ? new WindowInteropHelper(owner).Handle : handle;
            var monitor = NativeMethods.MonitorFromWindow(anchor, NativeMethods.MonitorDefaultToNearest);
            var info = new NativeMethods.MonitorInfo { Size = Marshal.SizeOf<NativeMethods.MonitorInfo>() };
            if (monitor != IntPtr.Zero && NativeMethods.GetMonitorInfo(monitor, ref info))
                FitToWorkArea(window, info.Work.Right - info.Work.Left, info.Work.Bottom - info.Work.Top,
                    NativeMethods.MonitorScale(monitor));
            NativeMethods.SetRoundCorners(handle);
            WindowChrome.SetWindowChrome(window, new WindowChrome
            {
                CaptionHeight = 0,
                ResizeBorderThickness = new Thickness(6),
                GlassFrameThickness = new Thickness(0),
                UseAeroCaptionButtons = false,
            });
        };
    }
}
