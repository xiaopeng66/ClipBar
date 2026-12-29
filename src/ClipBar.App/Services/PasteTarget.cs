namespace ClipBar.App.Services;

internal enum PasteTargetCaptureRejection
{
    None, MissingWindow, InvalidWindow, MissingProcess, Self, MissingThread, ShellSurface, MissingClass, ShellClass,
}

/// <summary>
/// Pure guards for the paste keystroke and for capturing the paste target. The panel must never
/// send Ctrl+V to itself, and a zero or self-owned hwnd must downgrade to a plain copy instead of
/// injecting keys into whatever happens to be foreground. Measured root causes behind the
/// "clicking a clip pasted nothing" report: the tray path and a fast Esc→show cycle both put a
/// shell or our own window in the foreground at capture time.
/// </summary>
public static class PasteTarget
{
    private static readonly HashSet<string> ShellSurfaceClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "SHELLDLL_DefView", "#32768",
        "NotifyIconOverflowWindow", "XamlExplorerHostIslandWindow", "TopLevelWindowForOverflowXamlIsland",
        "TaskListThumbnailWnd", "MultitaskingViewFrame",
    };

    private static readonly HashSet<string> NativeEditClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Edit", "RichEdit", "RichEdit20A", "RichEdit20W", "RichEdit50W", "RichEditD2DPT",
    };

    public static PasteTargetIdentity Capture(PasteWindowSnapshot window, uint selfProcessId)
    {
        var target = new PasteTargetIdentity(window.Window, window.ProcessId)
        {
            ThreadId = window.ThreadId,
            WindowClass = window.ClassName,
            Focus = window.Focus,
        };
        // Preserve a valid top-level candidate even when focus is unknown so the handoff can
        // diagnose FocusUnavailable distinctly from NoTarget. Capture is not authorization.
        return IsSameWindow(target, window, selfProcessId) ? target : default;
    }

    internal static bool IsSameWindow(PasteTargetIdentity target, PasteWindowSnapshot current, uint selfProcessId)
        => target.Window != IntPtr.Zero && target.Window == current.Window
           && current.IsWindow && target.ProcessId != 0 && target.ProcessId == current.ProcessId
           && current.ProcessId != selfProcessId && target.ThreadId != 0 && target.ThreadId == current.ThreadId
           && !current.IsShellSurface && !string.IsNullOrWhiteSpace(current.ClassName)
           && !IsShellSurfaceClass(current.ClassName)
           && string.Equals(target.WindowClass, current.ClassName, StringComparison.Ordinal);

    /// <summary>Diagnostic only: the first Capture guard rejected by this already-frozen snapshot.</summary>
    internal static PasteTargetCaptureRejection ClassifyCaptureRejection(PasteWindowSnapshot window, uint selfProcessId)
    {
        // Capture/IsSameWindow remain authoritative. Their identity-equality checks compare
        // fields copied from this same snapshot, so only these guards can reject Capture.
        // Focus and foreground are deliberately not root-capture rejection conditions.
        if (window.Window == IntPtr.Zero) return PasteTargetCaptureRejection.MissingWindow;
        if (!window.IsWindow) return PasteTargetCaptureRejection.InvalidWindow;
        if (window.ProcessId == 0) return PasteTargetCaptureRejection.MissingProcess;
        if (window.ProcessId == selfProcessId) return PasteTargetCaptureRejection.Self;
        if (window.ThreadId == 0) return PasteTargetCaptureRejection.MissingThread;
        if (window.IsShellSurface) return PasteTargetCaptureRejection.ShellSurface;
        if (string.IsNullOrWhiteSpace(window.ClassName)) return PasteTargetCaptureRejection.MissingClass;
        return IsShellSurfaceClass(window.ClassName) ? PasteTargetCaptureRejection.ShellClass : PasteTargetCaptureRejection.None;
    }

    internal static bool HasVerifiedFocus(PasteTargetIdentity target)
        => !target.Focus.BlocksAutomaticPaste && IsVerifiedNativeInputSurface(target.Focus.Window, target.Window,
            target.Focus.ProcessId, target.ProcessId, target.Focus.ThreadId, target.ThreadId,
            target.Focus.ClassName);

    internal static bool ShouldProbeFocusedField(PasteTargetIdentity target)
        => !target.Focus.BlocksAutomaticPaste && (!HasVerifiedFocus(target) || !IsNativeEditClass(target.Focus.ClassName));

    internal static bool IsNativeEditClass(string? className)
        => className is not null && NativeEditClasses.Contains(className);

    internal static bool HasNativeSendEvidence(PasteTargetIdentity target)
        => HasVerifiedFocus(target) && (IsNativeEditClass(target.Focus.ClassName) || target.NativeFallbackAuthorized);

    internal static bool RequiresFieldRecheck(PasteTargetIdentity target)
        => target.FocusedField is not null || target.NativeFallbackAuthorized;

    internal static PasteFailure MatchFieldProof(PasteTargetIdentity target, FocusedPasteResult proof)
    {
        if (target.FocusedField is { } field)
        {
            if (proof.Failure != PasteFailure.None) return proof.Failure;
            return proof.Field is { } current && field.Matches(current) ? PasteFailure.None : PasteFailure.FocusChanged;
        }
        if (!target.NativeFallbackAuthorized) return PasteFailure.FocusUnavailable;
        if (proof.Field is not null) return PasteFailure.FocusChanged;
        if (proof.Failure == PasteFailure.None) return PasteFailure.FocusUnavailable;
        return FocusedPasteProof.WithNativeFallback(target, proof).Failure;
    }

    internal static bool IsVerifiedNativeInputSurface(IntPtr focusWindow, IntPtr rootWindow,
        uint focusProcessId, uint rootProcessId, uint focusThreadId, uint rootThreadId, string? className)
        => focusWindow != IntPtr.Zero && focusWindow != rootWindow && rootWindow != IntPtr.Zero
           && focusProcessId != 0 && focusProcessId == rootProcessId
           && focusThreadId != 0 && focusThreadId == rootThreadId
           && !string.IsNullOrWhiteSpace(className) && !IsShellSurfaceClass(className);

    public static bool IsCurrent(PasteTargetIdentity target, PasteWindowSnapshot current, uint selfProcessId)
        => IsSameWindow(target, current, selfProcessId) && HasVerifiedFocus(target)
           && target.Focus == current.Focus;

    /// <summary>Native snapshot classification only; names are never retained or logged.</summary>
    internal static bool IsShellHostProcess(string? processName)
        => string.IsNullOrWhiteSpace(processName)
           || processName.Equals("StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase)
           || processName.Equals("ShellExperienceHost", StringComparison.OrdinalIgnoreCase)
           || processName.Equals("SearchHost", StringComparison.OrdinalIgnoreCase)
           || processName.Equals("SearchApp", StringComparison.OrdinalIgnoreCase)
           || processName.Equals("SearchUI", StringComparison.OrdinalIgnoreCase)
           || processName.Equals("TextInputHost", StringComparison.OrdinalIgnoreCase);

    private static bool IsShellSurfaceClass(string className) => ShellSurfaceClasses.Contains(className);

    /// <summary>Whether Ctrl+V may be sent to <paramref name="targetHwnd"/>.</summary>
    public static bool CanSendKeys(
        IntPtr targetHwnd,
        IntPtr selfHwnd,
        uint selfProcessId,
        Func<IntPtr, uint> processIdOf)
    {
        var processId = targetHwnd == IntPtr.Zero ? 0 : processIdOf(targetHwnd);
        return targetHwnd != IntPtr.Zero
            && targetHwnd != selfHwnd
            && processId != 0
            && processId != selfProcessId;
    }

    /// <summary>
    /// Whether a foreground window is worth capturing as the paste target: our own windows and
    /// zero are not (zero cannot be activated; our own hwnd would self-paste).
    /// </summary>
    public static bool WorthCapturing(
        IntPtr foregroundHwnd,
        uint selfProcessId,
        Func<IntPtr, uint> processIdOf)
        => CanSendKeys(foregroundHwnd, IntPtr.Zero, selfProcessId, processIdOf);
}
