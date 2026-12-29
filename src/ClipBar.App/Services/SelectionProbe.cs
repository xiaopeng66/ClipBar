using System.Windows.Automation;
using System.Windows.Automation.Text;
using ClipBar.App.Platform;

namespace ClipBar.App.Services;

/// <summary>Outcome of asking the foreground application what text is selected.</summary>
public readonly record struct SelectionProbeResult(bool HasText, string? Text)
{
    public static SelectionProbeResult None => new(false, null);
}

/// <summary>
/// Reads the current text selection from the foreground application.
/// <para>
/// The first attempt uses UI Automation's TextPattern; it is silent and never touches the
/// clipboard. Apps without an accessible text selection simply do not show the bar.
/// </para>
/// <para>
/// Every call is bounded: UIA is a cross-process COM call and can hang behind a busy
/// application, so it runs on a worker with a hard timeout. Failures return "no text" instead
/// of surfacing an error — the floating bar simply does not appear.
/// </para>
/// </summary>
public sealed class SelectionProbe
{
    /// <summary>Hard ceiling for a UIA query; a hung provider must not keep the probe alive.</summary>
    public static readonly TimeSpan UiaTimeout = TimeSpan.FromMilliseconds(350);

    private readonly Func<IntPtr, CancellationToken, Task<SelectionProbeResult>> _readUia;
    private readonly Func<IntPtr> _foreground;

    public SelectionProbe()
    {
        _readUia = TryUiaAsync;
        _foreground = NativeMethods.GetForegroundWindow;
    }

    internal SelectionProbe(
        Func<IntPtr, CancellationToken, Task<SelectionProbeResult>> readUia,
        Func<IntPtr, CancellationToken, Task<SelectionProbeResult>> _,
        Func<IntPtr> foreground)
    {
        _readUia = readUia;
        _foreground = foreground;
    }

    internal Task<SelectionProbeResult> TryGetAutomaticSelectionAsync(
        IntPtr foregroundWindow, CancellationToken cancellationToken)
        // No correlation is available between an injected Ctrl+C and a target process's
        // independent copy. Automatic gestures must not sample or restore that clipboard.
        => TryGetSelectionAsync(foregroundWindow, allowClipboardFallback: false, cancellationToken);

    /// <summary>
    /// Reads the selection of <paramref name="foregroundWindow"/>. <paramref name="allowClipboardFallback"/>
    /// is retained for API compatibility; clipboard fallback is disabled because compare-and-
    /// restore cannot atomically protect a concurrent copy.
    /// </summary>
    public async Task<SelectionProbeResult> TryGetSelectionAsync(
        IntPtr foregroundWindow,
        bool allowClipboardFallback,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested || foregroundWindow == IntPtr.Zero
            || _foreground() != foregroundWindow) return SelectionProbeResult.None;
        var fromUia = await _readUia(foregroundWindow, cancellationToken).ConfigureAwait(false);
        if (cancellationToken.IsCancellationRequested) return SelectionProbeResult.None;
        if (fromUia.HasText)
        {
            // The UIA read happens on a worker while focus can move: only accept the selection if
            // the requesting window still owns the foreground. Otherwise the bar would be offered
            // for a window the user already left (F-048).
            return _foreground() == foregroundWindow
                ? new SelectionProbeResult(true, null)
                : SelectionProbeResult.None;
        }

        return SelectionProbeResult.None;
    }

    private static Task<SelectionProbeResult> TryUiaAsync(
        IntPtr foregroundWindow,
        CancellationToken cancellationToken)
        => BoundedUiAutomation.Gesture.RunAsync(
            () => ReadUia(foregroundWindow),
            UiaTimeout,
            SelectionProbeResult.None,
            cancellationToken);

    private static SelectionProbeResult ReadUia(IntPtr foregroundWindow)
    {
        if (NativeMethods.GetForegroundWindow() != foregroundWindow
            || NativeMethods.GetWindowThreadProcessId(foregroundWindow, out var owner) == 0 || owner == 0)
            return SelectionProbeResult.None;

        var focused = AutomationElement.FocusedElement;
        if (focused is null || focused.Current.ProcessId != owner || !focused.Current.HasKeyboardFocus
            || focused.Current.IsPassword || NativeMethods.GetForegroundWindow() != foregroundWindow)
            return SelectionProbeResult.None;

        if (!focused.TryGetCurrentPattern(TextPattern.Pattern, out var pattern))
        {
            var root = AutomationElement.FromHandle(foregroundWindow);
            if (root is null || Equals(root, focused) || root.Current.ProcessId != owner || root.Current.IsPassword
                || !root.TryGetCurrentPattern(TextPattern.Pattern, out pattern))
                return SelectionProbeResult.None;
        }
        if (pattern is not TextPattern text || NativeMethods.GetForegroundWindow() != foregroundWindow)
            return SelectionProbeResult.None;
        return InspectSelection(text.GetSelection(), static range => range.CompareEndpoints(
            TextPatternRangeEndpoint.Start, range, TextPatternRangeEndpoint.End));
    }

    internal static SelectionProbeResult InspectSelection<TRange>(IReadOnlyList<TRange> ranges, Func<TRange, int> compareEndpoints)
    {
        for (var index = 0; index < Math.Min(ranges.Count, 32); index++)
            if (compareEndpoints(ranges[index]) < 0) return new SelectionProbeResult(true, null);
        return SelectionProbeResult.None;
    }

}
