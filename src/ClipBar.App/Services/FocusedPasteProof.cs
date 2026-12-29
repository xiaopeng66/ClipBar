using System.Collections.Immutable;
using System.Windows;
using System.Windows.Automation;

namespace ClipBar.App.Services;

// No provider objects escape the worker. These are only structural input identities.
internal readonly record struct PasteNativeAnchor(IntPtr Window, IntPtr Root, uint ProcessId, uint ThreadId)
{
    internal bool BelongsTo(PasteTargetIdentity target) => Window != IntPtr.Zero && Root == target.Window
        && ProcessId != 0 && ProcessId == target.ProcessId && ThreadId != 0;
}

internal sealed class FocusedPasteField(ImmutableArray<int> runtimeId, PasteNativeAnchor anchor, PasteNativeAnchor input,
    string controlType, bool hasGridItemPattern, FocusedPasteGridItem? gridItem, GridSelectionIdentity? selection = null)
{
    internal PasteNativeAnchor Anchor { get; } = anchor;
    internal PasteNativeAnchor Input { get; } = input;
    private ImmutableArray<int> RuntimeId { get; } = runtimeId;
    private string ControlType { get; } = controlType;
    private bool HasGridItemPattern { get; } = hasGridItemPattern;
    private FocusedPasteGridItem? GridItem { get; } = gridItem;
    private GridSelectionIdentity? Selection { get; } = selection;

    internal bool Matches(FocusedPasteField other) => Anchor == other.Anchor && Input == other.Input
        && ControlType == other.ControlType && HasGridItemPattern == other.HasGridItemPattern
        && GridSelectionIdentity.Matches(Selection, other.Selection)
        && FocusedPasteGridItem.Matches(GridItem, other.GridItem)
        && RuntimeId.AsSpan().SequenceEqual(other.RuntimeId.AsSpan());
}

internal readonly record struct FocusedPasteEditability(
    bool HasValuePattern, bool? ValueReadOnly, bool HasTextPattern, bool? TextReadOnly)
{
    private bool HasWritableValue => HasValuePattern && ValueReadOnly == false;
    internal bool HasWritablePattern => HasWritableValue || HasTextPattern && TextReadOnly == false;
    internal bool HasReadOnlyPattern => ValueReadOnly == true || TextReadOnly == true;

    internal FocusedPasteRejection CheckWritable(string? controlType, bool gridItem)
    {
        if (HasReadOnlyPattern) return FocusedPasteRejection.ReadOnlyPattern;
        switch (controlType)
        {
            case "Edit" or "Document":
            case "Custom" or "Pane" or "Group" when !gridItem:
                return HasWritablePattern ? FocusedPasteRejection.None : FocusedPasteRejection.WritablePatternUnavailable;
            case "Text":
            case "DataItem" or "Custom" or "Pane" or "Group" when gridItem:
                return HasWritableValue ? FocusedPasteRejection.None : FocusedPasteRejection.WritablePatternUnavailable;
            default:
                return FocusedPasteRejection.UnsupportedControlType;
        }
    }
}

internal enum FocusedPasteRejection
{
    None, GuardBeforeProbe, ProbeUnavailable, FocusedElementUnavailable,
    FocusedProcessMismatch, FocusedNotKeyboardFocused, FocusedDisabled, UnsupportedControlType,
    ReadOnlyPattern, WritablePatternUnavailable, RuntimeIdUnavailable, AncestorProcessMismatch,
    AnchorUnavailable, FocusChangedDuringProbe, RuntimeIdChangedDuringProbe,
    ForegroundChangedDuringProbe, NativeInputChangedDuringProbe, AncestorChainEnded, AncestorDepthLimit,
    GuardAfterProbe, InputOrAnchorChangedAfterProbe, RequestChangedAfterProbe,
    ForegroundChangedAfterProbe, ProviderException, PasswordField, InvalidGridItem, FieldChangedDuringProbe,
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
    Point? ReadCaret(PasteTargetIdentity target) => null;
}

internal readonly record struct FocusedPasteGridItem(
    int ProcessId, int[]? RuntimeId, int Row, int Column, int RowSpan, int ColumnSpan)
{
    internal bool IsValidFor(uint targetPid) => ProcessId > 0 && (uint)ProcessId == targetPid
        && RuntimeId is { Length: > 0 and <= 64 }
        && Row >= 0 && Column >= 0 && RowSpan > 0 && ColumnSpan > 0
        && Row <= int.MaxValue - RowSpan && Column <= int.MaxValue - ColumnSpan;

    internal static bool Matches(FocusedPasteGridItem? captured, FocusedPasteGridItem? current)
        => captured is not { } frozen ? current is null : current is { } live
            && frozen.ProcessId == live.ProcessId && frozen.Row == live.Row && frozen.Column == live.Column
            && frozen.RowSpan == live.RowSpan && frozen.ColumnSpan == live.ColumnSpan
            && frozen.RuntimeId.AsSpan().SequenceEqual(live.RuntimeId);
}

internal interface IFocusedPasteElement
{
    int ProcessId { get; }
    IntPtr NativeWindow { get; }
    bool HasKeyboardFocus { get; }
    bool IsEnabled { get; }
    bool IsPassword => false;
    string ControlType { get; }
    bool HasGridItemPattern { get; }
    FocusedPasteGridItem? ReadGridItem() => null;
    FocusedPasteEditability Editability { get; }
    int[] GetRuntimeId();
    IFocusedPasteElement? GetParent();
    bool ContainsCaret(Point point) => false;
    bool IsSelected => false;
    IFocusedPasteElement? GetSingleSelection() => null;
    IEnumerable<IFocusedPasteElement> GetChildren() => [];
}

/// <summary>Shared focused-element proof. No pointer heuristics or content reads.</summary>
internal sealed class FocusedPasteProof(IPasteHandoffEnvironment desktop, IFocusedPasteBackend backend,
    BoundedUiAutomation? worker = null)
{
    internal static FocusedPasteResult WithNativeFallback(PasteTargetIdentity target, FocusedPasteResult result)
        => result.Field is null && PasteTarget.HasVerifiedFocus(target)
            && result.Failure == PasteFailure.FocusUnavailable
            && result.Rejection == FocusedPasteRejection.FocusedElementUnavailable
            ? result with { Failure = PasteFailure.None } : result;

    private static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(850);
    // Chromium/WebView editors can have many HWND-less ancestors above the focused field.
    // Keep a structural cap as well as the shared provider timeout; no ancestor grants editability.
    private const int MaxAncestors = 64;
    private const long RefusalLogIntervalMilliseconds = 5000;
    private static long _lastRefusalLogAt;
    internal uint ClipboardSequence => desktop.ClipboardSequence;
    internal IntPtr ForegroundWindow => desktop.ForegroundWindow;
    internal PasteWindowSnapshot SnapshotWindow(PasteTargetIdentity target) => desktop.Snapshot(target.Window);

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
            var result = await (worker ?? BoundedUiAutomation.Paste).RunAsync(() => ReadFocusedField(target, input, token),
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
        if (target.Focus != current.Focus) return PasteFailure.FocusChanged;
        if (current.Focus.BlocksAutomaticPaste) return PasteFailure.FocusUnavailable;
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
        string? controlType = null;
        FocusedPasteEditability? editability = null;
        FocusedPasteResult Refused(FocusedPasteRejection rejection, int depth = 0)
            => new(null, PasteFailure.FocusUnavailable, controlType, editability, Rejection: rejection, AncestorDepth: depth);
        if (!HasTargetPid(focused, target)) return Refused(FocusedPasteRejection.FocusedProcessMismatch);
        if (!focused.HasKeyboardFocus) return Refused(FocusedPasteRejection.FocusedNotKeyboardFocused);
        if (!focused.IsEnabled) return Refused(FocusedPasteRejection.FocusedDisabled);
        if (focused.IsPassword) return Refused(FocusedPasteRejection.PasswordField);
        controlType = focused.ControlType;
        var gridItem = focused.HasGridItemPattern;
        var patterns = focused.Editability;
        FocusedGridEditor? overlay = null;
        if (controlType == "Pane" && !gridItem && patterns == default
            && FocusedGridEditor.Resolve(backend, focused, target, input, token) is { } resolved)
        {
            overlay = resolved;
            focused = resolved.Editor;
            controlType = focused.ControlType;
            gridItem = focused.HasGridItemPattern;
            patterns = focused.Editability;
        }
        editability = patterns;
        var rejection = patterns.CheckWritable(controlType, gridItem);
        if (rejection != FocusedPasteRejection.None) return Refused(rejection);
        var id = focused.GetRuntimeId();
        if (id is not { Length: > 0 and <= 64 }) return Refused(FocusedPasteRejection.RuntimeIdUnavailable);
        var runtimeId = ImmutableArray.CreateRange(id);
        var path = ReadFieldPath(focused, target, gridItem, overlay?.Selection, token);
        if (path.Rejection != FocusedPasteRejection.None) return Refused(path.Rejection, path.Depth);
        FocusedPasteResult Changed(FocusedPasteRejection reason)
            => Refused(reason, path.Depth) with { AnchorValidated = true };
        if (!gridItem && path.Cell is not null)
        {
            var current = ReadFieldPath(focused, target, gridItem, overlay?.Selection, token);
            if (current.Rejection != FocusedPasteRejection.None) return Changed(current.Rejection);
            if (current.Anchor != path.Anchor || !FocusedPasteGridItem.Matches(path.Cell, current.Cell))
                return Changed(FocusedPasteRejection.FieldChangedDuringProbe);
        }
        if (focused.ControlType != controlType || focused.HasGridItemPattern != gridItem
            || gridItem && !FocusedPasteGridItem.Matches(path.Cell, focused.ReadGridItem()))
            return Changed(FocusedPasteRejection.FieldChangedDuringProbe);
        if (overlay is not null && !overlay.Confirm(backend, target, input, path.Anchor, path.Cell, runtimeId, token))
            return Changed(FocusedPasteRejection.FieldChangedDuringProbe);
        if (focused.Editability != patterns) return Changed(FocusedPasteRejection.FieldChangedDuringProbe);
        if (!focused.HasKeyboardFocus || !focused.IsEnabled || focused.IsPassword)
            return Changed(FocusedPasteRejection.FocusChangedDuringProbe);
        if (!runtimeId.AsSpan().SequenceEqual(focused.GetRuntimeId()))
            return Changed(FocusedPasteRejection.RuntimeIdChangedDuringProbe);
        if (desktop.ForegroundWindow != target.Window)
            return Changed(FocusedPasteRejection.ForegroundChangedDuringProbe);
        if (backend.ReadNativeInput(target) != input)
            return Changed(FocusedPasteRejection.NativeInputChangedDuringProbe);
        return new(new(runtimeId, path.Anchor, input, controlType, gridItem, path.Cell, overlay?.Selection), PasteFailure.None, controlType, editability,
            AnchorValidated: true, InputValidated: true, AncestorDepth: path.Depth);
    }

    private readonly record struct FieldPath(FocusedPasteRejection Rejection, int Depth,
        PasteNativeAnchor Anchor = default, FocusedPasteGridItem? Cell = null);

    private FieldPath ReadFieldPath(IFocusedPasteElement focused, PasteTargetIdentity target, bool gridItem,
        GridSelectionIdentity? selection, CancellationToken token)
    {
        FocusedPasteGridItem? cell = null;
        var verifiedSheet = selection is null;
        IFocusedPasteElement? node = focused;
        for (var depth = 0; depth <= MaxAncestors && node is not null; depth++)
        {
            if (token.IsCancellationRequested) return new(FocusedPasteRejection.GuardBeforeProbe, depth);
            if (depth != 0 && !HasTargetPid(node, target)) return new(FocusedPasteRejection.AncestorProcessMismatch, depth);
            var window = node.NativeWindow;
            if (selection is not null && depth == 1 && (window != IntPtr.Zero || !node.HasGridItemPattern || !selection.MatchesCell(node)))
                return new(FocusedPasteRejection.InvalidGridItem, depth);
            if (!verifiedSheet && depth > 1 && window == IntPtr.Zero && selection!.MatchesSheet(node)) verifiedSheet = true;
            if (depth == 0 ? gridItem : window == IntPtr.Zero && cell is null && node.HasGridItemPattern)
            {
                if (node.ReadGridItem() is not { } observed || !observed.IsValidFor(target.ProcessId))
                    return new(FocusedPasteRejection.InvalidGridItem, depth);
                cell = observed with { RuntimeId = observed.RuntimeId!.ToArray() };
            }
            if (window != IntPtr.Zero)
            {
                if (!verifiedSheet) return new(FocusedPasteRejection.InvalidGridItem, depth);
                var anchor = backend.ReadAnchor(window);
                return anchor.BelongsTo(target) && anchor.Window == window
                    ? new(FocusedPasteRejection.None, depth, anchor, cell)
                    : new(FocusedPasteRejection.AnchorUnavailable, depth);
            }
            if (depth == MaxAncestors) return new(FocusedPasteRejection.AncestorDepthLimit, depth);
            node = node.GetParent();
        }
        return new(FocusedPasteRejection.AncestorChainEnded, 0);
    }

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
    internal static bool? TextReadOnlyAttribute(object? value)
    {
        if (value == TextPattern.MixedAttributeValue) return true;
        if (value is null || value == AutomationElement.NotSupported) return null;
        return value is bool readOnly ? readOnly : throw new InvalidOperationException();
    }

    internal static FocusedPasteEditability ReadEditability(Func<AutomationPattern, object?> findPattern,
        Func<AutomationProperty, object> read)
    {
        TPattern? Acquire<TPattern>(AutomationPattern pattern, AutomationProperty availability) where TPattern : class
        {
            if (findPattern(pattern) is { } provider)
                return provider as TPattern ?? throw new InvalidOperationException();
            var reported = read(availability);
            if (reported is false || reported == AutomationElement.NotSupported) return null;
            throw new InvalidOperationException();
        }

        var valuePattern = Acquire<ValuePattern>(ValuePattern.Pattern, AutomationElement.IsValuePatternAvailableProperty);
        bool? valueReadOnly = valuePattern is not null ? read(ValuePattern.IsReadOnlyProperty) switch
        {
            bool readOnly => readOnly,
            var missing when missing == AutomationElement.NotSupported => null,
            _ => throw new InvalidOperationException(),
        } : null;
        var textPattern = Acquire<TextPattern>(TextPattern.Pattern, AutomationElement.IsTextPatternAvailableProperty);
        bool? textReadOnly = textPattern is not null ? TextReadOnlyAttribute(textPattern.DocumentRange
            .GetAttributeValue(TextPattern.IsReadOnlyAttribute)) : null;
        return new(valuePattern is not null, valueReadOnly, textPattern is not null, textReadOnly);
    }

    public IFocusedPasteElement? GetFocusedElement()
        => AutomationElement.FocusedElement is { } focused ? new Element(focused) : null;

    public PasteNativeAnchor ReadAnchor(IntPtr window) => NativePasteEnvironment.ReadFocusedAnchor(window);
    public PasteNativeAnchor ReadNativeInput(PasteTargetIdentity target) => NativePasteEnvironment.ReadForegroundInput(target);
    public Point? ReadCaret(PasteTargetIdentity target) => NativePasteEnvironment.ReadInputCaret(target);

    internal sealed class Element(AutomationElement element) : IFocusedPasteElement
    {
        private object Read(AutomationProperty property) => element.GetCurrentPropertyValue(property, ignoreDefaultValue: true);
        public int ProcessId => Read(AutomationElement.ProcessIdProperty) is int pid ? pid : 0;
        public IntPtr NativeWindow => Read(AutomationElement.NativeWindowHandleProperty) is int hwnd ? new(hwnd) : IntPtr.Zero;
        public bool HasKeyboardFocus => Read(AutomationElement.HasKeyboardFocusProperty) is true;
        public bool IsEnabled => Read(AutomationElement.IsEnabledProperty) is true;
        public bool IsPassword => element.Current.IsPassword;
        public string ControlType => Read(AutomationElement.ControlTypeProperty) is ControlType type
            ? type.ProgrammaticName.Replace("ControlType.", string.Empty) : "?";
        public bool HasGridItemPattern => Read(AutomationElement.IsGridItemPatternAvailableProperty) switch
        {
            bool available => available,
            var missing when missing == AutomationElement.NotSupported => false,
            _ => throw new InvalidOperationException(),
        };

        public FocusedPasteGridItem? ReadGridItem()
        {
            var grid = Read(GridItemPattern.ContainingGridProperty);
            var row = Read(GridItemPattern.RowProperty);
            var column = Read(GridItemPattern.ColumnProperty);
            var rowSpan = Read(GridItemPattern.RowSpanProperty);
            var columnSpan = Read(GridItemPattern.ColumnSpanProperty);
            if (grid == AutomationElement.NotSupported && row == AutomationElement.NotSupported
                && column == AutomationElement.NotSupported && rowSpan == AutomationElement.NotSupported
                && columnSpan == AutomationElement.NotSupported) return null;
            if (grid is not AutomationElement container || row is not int rowIndex || column is not int columnIndex
                || rowSpan is not int rows || columnSpan is not int columns) throw new InvalidOperationException();
            var owner = new Element(container);
            return new(owner.ProcessId, owner.GetRuntimeId(), rowIndex, columnIndex, rows, columns);
        }

        private object? FindPattern(AutomationPattern pattern)
            => element.TryGetCurrentPattern(pattern, out var provider) ? provider ?? throw new InvalidOperationException() : null;

        public FocusedPasteEditability Editability => ReadEditability(FindPattern, Read);
        public int[] GetRuntimeId() => Read(AutomationElement.RuntimeIdProperty) as int[] ?? [];
        public bool ContainsCaret(Point point) => !element.Current.IsOffscreen && element.Current.BoundingRectangle.Contains(point);
        public bool IsSelected => Read(SelectionItemPattern.IsSelectedProperty) is true;
        public IFocusedPasteElement? GetSingleSelection()
            => element.TryGetCurrentPattern(SelectionPattern.Pattern, out var provider)
                && ((SelectionPattern)provider).Current.GetSelection() is [var selected] ? new Element(selected) : null;

        public IEnumerable<IFocusedPasteElement> GetChildren()
        {
            var walker = TreeWalker.RawViewWalker;
            for (var child = walker.GetFirstChild(element); child != null; child = walker.GetNextSibling(child))
                yield return new Element(child);
        }

        public IFocusedPasteElement? GetParent()
            => TreeWalker.RawViewWalker.GetParent(element) is { } parent ? new Element(parent) : null;
    }
}
