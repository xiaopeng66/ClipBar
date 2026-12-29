namespace ClipBar.App.Services;

/// <summary>Generation and focus checks for the clipboard-to-Ctrl+V handoff.</summary>
internal static class PasteClipboardPolicy
{
    public static bool IsOwnedWrite(
        uint sequenceBeforeWrite,
        uint sequenceAfterWrite,
        uint ownerProcessId,
        uint selfProcessId,
        uint sequenceAfterOwnerLookup)
        => sequenceAfterWrite != 0
            && sequenceAfterWrite != sequenceBeforeWrite
            && ownerProcessId != 0
            && ownerProcessId == selfProcessId
            && sequenceAfterOwnerLookup == sequenceAfterWrite;

    public static bool MaySendPaste(
        IntPtr targetWindow,
        IntPtr foregroundWindow,
        uint writtenSequence,
        uint currentSequence,
        bool otherKeysDown = false)
        => targetWindow != IntPtr.Zero
            && targetWindow == foregroundWindow
            && currentSequence == writtenSequence
            && !otherKeysDown;
}
