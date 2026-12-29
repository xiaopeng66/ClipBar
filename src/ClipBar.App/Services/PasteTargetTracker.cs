using ClipBar.App.Platform;

namespace ClipBar.App.Services;

/// <summary>A native focus identity, never a value, title, document or guessed child control.</summary>
public readonly record struct PasteFocusIdentity(IntPtr Window, uint ProcessId, uint ThreadId, string ClassName)
{
    private const long EditPasswordStyle = 0x0020;
    private const long EditReadOnlyStyle = 0x0800;

    internal bool IsReadOnly { get; private init; }
    internal bool IsPassword { get; private init; }
    internal bool BlocksAutomaticPaste => IsReadOnly || IsPassword;

    internal PasteFocusIdentity WithEditStyle(long style)
        => this with
        {
            IsReadOnly = (style & EditReadOnlyStyle) != 0,
            IsPassword = (style & EditPasswordStyle) != 0,
        };
}

/// <summary>Frozen before the first await; the two-argument form alone is not safe for input.</summary>
public readonly record struct PasteTargetIdentity(IntPtr Window, uint ProcessId)
{
    public uint ThreadId { get; init; }
    public string WindowClass { get; init; } = string.Empty;
    public PasteFocusIdentity Focus { get; init; }
    internal FocusedPasteField? FocusedField { get; init; }
    internal bool NativeFallbackAuthorized { get; init; }
}

/// <summary>Injectable native metadata. Reading never activates a window or inspects its contents.</summary>
public readonly record struct PasteWindowSnapshot(IntPtr Window, uint ProcessId, bool IsWindow, string ClassName, bool IsShellSurface = false)
{
    public uint ThreadId { get; init; }
    public PasteFocusIdentity Focus { get; init; }
    public bool IsForeground { get; init; }
    internal bool FocusNotReportedWhileInactive { get; init; }
}

internal sealed class PasteTargetTracker(uint selfProcessId)
{
    private long _generation;
    private bool _tracking;
    private PasteTargetIdentity _target;
    private PasteTargetIdentity _confirmedTarget;
    private PasteTargetIdentity _beforeActivation;
    // Epoch of confirmed request evidence, not of polling or identical/self requests. A
    // frozen operation may outlive a normal paste hide, but not a changed/invalidated field.
    public long Revision { get; private set; }

    private PasteTargetIdentity CaptureForeground(PasteWindowSnapshot snapshot)
        => snapshot.IsForeground ? PasteTarget.Capture(snapshot, selfProcessId) : default;

    private void ConfirmTarget(PasteTargetIdentity target)
    {
        if (_confirmedTarget != target) Revision++;
        _target = _confirmedTarget = target;
    }

    public void StartSession(long generation, PasteWindowSnapshot foreground)
    {
        _generation = generation;
        _tracking = true;
        // A shell/tray/self activation is not evidence that a previous session's editor is safe.
        _beforeActivation = default;
        Revision++;
        _target = _confirmedTarget = CaptureForeground(foreground);
    }

    public void Observe(long generation, PasteWindowSnapshot foreground, bool trackingAllowed = true)
    {
        if (!_tracking || generation != _generation || !trackingAllowed)
        {
            return;
        }

        var candidate = CaptureForeground(foreground);
        if (candidate != default)
        {
            _target = candidate;
        }
    }

    /// <summary>
    /// WM_MOUSEACTIVATE runs before a pinned panel takes the foreground. Capture the actual
    /// external focus now, even while polling is suspended; WM_ACTIVATE's lParam alone is not
    /// evidence that an input field was focused. Never activate or search for a child here.
    /// </summary>
    public void ObserveBeforePanelActivation(PanelSessionState session, Func<PasteWindowSnapshot> snapshotForeground)
    {
        var generation = session.Generation;
        if (!MayRead(session, generation) || !session.HasCompletedShow) return;
        var foreground = snapshotForeground();
        if (!MayRead(session, generation)) return;
        _beforeActivation = IsKnownSelf(foreground) ? default : CaptureForeground(foreground);
        ObserveRequestSource(generation, foreground);
    }

    private bool MayRead(PanelSessionState session, long generation)
        => _tracking && generation == _generation && session.MayAffectVisibleSession(generation)
           && !session.CancellationToken.IsCancellationRequested;

    /// <summary>
    /// Activation can confirm a pre-activation snapshot, not manufacture a focused target from
    /// the previous top-level HWND. Deactivation caused by our own handoff is ignored.
    /// </summary>
    public void ObservePanelActivation(long generation, IntPtr activationFlags, PasteWindowSnapshot previousWindow)
    {
        var activation = activationFlags.ToInt64() & 0xFFFF;
        if (!_tracking || generation != _generation || activation is not (1 or 2))
        {
            return;
        }

        if (IsKnownSelf(previousWindow))
        {
            // Returning from our menu/dialog/floating surface is not new external evidence.
            _target = _confirmedTarget;
            _beforeActivation = default;
            return;
        }

        // If the native snapshot itself still observes a foreground focus it is sufficient.
        // Otherwise only the exact pre-activation window AND field can confirm this return.
        var candidate = CaptureForeground(previousWindow);
        ConfirmTarget(candidate != default ? candidate
            : _beforeActivation != default && PasteTarget.IsSameWindow(_beforeActivation, previousWindow, selfProcessId)
                ? _beforeActivation : default);
        _beforeActivation = default;
    }

    /// <summary>The exact native-entry bridge used by MainWindow; native reads stay injectable.</summary>
    public void ObservePanelActivation(PanelSessionState session, IntPtr activationFlags,
        IntPtr previousWindow, Func<IntPtr, PasteWindowSnapshot> snapshotWindow)
    {
        var generation = session.Generation;
        var activation = activationFlags.ToInt64() & 0xFFFF;
        if (!_tracking || generation != _generation || !session.HasCompletedShow
            || !session.MayAffectVisibleSession(generation) || session.CancellationToken.IsCancellationRequested
            || activation is not (1 or 2))
        {
            return;
        }

        var source = snapshotWindow(previousWindow);
        if (session.MayAffectVisibleSession(generation) && !session.CancellationToken.IsCancellationRequested)
        {
            ObservePanelActivation(generation, activationFlags, source);
        }
    }

    /// <summary>
    /// Synchronous user-request boundary, before any queue/await. A non-activating menu can be
    /// clicked while B still has the foreground; that B is request evidence, not a late fallback.
    /// Self foreground requires confirmed show/activation/request evidence, never only a poll.
    /// </summary>
    public PasteTargetIdentity FreezeForRequest(PanelSessionState session, Func<PasteWindowSnapshot> snapshotForeground)
    {
        var generation = session.Generation;
        if (!_tracking || generation != _generation || !session.MayAffectVisibleSession(generation)
            || session.CancellationToken.IsCancellationRequested)
        {
            return default;
        }

        var foreground = snapshotForeground();
        if (!session.MayAffectVisibleSession(generation) || session.CancellationToken.IsCancellationRequested
            || !_tracking || generation != _generation)
        {
            return default;
        }

        return ObserveRequestSource(generation, foreground);
    }

    public PasteTargetIdentity ObserveRequestSource(long generation, PasteWindowSnapshot foreground)
    {
        if (!_tracking || generation != _generation)
        {
            return default;
        }

        ConfirmTarget(IsKnownSelf(foreground)
            ? _confirmedTarget
            : CaptureForeground(foreground));
        return _target;
    }

    private bool IsKnownSelf(PasteWindowSnapshot window)
        => window.Window != IntPtr.Zero && window.IsWindow
           && window.ProcessId != 0 && window.ProcessId == selfProcessId;

    public void StopSession(long generation)
    {
        if (generation == _generation)
        {
            _tracking = false;
            _target = _confirmedTarget = _beforeActivation = default;
        }
    }

    public PasteTargetIdentity Freeze() => _target;
}
