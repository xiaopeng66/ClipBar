using ClipBar.Core.Models;

namespace ClipBar.Core.Clipboard;

public enum ClipRestoreStatus
{
    Restored,
    AlreadyExists,
    IdConflict,
}

/// <summary>Item is the actual restored or retained resident, never the rejected input snapshot.</summary>
public sealed record ClipRestoreResult(ClipRestoreStatus Status, ClipItem? Item);
