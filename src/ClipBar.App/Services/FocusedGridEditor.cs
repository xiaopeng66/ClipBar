using System.Collections.Immutable;
using System.Windows;

namespace ClipBar.App.Services;

internal sealed record GridSelectionIdentity(Point Caret, ImmutableArray<int> SheetId, ImmutableArray<int> CellId)
{
    internal bool MatchesCell(IFocusedPasteElement cell) => cell.ControlType == "DataItem" && cell.IsSelected
        && cell.IsEnabled && !cell.IsPassword && cell.ContainsCaret(Caret)
        && CellId.AsSpan().SequenceEqual(cell.GetRuntimeId())
        && cell.Editability.CheckWritable("DataItem", true) == FocusedPasteRejection.None;

    internal bool MatchesSheet(IFocusedPasteElement sheet) => sheet.ControlType is "Pane" or "Group"
        && sheet.IsSelected && sheet.IsEnabled && !sheet.IsPassword && sheet.ContainsCaret(Caret)
        && SheetId.AsSpan().SequenceEqual(sheet.GetRuntimeId());

    internal static bool Matches(GridSelectionIdentity? captured, GridSelectionIdentity? current)
        => captured is null ? current is null : current is not null && captured.Caret == current.Caret
            && captured.SheetId.AsSpan().SequenceEqual(current.SheetId.AsSpan())
            && captured.CellId.AsSpan().SequenceEqual(current.CellId.AsSpan());
}

internal sealed record FocusedGridEditor(IFocusedPasteElement Editor, GridSelectionIdentity Selection,
    PasteNativeAnchor Surface, FocusedPasteGridItem Cell)
{
    internal static FocusedGridEditor? Resolve(IFocusedPasteBackend backend, IFocusedPasteElement overlay,
        PasteTargetIdentity target, PasteNativeAnchor input, CancellationToken token)
    {
        if (!PasteTarget.HasVerifiedFocus(target) || input.Window != target.Focus.Window || input.ThreadId != target.ThreadId
            || overlay.NativeWindow != input.Window || overlay.ControlType != "Pane" || !overlay.HasKeyboardFocus
            || overlay.HasGridItemPattern || overlay.Editability != default || token.IsCancellationRequested
            || backend.ReadCaret(target) is not { } caret) return null;

        bool Present(IFocusedPasteElement node) => !token.IsCancellationRequested && node.ProcessId == target.ProcessId
            && !node.IsPassword && node.IsEnabled && node.ContainsCaret(caret);

        bool SameHost(PasteNativeAnchor anchor) => anchor.BelongsTo(target) && anchor.ThreadId == input.ThreadId;

        IFocusedPasteElement? UniqueChild(IFocusedPasteElement parent, Func<IFocusedPasteElement, bool> matches)
        {
            IFocusedPasteElement? found = null;
            var count = 0;
            foreach (var child in parent.GetChildren())
            {
                if (++count > 12 || token.IsCancellationRequested) return null;
                if (child.ProcessId != target.ProcessId || !matches(child) || !child.ContainsCaret(caret)) continue;
                if (found is not null || child.IsPassword || !child.IsEnabled) return null;
                found = child;
            }
            return found;
        }

        if (!Present(overlay) || overlay.GetParent() is not { } parent || !Present(parent)
            || !SameHost(backend.ReadAnchor(parent.NativeWindow))) return null;
        var peer = UniqueChild(parent, node => node.NativeWindow != IntPtr.Zero && node.NativeWindow != input.Window
            && node.ControlType is "Custom" or "Pane");
        if (peer is null) return null;
        var surface = backend.ReadAnchor(peer.NativeWindow);
        if (!SameHost(surface) || surface.Window == target.Window || surface.Window == input.Window) return null;
        var container = UniqueChild(peer, node => node.NativeWindow == IntPtr.Zero && node.ControlType is "Pane" or "Group");
        if (container?.GetSingleSelection() is not { } sheet || !Present(sheet) || !sheet.IsSelected
            || sheet.NativeWindow != IntPtr.Zero || sheet.ControlType is not ("Pane" or "Group")
            || sheet.GetRuntimeId() is not { Length: > 0 and <= 64 } sheetId) return null;
        var frozenSheetId = ImmutableArray.CreateRange(sheetId);
        if (sheet.GetSingleSelection() is not { } cell || !Present(cell) || !cell.IsSelected
            || cell.NativeWindow != IntPtr.Zero || cell.ControlType != "DataItem" || !cell.HasGridItemPattern
            || cell.Editability.CheckWritable("DataItem", true) != FocusedPasteRejection.None
            || cell.GetRuntimeId() is not { Length: > 0 and <= 64 } cellId) return null;
        var selection = new GridSelectionIdentity(caret, frozenSheetId, ImmutableArray.CreateRange(cellId));
        if (cell.ReadGridItem() is not { } grid || !grid.IsValidFor(target.ProcessId)) return null;
        var frozenGrid = grid with { RuntimeId = grid.RuntimeId!.ToArray() };
        var editor = UniqueChild(cell, node => node.HasKeyboardFocus);
        if (editor is null || editor.ControlType != "Edit" || editor.NativeWindow != IntPtr.Zero || editor.HasGridItemPattern
            || editor.Editability.CheckWritable("Edit", false) != FocusedPasteRejection.None) return null;
        return new(editor, selection, surface, frozenGrid);
    }

    internal bool Confirm(IFocusedPasteBackend backend, PasteTargetIdentity target, PasteNativeAnchor input,
        PasteNativeAnchor anchor, FocusedPasteGridItem? cell, ImmutableArray<int> runtimeId, CancellationToken token)
        => Surface == anchor && FocusedPasteGridItem.Matches(Cell, cell) && !token.IsCancellationRequested
            && backend.GetFocusedElement() is { } overlay && overlay.ProcessId == target.ProcessId && !overlay.IsPassword
            && Resolve(backend, overlay, target, input, token) is { } current && current.Surface == Surface
            && GridSelectionIdentity.Matches(Selection, current.Selection) && FocusedPasteGridItem.Matches(Cell, current.Cell)
            && runtimeId.AsSpan().SequenceEqual(current.Editor.GetRuntimeId()) && backend.ReadCaret(target) == Selection.Caret;
}
