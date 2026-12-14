using System.Windows;
using System.Windows.Interop;
using ClipBar.App.Platform;

namespace ClipBar.App.Services;

/// <summary>Only the coordinator's exact current bar/list pair may add a panel sender.</summary>
internal sealed class FloatingPasteSender
{
    private readonly FloatingActionBarWindow _bar;
    private readonly CompactPanelWindow _list;
    private readonly Func<bool> _isCurrentPair;
    private readonly OwnedWindow _barIdentity;
    private readonly OwnedWindow _listIdentity;

    private FloatingPasteSender(FloatingActionBarWindow bar, CompactPanelWindow list, Func<bool> isCurrentPair,
        OwnedWindow barIdentity, OwnedWindow listIdentity)
    {
        _bar = bar;
        _list = list;
        _isCurrentPair = isCurrentPair;
        _barIdentity = barIdentity;
        _listIdentity = listIdentity;
    }

    internal static FloatingPasteSender? Create(FloatingActionBarWindow bar, Window? list, Func<bool> isCurrentPair)
    {
        if (list is not CompactPanelWindow compact || !isCurrentPair()) return null;
        var barIdentity = OwnedWindow.Capture(bar);
        var listIdentity = OwnedWindow.Capture(compact);
        return barIdentity is null || listIdentity is null || !isCurrentPair() ? null
            : new(bar, compact, isCurrentPair, barIdentity, listIdentity);
    }

    internal bool IsPairCurrent(IntPtr listWindow) => listWindow == _listIdentity.Handle && _isCurrentPair()
        && _barIdentity.Matches(_bar) && _listIdentity.Matches(_list) && _isCurrentPair();

    internal bool Allows(IntPtr foreground, IntPtr listWindow)
        => foreground == _barIdentity.Handle && IsPairCurrent(listWindow);

    private sealed record OwnedWindow(IntPtr Handle, HwndSource Source, uint ThreadId)
    {
        internal static OwnedWindow? Capture(Window window)
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero || HwndSource.FromHwnd(hwnd) is not { IsDisposed: false } source
                || source.Dispatcher != window.Dispatcher) return null;
            var thread = NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid != (uint)Environment.ProcessId || thread == 0 || !NativeMethods.IsWindow(hwnd)
                || NativeMethods.GetAncestor(hwnd, 2) != hwnd) return null;
            var identity = new OwnedWindow(hwnd, source, thread);
            return identity.Matches(window) ? identity : null;
        }

        internal bool Matches(Window window)
        {
            if (new WindowInteropHelper(window).Handle != Handle || Source.IsDisposed
                || !ReferenceEquals(HwndSource.FromHwnd(Handle), Source) || Source.Dispatcher != window.Dispatcher
                || !NativeMethods.IsWindow(Handle) || NativeMethods.GetAncestor(Handle, 2) != Handle) return false;
            return NativeMethods.GetWindowThreadProcessId(Handle, out var pid) == ThreadId
                && pid == (uint)Environment.ProcessId;
        }
    }
}
