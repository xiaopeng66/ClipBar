using System.Diagnostics;

namespace ClipBar.App.Services;

/// <summary>Pasted means the input API accepted the chord, not that the application inserted it.</summary>
public enum PasteOutcome
{
    Pasted,
    CopiedOnly,
    CopyFailed,
    Cancelled,
}

public enum PasteStage { Copy, Target, Focus, Foreground, Keys, Integrity, Clipboard, Send, Session }
public enum PasteFailure
{
    None, CopyOnlyRequested, CopyFailed, NoTarget, TargetChanged, FocusUnavailable, FocusChanged,
    ForegroundDenied, ForegroundChanged, KeysTimeout, KeysChanged, PermissionDenied, PermissionUnknown,
    ClipboardChanged, SessionCancelled, SendFailed, SendPartial, EnvironmentUnavailable, FocusProbeUnavailable,
}

/// <summary>Metadata only. No clipboard data, UI values, titles, paths or exception messages.</summary>
public readonly record struct PasteDiagnostic(long SessionGeneration, PasteStage Stage, PasteFailure Reason,
    long ElapsedMilliseconds, uint InsertedInputs = 0, int NativeError = 0);

internal enum PasteIntegrityStatus { Allowed, Denied, Unknown }
internal readonly record struct PasteSendResult(uint InsertedInputs, int NativeError = 0)
{
    public const uint ChordInputCount = 4;
    public bool Submitted => InsertedInputs == ChordInputCount;
}

/// <summary>Only external reads/effects are injectable; the complete safety chain stays real.</summary>
internal interface IPasteHandoffEnvironment
{
    PasteWindowSnapshot Snapshot(IntPtr window);
    bool IsCapturedFieldPresent(PasteTargetIdentity target) => false;
    IntPtr ForegroundWindow { get; }
    uint ClipboardSequence { get; }
    bool OtherKeysDown { get; }
    PasteIntegrityStatus CheckIntegrity(IntPtr window);
    void Activate(IntPtr window);
    PasteSendResult SendPaste();
    Task DelayAsync(int milliseconds, CancellationToken cancellationToken);
}

internal sealed class PasteHandoff(IPasteHandoffEnvironment environment, FocusedPasteProof? mainFocus = null,
    FloatingPasteSender? floatingSender = null)
{
    public async Task<PasteOutcome> SendAsync(
        PasteTargetIdentity target, uint clipboardSequence, uint selfProcessId,
        IntPtr selfWindow = default, CancellationToken cancellationToken = default,
        long sessionGeneration = 0, Func<bool>? isSessionCurrent = null,
        Action<PasteDiagnostic>? diagnostic = null, PasteFailure unverifiedReason = PasteFailure.None)
    {
        var clock = Stopwatch.StartNew();
        var stage = PasteStage.Target;
        var handoffStarted = false;
        bool IsPanelSender(IntPtr foreground) => selfWindow != IntPtr.Zero && foreground == selfWindow
            || floatingSender?.Allows(foreground, selfWindow) == true;

        PasteOutcome Finish(PasteOutcome outcome, PasteStage at, PasteFailure reason, PasteSendResult send = default)
        {
            // A diagnostic sink must not change whether input is sent or cause a retry.
            try { diagnostic?.Invoke(new(sessionGeneration, at, reason, clock.ElapsedMilliseconds, send.InsertedInputs, send.NativeError)); }
            catch { }
            return outcome;
        }

        (PasteStage Stage, PasteFailure Reason)? CheckTransaction()
        {
            stage = PasteStage.Session;
            if (cancellationToken.IsCancellationRequested || (isSessionCurrent is not null && !isSessionCurrent())
                || (floatingSender is not null && !floatingSender.IsPairCurrent(selfWindow)))
                return (stage, PasteFailure.SessionCancelled);

            stage = PasteStage.Clipboard;
            if (clipboardSequence == 0 || environment.ClipboardSequence != clipboardSequence)
                return (stage, PasteFailure.ClipboardChanged);
            return null;
        }

        (PasteStage Stage, PasteFailure Reason)? Guard(bool requireForeground)
        {
            if (CheckTransaction() is { } cancelled) return cancelled;
            stage = PasteStage.Target;
            if (target.Window == IntPtr.Zero)
            {
                var reason = unverifiedReason == PasteFailure.None ? PasteFailure.NoTarget : unverifiedReason;
                return (StageFor(reason), reason);
            }
            if (target.Window == selfWindow || target.ProcessId == selfProcessId)
                return (stage, PasteFailure.TargetChanged);

            stage = PasteStage.Focus;
            if (unverifiedReason != PasteFailure.None) return (StageFor(unverifiedReason), unverifiedReason);
            if (target.Focus.BlocksAutomaticPaste) return (stage, PasteFailure.FocusUnavailable);
            var field = target.FocusedField;
            if (PasteTarget.RequiresFieldRecheck(target) && mainFocus is null) return (stage, PasteFailure.FocusUnavailable);
            if (field is null && !PasteTarget.HasNativeSendEvidence(target))
            {
                var reason = unverifiedReason == PasteFailure.None ? PasteFailure.FocusUnavailable : unverifiedReason;
                return (StageFor(reason), reason);
            }
            var current = environment.Snapshot(target.Window);
            stage = PasteStage.Target;
            if (!PasteTarget.IsSameWindow(target, current, selfProcessId)) return (stage, PasteFailure.TargetChanged);
            stage = PasteStage.Focus;
            var currentTarget = target with { Focus = current.Focus };
            if (field is not null)
            {
                // An inactive virtual field cannot be queried for focus. Its live anchor may
                // authorize the same-root activation only; definitive focus is checked below.
                if (mainFocus is null || !mainFocus.IsAnchorPresent(target, field)) return (stage, PasteFailure.FocusUnavailable);
                if (target.Focus != current.Focus
                    && !(current.Focus == default && current.FocusNotReportedWhileInactive
                        && !current.IsForeground && !requireForeground && IsPanelSender(environment.ForegroundWindow)))
                    return (stage, PasteFailure.FocusChanged);
                if (environment.ForegroundWindow == target.Window)
                {
                    if (!current.IsForeground || !mainFocus.IsInputCurrent(target, field)) return (stage, PasteFailure.FocusChanged);
                }
                else if (requireForeground || current.IsForeground || !IsPanelSender(environment.ForegroundWindow))
                    return (PasteStage.Foreground, PasteFailure.ForegroundChanged);
            }
            else if (!PasteTarget.HasVerifiedFocus(currentTarget))
            {
                // Losing foreground can remove the native focus report without destroying the
                // captured field. This permits one normal panel-to-editor activation, not input.
                if (requireForeground || !current.FocusNotReportedWhileInactive
                    || current.IsForeground || current.Focus != default || !IsPanelSender(environment.ForegroundWindow)
                    || !environment.IsCapturedFieldPresent(target))
                    return (stage, PasteFailure.FocusUnavailable);
            }
            else if (target.Focus != current.Focus) return (stage, PasteFailure.FocusChanged);

            stage = PasteStage.Integrity;
            var integrity = environment.CheckIntegrity(target.Window);
            if (integrity != PasteIntegrityStatus.Allowed)
                return (stage, integrity == PasteIntegrityStatus.Denied ? PasteFailure.PermissionDenied : PasteFailure.PermissionUnknown);

            stage = PasteStage.Foreground;
            var foreground = environment.ForegroundWindow;
            if (foreground == target.Window ? !current.IsForeground : requireForeground || !IsPanelSender(foreground))
                return (stage, PasteFailure.ForegroundChanged);
            return null;
        }

        PasteOutcome Refuse((PasteStage Stage, PasteFailure Reason) problem)
            => Finish(problem.Reason is PasteFailure.SessionCancelled or PasteFailure.ClipboardChanged or PasteFailure.KeysChanged
                    || (handoffStarted && problem.Reason == PasteFailure.ForegroundChanged)
                ? PasteOutcome.Cancelled : PasteOutcome.CopiedOnly, problem.Stage, problem.Reason);

        async Task<(PasteStage Stage, PasteFailure Reason)?> RevalidateFieldAsync(bool requireKeysUp)
        {
            if (mainFocus is null) return (PasteStage.Focus, PasteFailure.FocusUnavailable);
            PasteFailure CheckRequest() => Guard(requireForeground: true)?.Reason
                ?? (requireKeysUp && environment.OtherKeysDown ? PasteFailure.KeysChanged : PasteFailure.None);
            stage = PasteStage.Focus;
            var proof = await mainFocus.CaptureAsync(target, selfProcessId, CheckRequest, cancellationToken).ConfigureAwait(true);
            if (Guard(requireForeground: true) is { } afterProbe) return afterProbe;
            if (requireKeysUp && environment.OtherKeysDown) return (PasteStage.Keys, PasteFailure.KeysChanged);
            var failure = PasteTarget.MatchFieldProof(target, proof);
            if (failure != PasteFailure.None) return (StageFor(failure), failure);
            if (target.FocusedField is { } field && (!mainFocus.IsAnchorPresent(target, field) || !mainFocus.IsInputCurrent(target, field)))
                return (PasteStage.Focus, PasteFailure.FocusChanged);
            return null;
        }

        try
        {
            if (Guard(requireForeground: false) is { } initial) return Refuse(initial);

            // Only a panel -> the exact frozen target handoff is allowed. A third window is
            // user intent, including while a request waited in either transaction queue.
            if (environment.ForegroundWindow != target.Window)
            {
                // Reads can themselves race; recheck immediately before the ONLY activation.
                if (Guard(requireForeground: false) is { } beforeActivation) return Refuse(beforeActivation);
                if (environment.ForegroundWindow != target.Window)
                {
                    stage = PasteStage.Foreground;
                    if (!IsPanelSender(environment.ForegroundWindow))
                        return Finish(PasteOutcome.CopiedOnly, stage, PasteFailure.ForegroundChanged);
                    handoffStarted = true;
                    environment.Activate(target.Window);
                    await environment.DelayAsync(60, cancellationToken).ConfigureAwait(true);
                    if (CheckTransaction() is { } cancelled) return Refuse(cancelled);
                    stage = PasteStage.Foreground;
                    if (IsPanelSender(environment.ForegroundWindow))
                        return Finish(PasteOutcome.CopiedOnly, stage, PasteFailure.ForegroundDenied);
                    // A virtual child can change while its hosting HWND stays identical. Verify
                    // its exact identity on return, before waiting for keys or settling further.
                    if (PasteTarget.RequiresFieldRecheck(target)
                        && await RevalidateFieldAsync(requireKeysUp: false).ConfigureAwait(true) is { } returned)
                        return Refuse(returned);
                }
            }

            handoffStarted = true;
            if (Guard(requireForeground: true) is { } afterActivation) return Refuse(afterActivation);

            for (var attempt = 0; ; attempt++)
            {
                if (Guard(requireForeground: true) is { } waiting) return Refuse(waiting);
                stage = PasteStage.Keys;
                if (!environment.OtherKeysDown) break;
                if (attempt == 8) return Finish(PasteOutcome.CopiedOnly, stage, PasteFailure.KeysTimeout);
                await environment.DelayAsync(100, cancellationToken).ConfigureAwait(true);
            }

            // Allow the original native field to settle, but never restore focus or pick another
            // child. Unknown or changed focus at any point is copy-only.
            stage = PasteStage.Focus;
            await environment.DelayAsync(60, cancellationToken).ConfigureAwait(true);
            if (Guard(requireForeground: true) is { } final) return Refuse(final);
            stage = PasteStage.Keys;
            if (environment.OtherKeysDown) return Finish(PasteOutcome.Cancelled, stage, PasteFailure.KeysChanged);

            // SendInput has no HWND argument: this last check cannot make validation+send atomic.
            // There is no retry, and API success must not be described as confirmed insertion.
            if (Guard(requireForeground: true) is { } immediatelyBeforeSend) return Refuse(immediatelyBeforeSend);
            if (PasteTarget.RequiresFieldRecheck(target)
                && await RevalidateFieldAsync(requireKeysUp: true).ConfigureAwait(true) is { } finalProof)
                return Refuse(finalProof);
            stage = PasteStage.Keys;
            if (environment.OtherKeysDown) return Finish(PasteOutcome.Cancelled, stage, PasteFailure.KeysChanged);
            stage = PasteStage.Clipboard;
            if (environment.ClipboardSequence != clipboardSequence)
                return Finish(PasteOutcome.Cancelled, stage, PasteFailure.ClipboardChanged);
            stage = PasteStage.Session;
            if (cancellationToken.IsCancellationRequested || (isSessionCurrent is not null && !isSessionCurrent())
                || (floatingSender is not null && !floatingSender.IsPairCurrent(selfWindow)))
                return Finish(PasteOutcome.Cancelled, stage, PasteFailure.SessionCancelled);
            stage = PasteStage.Foreground;
            if (environment.ForegroundWindow != target.Window)
                return Finish(PasteOutcome.Cancelled, stage, PasteFailure.ForegroundChanged);
            stage = PasteStage.Send;
            var sent = environment.SendPaste();
            return Finish(sent.Submitted ? PasteOutcome.Pasted : PasteOutcome.CopiedOnly, stage,
                sent.Submitted ? PasteFailure.None : sent.InsertedInputs == 0 ? PasteFailure.SendFailed : PasteFailure.SendPartial, sent);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Finish(PasteOutcome.Cancelled, PasteStage.Session, PasteFailure.SessionCancelled);
        }
        catch
        {
            // Do not put exception text (which may contain an editor's data) in diagnostics.
            return Finish(PasteOutcome.CopiedOnly, stage,
                stage == PasteStage.Send ? PasteFailure.SendFailed : PasteFailure.EnvironmentUnavailable);
        }
    }

    internal static PasteStage StageFor(PasteFailure reason) => reason switch
    {
        PasteFailure.CopyOnlyRequested or PasteFailure.CopyFailed => PasteStage.Copy,
        PasteFailure.FocusUnavailable or PasteFailure.FocusChanged or PasteFailure.FocusProbeUnavailable => PasteStage.Focus,
        PasteFailure.ForegroundDenied or PasteFailure.ForegroundChanged => PasteStage.Foreground,
        PasteFailure.KeysTimeout or PasteFailure.KeysChanged => PasteStage.Keys,
        PasteFailure.PermissionDenied or PasteFailure.PermissionUnknown => PasteStage.Integrity,
        PasteFailure.ClipboardChanged => PasteStage.Clipboard,
        PasteFailure.SessionCancelled => PasteStage.Session,
        PasteFailure.SendFailed or PasteFailure.SendPartial => PasteStage.Send,
        _ => PasteStage.Target,
    };

    internal static async Task<bool> WaitForKeyReleaseAsync(
        Func<bool> anyOtherKeyDown, Func<int, Task> delay, Func<bool>? mayContinue = null)
    {
        for (var attempt = 0; attempt < 8 && anyOtherKeyDown(); attempt++)
        {
            if (mayContinue is not null && !mayContinue()) return false;
            await delay(100).ConfigureAwait(true);
        }
        return (mayContinue is null || mayContinue()) && !anyOtherKeyDown();
    }
}
