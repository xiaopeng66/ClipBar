using System.Collections.Immutable;
using System.Windows.Automation;

namespace ClipBar.App.Services;

// No provider objects escape the worker. These are only structural input identities.
internal readonly record struct PasteNativeAnchor(IntPtr Window, IntPtr Root, uint ProcessId, uint ThreadId)
{
    internal bool BelongsTo(PasteTargetIdentity target) => Window != IntPtr.Zero && Root == target.Window
        && ProcessId != 0 && ProcessId == target.ProcessId && ThreadId != 0;
}

internal sealed class FocusedPasteField(ImmutableArray<int> runtimeId, PasteNativeAnchor anchor, PasteNativeAnchor input)
{
    internal PasteNativeAnchor Anchor { get; } = anchor;
    internal PasteNativeAnchor Input { get; } = input;
    private ImmutableArray<int> RuntimeId { get; } = runtimeId;

    internal bool Matches(FocusedPasteField other) => Anchor == other.Anchor && Input == other.Input
        && RuntimeId.AsSpan().SequenceEqual(other.RuntimeId.AsSpan());
}

internal readonly record struct FocusedPasteEditability(
    bool HasValuePattern, bool? ValueReadOnly, bool HasTextPattern, bool? TextReadOnly)
{
    internal bool HasWritablePattern => HasValuePattern && ValueReadOnly == false
        || HasTextPattern && TextReadOnly == false;
    internal bool HasReadOnlyPattern => ValueReadOnly == true || TextReadOnly == true;
}

internal enum FocusedPasteRejection
{
    None, GuardBeforeProbe, ProbeUnavailable, FocusedElementUnavailable,
    FocusedProcessMismatch, FocusedNotKeyboardFocused, FocusedDisabled, UnsupportedControlType,
    ReadOnlyPattern, WritablePatternUnavailable, RuntimeIdUnavailable, AncestorProcessMismatch,
    AnchorUnavailable, FocusChangedDuringProbe, RuntimeIdChangedDuringProbe,
    ForegroundChangedDuringProbe, NativeInputChangedDuringProbe, AncestorChainEnded, AncestorDepthLimit,
    GuardAfterProbe, InputOrAnchorChangedAfterProbe, RequestChangedAfterProbe,
    ForegroundChangedAfterProbe, ProviderException,
}

internal readonly record struct FocusedPasteResult(FocusedPasteField? Field, PasteFailure Failure,
    string? ControlType = null, FocusedPasteEditability? Editability = null,
    bool AnchorValidated = false, bool InputValidated = false,
    FocusedPasteRejection Rejection = FocusedPasteRejection.None, int AncestorDepth = 0)
{
    internal static FocusedPasteResult Refused(PasteFailure failure,
        FocusedPasteRejection rejection = FocusedPasteRejection.None) => new(null, failure, Rejection: rejection);
}

// External metadata boundary: tests fake the provider/native input observations, not proof policy.
internal interface IFocusedPasteBackend
{
    IFocusedPasteElement? GetFocusedElement();
    PasteNativeAnchor ReadAnchor(IntPtr window);
    PasteNativeAnchor ReadNativeInput(PasteTargetIdentity target);
}

internal interface IFocusedPasteElement
{
    int ProcessId { get; }
    IntPtr NativeWindow { get; }
    bool HasKeyboardFocus { get; }
    bool IsEnabled { get; }
    string ControlType { get; }
    FocusedPasteEditability Editability { get; }
    int[] GetRuntimeId();
    IFocusedPasteElement? GetParent();
}

/// <summary>Shared focused-element proof. No pointer heuristics or content reads.</summary>
internal sealed class FocusedPasteProof(IPasteHandoffEnvironment desktop, IFocusedPasteBackend backend)
{
    private static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(850);
    // Chromium/WebView editors can have many HWND-less ancestors above the focused field.
    // Keep a structural cap as well as the shared provider timeout; no ancestor grants editability.
    private const int MaxAncestors = 64;
    private const long RefusalLogIntervalMilliseconds = 5000;
    private static long _lastRefusalLogAt;
    internal uint ClipboardSequence => desktop.ClipboardSequence;
    internal IntPtr ForegroundWindow => desktop.ForegroundWindow;
    internal bool IsWindowCurrent(PasteTargetIdentity target, uint selfPid)
        => PasteTarget.IsSameWindow(target, desktop.Snapshot(target.Window), selfPid);

    internal bool IsAnchorPresent(PasteTargetIdentity target, FocusedPasteField field)
        => field.Anchor.BelongsTo(target) && backend.ReadAnchor(field.Anchor.Window) == field.Anchor;

    internal bool IsInputCurrent(PasteTargetIdentity target, FocusedPasteField field)
        => field.Input.BelongsTo(target) && backend.ReadNativeInput(target) == field.Input;

    internal PasteFailure CheckLiveField(PasteTargetIdentity target, uint selfPid, FocusedPasteField field)
    {
        var failure = CheckForeground(target, selfPid, out var input);
        if (failure != PasteFailure.None) return failure;
        if (input != field.Input || !IsAnchorPresent(target, field)) return PasteFailure.FocusChanged;
        return desktop.ForegroundWindow == target.Window ? PasteFailure.None : PasteFailure.ForegroundChanged;
    }

    internal async Task<FocusedPasteResult> CaptureAsync(PasteTargetIdentity target, uint selfPid,
        Func<PasteFailure> checkRequest, CancellationToken token)
    {
        PasteFailure Guard(out PasteNativeAnchor input)
        {
            input = default;
            if (token.IsCancellationRequested) return PasteFailure.SessionCancelled;
            var failure = checkRequest();
            return failure != PasteFailure.None ? failure : CheckForeground(target, selfPid, out input);
        }

        try
        {
            var failure = Guard(out var input);
            if (failure != PasteFailure.None)
            {
                var refused = FocusedPasteResult.Refused(failure, FocusedPasteRejection.GuardBeforeProbe);
                LogResult(refused);
                return refused;
            }
            var result = await BoundedUiAutomation.RunAsync(() => ReadFocusedField(target, input, token),
                Budget, FocusedPasteResult.Refused(PasteFailure.FocusProbeUnavailable,
                    FocusedPasteRejection.ProbeUnavailable), token).ConfigureAwait(true);

            // The dispatcher may resume after the evidence has changed. The dated result is
            // unusable if any cheap request or native guard no longer holds.
            failure = Guard(out var currentInput);
            if (failure != PasteFailure.None)
            {
                var refused = result with { Field = null, Failure = failure, Rejection = FocusedPasteRejection.GuardAfterProbe };
                LogResult(refused);
                return refused;
            }
            if (currentInput != input || (result.Field is { } field && !IsAnchorPresent(target, field)))
            {
                var refused = result with { Field = null, Failure = PasteFailure.FocusChanged,
                    InputValidated = currentInput == input, Rejection = FocusedPasteRejection.InputOrAnchorChangedAfterProbe };
                LogResult(refused);
                return refused;
            }
            failure = checkRequest();
            if (failure != PasteFailure.None)
            {
                var refused = result with { Field = null, Failure = failure, InputValidated = true,
                    Rejection = FocusedPasteRejection.RequestChangedAfterProbe };
                LogResult(refused);
                return refused;
            }
            if (desktop.ForegroundWindow != target.Window)
            {
                var refused = result with { Field = null, Failure = PasteFailure.ForegroundChanged, InputValidated = true,
                    Rejection = FocusedPasteRejection.ForegroundChangedAfterProbe };
                LogResult(refused);
                return refused;
            }
            LogResult(result);
            return result;
        }
        catch
        {
            // Provider errors may contain private context; report only the refusal category.
            var failure = token.IsCancellationRequested ? PasteFailure.SessionCancelled : PasteFailure.FocusProbeUnavailable;
            var refused = FocusedPasteResult.Refused(failure, FocusedPasteRejection.ProviderException);
            LogResult(refused);
            return refused;
        }
    }

    private PasteFailure CheckForeground(PasteTargetIdentity target, uint selfPid, out PasteNativeAnchor input)
    {
        input = default;
        if (desktop.ForegroundWindow != target.Window) return PasteFailure.ForegroundChanged;
        var current = desktop.Snapshot(target.Window);
        if (!PasteTarget.IsSameWindow(target, current, selfPid)) return PasteFailure.TargetChanged;
        if (!current.IsForeground) return PasteFailure.ForegroundChanged;
        if (PasteTarget.HasVerifiedFocus(target with { Focus = current.Focus })) return PasteFailure.FocusChanged;
        var integrity = desktop.CheckIntegrity(target.Window);
        if (integrity != PasteIntegrityStatus.Allowed)
            return integrity == PasteIntegrityStatus.Denied ? PasteFailure.PermissionDenied : PasteFailure.PermissionUnknown;
        input = backend.ReadNativeInput(target);
        return input.BelongsTo(target) ? PasteFailure.None : PasteFailure.FocusUnavailable;
    }

    private FocusedPasteResult ReadFocusedField(PasteTargetIdentity target, PasteNativeAnchor input, CancellationToken token)
    {
        if (token.IsCancellationRequested)
            return FocusedPasteResult.Refused(PasteFailure.FocusUnavailable, FocusedPasteRejection.GuardBeforeProbe);
        if (desktop.ForegroundWindow != target.Window)
            return FocusedPasteResult.Refused(PasteFailure.FocusUnavailable, FocusedPasteRejection.ForegroundChangedDuringProbe);
        var focused = backend.GetFocusedElement();
        if (focused is null)
            return FocusedPasteResult.Refused(PasteFailure.FocusUnavailable, FocusedPasteRejection.FocusedElementUnavailable);
        var controlType = focused.ControlType;
        var editability = focused.Editability;
        FocusedPasteResult Refused(FocusedPasteRejection rejection, int depth = 0)
            => new(null, PasteFailure.FocusUnavailable, controlType, editability, Rejection: rejection, AncestorDepth: depth);
        if (!HasTargetPid(focused, target)) return Refused(FocusedPasteRejection.FocusedProcessMismatch);
        if (!focused.HasKeyboardFocus) return Refused(FocusedPasteRejection.FocusedNotKeyboardFocused);
        if (!focused.IsEnabled) return Refused(FocusedPasteRejection.FocusedDisabled);
        if (!IsSupportedFocusedControl(controlType)) return Refused(FocusedPasteRejection.UnsupportedControlType);
        if (editability.HasReadOnlyPattern) return Refused(FocusedPasteRejection.ReadOnlyPattern);
        if (!editability.HasWritablePattern) return Refused(FocusedPasteRejection.WritablePatternUnavailable);
        var id = focused.GetRuntimeId();
        if (id is not { Length: > 0 and <= 64 }) return Refused(FocusedPasteRejection.RuntimeIdUnavailable);
        var runtimeId = ImmutableArray.CreateRange(id);

        // Only the focused element can qualify. Its parent chain supplies a native anchor,
        // never alternate editability or focus evidence. The first HWND must itself qualify.
        IFocusedPasteElement? node = focused;
        for (var depth = 0; depth <= MaxAncestors && node is not null; depth++)
        {
            if (token.IsCancellationRequested) return Refused(FocusedPasteRejection.GuardBeforeProbe, depth);
            if (depth != 0 && !HasTargetPid(node, target)) return Refused(FocusedPasteRejection.AncestorProcessMismatch, depth);
            if (node.NativeWindow is var window && window != IntPtr.Zero)
            {
                var anchor = backend.ReadAnchor(window);
                var anchorValidated = anchor.BelongsTo(target) && anchor.Window == window;
                if (!anchorValidated) return Refused(FocusedPasteRejection.AnchorUnavailable, depth);
                if (!focused.HasKeyboardFocus || !focused.IsEnabled)
                    return Refused(FocusedPasteRejection.FocusChangedDuringProbe, depth) with { AnchorValidated = true };
                if (!runtimeId.AsSpan().SequenceEqual(focused.GetRuntimeId()))
                    return Refused(FocusedPasteRejection.RuntimeIdChangedDuringProbe, depth) with { AnchorValidated = true };
                if (desktop.ForegroundWindow != target.Window)
                    return Refused(FocusedPasteRejection.ForegroundChangedDuringProbe, depth) with { AnchorValidated = true };
                if (backend.ReadNativeInput(target) != input)
                    return Refused(FocusedPasteRejection.NativeInputChangedDuringProbe, depth) with { AnchorValidated = true };
                return new(new(runtimeId, anchor, input), PasteFailure.None, controlType, editability,
                    AnchorValidated: true, InputValidated: true, AncestorDepth: depth);
            }
            if (depth == MaxAncestors) return Refused(FocusedPasteRejection.AncestorDepthLimit, depth);
            node = node.GetParent();
        }
        return Refused(FocusedPasteRejection.AncestorChainEnded);
    }

    internal static bool IsSupportedFocusedControl(string? controlType)
        => controlType is "Edit" or "Document" or "Pane" or "Custom" or "Group";

    private static bool HasTargetPid(IFocusedPasteElement element, PasteTargetIdentity target)
        => element.ProcessId is > 0 and var pid && (uint)pid == target.ProcessId;

    private static void LogResult(FocusedPasteResult result)
    {
        if (result.Failure == PasteFailure.None) return;
        var now = Environment.TickCount64;
        var previous = Interlocked.Read(ref _lastRefusalLogAt);
        if (now - previous < RefusalLogIntervalMilliseconds
            || Interlocked.CompareExchange(ref _lastRefusalLogAt, now, previous) != previous) return;
        var editability = result.Editability;
        AppLog.Write($"Focused paste proof: type={result.ControlType ?? "?"}, "
            + $"value={editability?.HasValuePattern.ToString() ?? "?"}/{editability?.ValueReadOnly?.ToString() ?? "?"}, "
            + $"text={editability?.HasTextPattern.ToString() ?? "?"}/{editability?.TextReadOnly?.ToString() ?? "?"}, "
            + $"anchor={result.AnchorValidated}, input={result.InputValidated}, reason={result.Failure}, "
            + $"rejection={result.Rejection}, depth={result.AncestorDepth}");
    }
}

internal sealed class NativeFocusedPasteBackend : IFocusedPasteBackend
{
    public IFocusedPasteElement? GetFocusedElement()
        => AutomationElement.FocusedElement is { } focused ? new Element(focused) : null;

    public PasteNativeAnchor ReadAnchor(IntPtr window) => NativePasteEnvironment.ReadFocusedAnchor(window);
    public PasteNativeAnchor ReadNativeInput(PasteTargetIdentity target) => NativePasteEnvironment.ReadForegroundInput(target);

    private sealed class Element(AutomationElement element) : IFocusedPasteElement
    {
        private object Read(AutomationProperty property) => element.GetCurrentPropertyValue(property, ignoreDefaultValue: true);
        public int ProcessId => Read(AutomationElement.ProcessIdProperty) is int pid ? pid : 0;
        public IntPtr NativeWindow => Read(AutomationElement.NativeWindowHandleProperty) is int hwnd ? new(hwnd) : IntPtr.Zero;
        public bool HasKeyboardFocus => Read(AutomationElement.HasKeyboardFocusProperty) is true;
        public bool IsEnabled => Read(AutomationElement.IsEnabledProperty) is true;
        public string ControlType => Read(AutomationElement.ControlTypeProperty) is ControlType type
            ? type.ProgrammaticName.Replace("ControlType.", string.Empty) : "?";
        public FocusedPasteEditability Editability
        {
            get
            {
                var hasValue = false;
                bool? valueReadOnly = null;
                try
                {
                    if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern)
                        && pattern is ValuePattern)
                    {
                        hasValue = true;
                        try { valueReadOnly = Read(ValuePattern.IsReadOnlyProperty) is bool value ? value : null; }
                        catch { }
                    }
                }
                catch { }

                var hasText = false;
                bool? textReadOnly = null;
                try
                {
                    if (element.TryGetCurrentPattern(TextPattern.Pattern, out var pattern)
                        && pattern is TextPattern text)
                    {
                        hasText = true;
                        textReadOnly = TextReadOnlyOf(text);
                    }
                }
                catch { }
                return new(hasValue, valueReadOnly, hasText, textReadOnly);
            }
        }
        public int[] GetRuntimeId() => element.GetRuntimeId();

        private static bool? TextReadOnlyOf(TextPattern text)
        {
            try
            {
                var value = text.DocumentRange.GetAttributeValue(TextPattern.IsReadOnlyAttribute);
                return value == TextPattern.MixedAttributeValue ? null : value is bool readOnly ? readOnly : null;
            }
            catch { return null; }
        }
        public IFocusedPasteElement? GetParent()
            => TreeWalker.RawViewWalker.GetParent(element) is { } parent ? new Element(parent) : null;
    }
}
