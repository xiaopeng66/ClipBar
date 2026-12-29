namespace ClipBar.App.Services;

/// <summary>One locally observed opening/gesture, never a previous-target cache.</summary>
internal sealed record PasteOriginEvidence(PasteTargetIdentity Target, uint ClipboardSequence,
    PasteFailure Failure, Func<bool> IsCurrent)
{
    // A refused proof never retains sendable field authority. Keep the origin generation and
    // reason: clipboard/session invalidation must not become permission for a copy-only write.
    internal static PasteOriginEvidence Refused(PasteFailure failure, Func<bool> isCurrent, uint sequence = 0)
        => new(default, sequence, failure, isCurrent);
    internal PasteOriginEvidence Refuse(PasteFailure failure) => Refused(failure, IsCurrent, ClipboardSequence);

    internal PasteFailure CheckWrite(uint sequence)
    {
        if (!IsCurrent()) return PasteFailure.SessionCancelled;
        if (Failure is PasteFailure.SessionCancelled or PasteFailure.ClipboardChanged) return Failure;
        return ClipboardSequence != 0 && sequence != ClipboardSequence ? PasteFailure.ClipboardChanged : PasteFailure.None;
    }
}

internal sealed class PasteOriginCapture(IPasteHandoffEnvironment desktop, FocusedPasteProof? focused)
{
    internal async Task<PasteOriginEvidence> CaptureAsync(PasteWindowSnapshot origin, uint selfPid,
        Func<bool> isCurrent, CancellationToken token, uint? observedSequence = null)
    {
        var target = origin.IsForeground ? PasteTarget.Capture(origin, selfPid) : default;
        var sequence = observedSequence ?? desktop.ClipboardSequence;
        bool Current() => !token.IsCancellationRequested && isCurrent();
        PasteOriginEvidence Refuse(PasteFailure failure) => PasteOriginEvidence.Refused(failure, Current, sequence);
        PasteFailure Guard()
        {
            if (!Current()) return PasteFailure.SessionCancelled;
            if (sequence == 0 || desktop.ClipboardSequence != sequence) return PasteFailure.ClipboardChanged;
            if (target.Window == IntPtr.Zero) return PasteFailure.NoTarget;
            if (desktop.ForegroundWindow != origin.Window) return PasteFailure.ForegroundChanged;
            var live = desktop.Snapshot(origin.Window);
            if (!PasteTarget.IsSameWindow(target, live, selfPid)) return PasteFailure.TargetChanged;
            if (!live.IsForeground) return PasteFailure.ForegroundChanged;
            // Native and virtual kinds cannot change while proving the supplied observation.
            return live.Focus == origin.Focus ? PasteFailure.None : PasteFailure.FocusChanged;
        }
        try
        {
            var failure = Guard();
            if (failure != PasteFailure.None) return Refuse(failure);
            if (target.Focus.BlocksAutomaticPaste) return Refuse(PasteFailure.FocusUnavailable);
            if (PasteTarget.ShouldProbeFocusedField(target))
            {
                if (focused is null)
                    return Refuse(PasteFailure.FocusProbeUnavailable);
                var proof = await focused.CaptureAsync(target, selfPid, Guard, token).ConfigureAwait(true);
                failure = Guard();
                if (failure != PasteFailure.None) return Refuse(failure);
                proof = FocusedPasteProof.WithNativeFallback(target, proof);
                if (proof.Failure != PasteFailure.None) return Refuse(proof.Failure);
                target = target with { FocusedField = proof.Field, NativeFallbackAuthorized = proof.Field is null };
            }
            return new(target, sequence, PasteFailure.None, Current);
        }
        catch
        {
            return Refuse(Current() ? PasteFailure.EnvironmentUnavailable : PasteFailure.SessionCancelled);
        }
    }

    internal async Task<PasteOriginEvidence> ValidateAsync(PasteOriginEvidence evidence, uint selfPid,
        CancellationToken token, FloatingPasteSender? sender = null, IntPtr selfWindow = default)
    {
        PasteFailure Guard() => token.IsCancellationRequested ? PasteFailure.SessionCancelled : Check(evidence, selfPid, sender, selfWindow);
        var failure = Guard();
        // Inactive virtual fields cannot be queried. Only the exact verified bar may retain an
        // already-proven field by its live anchor; Handoff re-proves it after normal activation.
        if (failure == PasteFailure.None && PasteTarget.RequiresFieldRecheck(evidence.Target)
            && desktop.ForegroundWindow == evidence.Target.Window)
        {
            var proof = focused is null ? FocusedPasteResult.Refused(PasteFailure.FocusUnavailable)
                : await focused.CaptureAsync(evidence.Target, selfPid, Guard, token).ConfigureAwait(true);
            failure = Guard();
            if (failure == PasteFailure.None)
                failure = PasteTarget.MatchFieldProof(evidence.Target, proof);
        }
        return failure == PasteFailure.None ? evidence : evidence.Refuse(failure);
    }

    internal PasteFailure Check(PasteOriginEvidence evidence, uint selfPid, FloatingPasteSender? sender = null,
        IntPtr selfWindow = default)
    {
        try
        {
            var writeFailure = evidence.CheckWrite(desktop.ClipboardSequence);
            if (writeFailure != PasteFailure.None) return writeFailure;
            if (evidence.Failure != PasteFailure.None) return evidence.Failure;
            var target = evidence.Target;
            var foreground = desktop.ForegroundWindow;
            var current = desktop.Snapshot(target.Window);
            if (!PasteTarget.IsSameWindow(target, current, selfPid)) return PasteFailure.TargetChanged;
            if (foreground == target.Window)
            {
                if (!current.IsForeground) return PasteFailure.ForegroundChanged;
                if (target.FocusedField is { } liveField)
                    return focused?.CheckLiveField(target, selfPid, liveField) ?? PasteFailure.FocusUnavailable;
                return target.Focus == current.Focus && PasteTarget.HasNativeSendEvidence(target)
                    ? PasteFailure.None : PasteFailure.FocusChanged;
            }
            if (current.IsForeground || sender?.Allows(foreground, selfWindow) != true)
                return PasteFailure.ForegroundChanged;
            if (target.FocusedField is { } field)
                return (target.Focus == current.Focus
                        || current.Focus == default && current.FocusNotReportedWhileInactive)
                    && focused?.IsAnchorPresent(target, field) == true
                    ? PasteFailure.None : PasteFailure.FocusChanged;
            if (PasteTarget.HasVerifiedFocus(target with { Focus = current.Focus }))
                return target.Focus == current.Focus ? PasteFailure.None : PasteFailure.FocusChanged;
            return current.FocusNotReportedWhileInactive && current.Focus == default && desktop.IsCapturedFieldPresent(target)
                ? PasteFailure.None : PasteFailure.FocusUnavailable;
        }
        catch { return PasteFailure.EnvironmentUnavailable; }
    }
}
