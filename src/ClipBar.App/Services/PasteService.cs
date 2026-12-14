using System.Collections.Specialized;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;
using ClipBar.App.Platform;
using ClipBar.Core.Models;
using System.IO;

namespace ClipBar.App.Services;

public sealed class PasteService
{
    private readonly Action<TimeSpan, string?> _suppress;
    private readonly IPasteHandoffEnvironment _handoffEnvironment;
    private readonly Func<ClipItem, bool, CancellationToken, Task<(bool Written, uint Sequence)>>? _writeClipboard;
    private readonly Func<ClipItem, uint, CancellationToken, Task> _restoreClipboard;
    private readonly PasteTransactionGate _pasteTransactionGate = new();
    internal FocusedPasteProof? FocusedPaste { get; }
    internal FocusedPasteProof? MainFocusedPaste => FocusedPaste;

    public PasteService(ClipboardMonitor monitor)
        : this(monitor.Suppress)
    {
    }

    /// <summary>Seam for tests: the clipboard monitor's suppression is the only thing we need from it.</summary>
    public PasteService(Action<TimeSpan, string?> suppress)
        : this(suppress, new NativePasteEnvironment())
    {
    }

    /// <summary>External seams only: synthetic tests keep the real shared transaction gate.</summary>
    internal PasteService(Action<TimeSpan, string?> suppress, IPasteHandoffEnvironment handoffEnvironment,
        Func<ClipItem, bool, CancellationToken, Task<(bool Written, uint Sequence)>>? writeClipboard = null,
        Func<ClipItem, uint, CancellationToken, Task>? restoreClipboard = null,
        IFocusedPasteBackend? focusedBackend = null)
    {
        _suppress = suppress;
        _handoffEnvironment = handoffEnvironment;
        _writeClipboard = writeClipboard;
        _restoreClipboard = restoreClipboard ?? RestoreClipboardAsync;
        if (focusedBackend is null && handoffEnvironment is NativePasteEnvironment)
            focusedBackend = new NativeFocusedPasteBackend();
        if (focusedBackend is not null)
            FocusedPaste = new FocusedPasteProof(handoffEnvironment, focusedBackend);
    }

    /// <summary>
    /// Why <paramref name="item"/> cannot reach the clipboard at all, or null when it can. Pure, so
    /// the "never paste stale content" rule is testable without a live clipboard.
    /// </summary>
    public static string? DescribeUncopyable(ClipItem item, Func<string, bool> fileExists)
    {
        switch (item.Kind)
        {
            case ClipKind.Text:
                return null;
            case ClipKind.Image:
                if (string.IsNullOrWhiteSpace(item.ImagePath))
                {
                    return "image clip has no path";
                }

                return fileExists(item.ImagePath) ? null : "image file is gone";
            case ClipKind.Files:
                return item.FilePaths.Count == 0 ? "file list is empty" : null;
            default:
                return $"unknown clip kind {item.Kind}";
        }
    }

    /// <summary>
    /// Whether this write should include the HTML flavour. "Paste as plain text" (A1) and
    /// clips without HTML both skip it, so the target editor receives unformatted text.
    /// </summary>
    public static bool ShouldWriteHtml(ClipItem item, bool plainTextOnly)
        => !plainTextOnly && !string.IsNullOrWhiteSpace(item.Html);

    /// <summary>
    /// Puts <paramref name="item"/> on the clipboard. Returns false when nothing was written — an
    /// image whose file has since been trimmed away, an empty file list, or every attempt losing
    /// the clipboard race. The caller must not paste in that case: a blind Ctrl+V would inject
    /// whatever the clipboard held *before* (often the password the user copied last).
    /// </summary>
    public async Task<bool> SetClipboardAsync(
        ClipItem item, bool plainTextOnly = false, CancellationToken cancellationToken = default)
        => (await SetClipboardWithSequenceAsync(item, plainTextOnly, cancellationToken).ConfigureAwait(true)).Written;

    /// <summary>
    /// Writes and returns the clipboard sequence observed immediately after our own write. The
    /// handoff must use that generation: sampling the sequence later let a foreign write in the gap
    /// be treated as ours, so the second check could not tell its content from this clip (F-046).
    /// </summary>
    internal async Task<(bool Written, uint Sequence)> SetClipboardWithSequenceAsync(
        ClipItem item, bool plainTextOnly = false, CancellationToken cancellationToken = default)
    {
        var result = await WriteClipboardAsync(item, plainTextOnly, cancellationToken, checkWrite: null).ConfigureAwait(true);
        return (result.Written, result.Sequence);
    }

    private async Task<(bool Written, uint Sequence, PasteFailure Refusal)> WriteClipboardAsync(
        ClipItem item, bool plainTextOnly, CancellationToken cancellationToken, Func<PasteFailure>? checkWrite)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (DescribeUncopyable(item, File.Exists) is { } problem)
        {
            AppLog.Write("Paste: " + problem + ", nothing copied");
            return (false, 0, PasteFailure.None);
        }

        // Decode the image once, before the clipboard retry loop. Measured: a damaged, truncated
        // or non-PNG file throws NotSupportedException / FileFormatException out of EndInit, and a
        // malformed path throws UriFormatException — none of them a COMException, so all of them
        // used to escape this method. By then the panel had already hidden and the caller is
        // async void with no catch, so the user got no paste and no message. Decoding outside the
        // loop also means a retry re-runs the clipboard write only, not the whole decode.
        BitmapImage? image = null;
        if (item.Kind == ClipKind.Image)
        {
            image = TryDecodeImage(item.ImagePath!);
            if (image is null)
            {
                AppLog.Write("Paste: image file could not be decoded, nothing copied");
                return (false, 0, PasteFailure.None);
            }
        }

        // The hash lets the monitor filter our own write out after the window expires while still
        // capturing a genuine user copy made inside it (G-10). Registered only once the item is
        // known to be copyable: a failed paste used to leave the suppression behind, so the
        // immediate genuine copy of the same content was dropped (F-053).
        _suppress(TimeSpan.FromMilliseconds(700), item.Hash);

        for (var attempt = 0; attempt < 5; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (checkWrite?.Invoke() is { } refusal && refusal != PasteFailure.None)
                return (false, 0, refusal);
            try
            {
                switch (item.Kind)
                {
                    case ClipKind.Text:
                    {
                        var data = new DataObject();
                        data.SetData(DataFormats.UnicodeText, item.Text ?? string.Empty);
                        if (ShouldWriteHtml(item, plainTextOnly))
                        {
                            data.SetData(DataFormats.Html, HtmlFormatHelper.Build(item.Html!, item.Text));
                        }

                        Clipboard.SetDataObject(data, copy: true);
                        return (true, NativeMethods.GetClipboardSequenceNumber(), PasteFailure.None);
                    }
                    case ClipKind.Image:
                    {
                        var data = new DataObject();
                        data.SetImage(image!);
                        Clipboard.SetDataObject(data, copy: true);
                        return (true, NativeMethods.GetClipboardSequenceNumber(), PasteFailure.None);
                    }
                    case ClipKind.Files:
                    {
                        // SetFileDropList copies by default (verified: the data survives the
                        // writing process exiting), so it needs no explicit copy: true.
                        var files = new StringCollection();
                        files.AddRange(item.FilePaths.ToArray());
                        Clipboard.SetFileDropList(files);
                        return (true, NativeMethods.GetClipboardSequenceNumber(), PasteFailure.None);
                    }
                }
            }
            catch (COMException)
            {
            }
            catch (ExternalException)
            {
            }

            await Task.Delay(40, cancellationToken).ConfigureAwait(true);
        }

        if (checkWrite?.Invoke() is { } finalRefusal && finalRefusal != PasteFailure.None)
            return (false, 0, finalRefusal);
        AppLog.Write("Paste: clipboard stayed locked, gave up after 5 attempts");
        return (false, 0, PasteFailure.None);
    }

    /// <summary>
    /// Decodes the clip's PNG, or null when the file is unreadable as an image. Measured against
    /// three damaged shapes (0-byte, truncated PNG header, plain text named .png): they throw
    /// <c>NotSupportedException</c> / <c>FileFormatException</c>, never the COM exceptions the
    /// clipboard loop catches. <c>File.Exists</c> returns true for all of them, so the
    /// <see cref="DescribeUncopyable"/> gate cannot catch this — the decode has to.
    /// </summary>
    private static BitmapImage? TryDecodeImage(string path)
    {
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(path, UriKind.Absolute);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex)
        {
            // The set is wide on purpose: UriFormatException for a malformed path, the two above
            // for a bad file, IOException for a file locked or deleted between the Exists check
            // and the read. Any of them means "this image cannot be put on the clipboard".
            // Decoder/IO exceptions can include the clipboard's file path. Log metadata only.
            AppLog.Write($"Paste: decode image failed, type={ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>Captures through the same external adapter used for handoff validation.</summary>
    internal PasteTargetIdentity CaptureTarget(IntPtr targetWindow, uint selfProcessId = 0)
        => PasteTarget.Capture(_handoffEnvironment.Snapshot(targetWindow),
            selfProcessId == 0 ? (uint)Environment.ProcessId : selfProcessId);

    internal uint ClipboardSequence => _handoffEnvironment.ClipboardSequence;
    internal PasteWindowSnapshot SnapshotForeground()
    {
        var foreground = _handoffEnvironment.ForegroundWindow;
        var snapshot = _handoffEnvironment.Snapshot(foreground);
        return snapshot with { IsForeground = snapshot.IsForeground && _handoffEnvironment.ForegroundWindow == foreground };
    }

    internal Task<PasteOriginEvidence> CaptureOriginAsync(PasteWindowSnapshot origin, Func<bool> isCurrent,
        CancellationToken token, uint? observedSequence = null)
        => new PasteOriginCapture(_handoffEnvironment, FocusedPaste).CaptureAsync(origin, (uint)Environment.ProcessId,
            isCurrent, token, observedSequence);

    internal Task<PasteOriginEvidence> ValidateOriginAsync(PasteOriginEvidence evidence, CancellationToken token,
        FloatingPasteSender? sender = null, IntPtr selfWindow = default)
        => new PasteOriginCapture(_handoffEnvironment, FocusedPaste).ValidateAsync(evidence, (uint)Environment.ProcessId,
            token, sender, selfWindow);

    internal PasteFailure CheckOrigin(PasteOriginEvidence evidence, FloatingPasteSender? sender = null, IntPtr selfWindow = default)
        => new PasteOriginCapture(_handoffEnvironment, FocusedPaste).Check(evidence, (uint)Environment.ProcessId, sender, selfWindow);

    /// <summary>
    /// Compatibility entry for the compact/floating surface. Capture the complete identity
    /// synchronously before the shared transaction queue, at the caller's invocation time.
    /// </summary>
    public Task<PasteOutcome> PasteAsync(
        ClipItem item,
        IntPtr targetWindow,
        bool paste,
        IntPtr selfWindow = default,
        uint selfProcessId = 0,
        bool plainTextOnly = false,
        bool restoreClipboardAfterPaste = false)
    {
        var selfPid = selfProcessId == 0 ? (uint)Environment.ProcessId : selfProcessId;
        var target = CaptureTarget(targetWindow, selfPid);
        return PasteAsync(item, target, paste, selfWindow, selfPid, plainTextOnly, restoreClipboardAfterPaste);
    }

    /// <summary>Copies and pastes only to the immutable identity frozen by the requesting surface.</summary>
    public Task<PasteOutcome> PasteAsync(
        ClipItem item,
        PasteTargetIdentity target,
        bool paste,
        IntPtr selfWindow = default,
        uint selfProcessId = 0,
        bool plainTextOnly = false,
        bool restoreClipboardAfterPaste = false,
        CancellationToken cancellationToken = default,
        long sessionGeneration = 0,
        Func<bool>? isSessionCurrent = null,
        Action<PasteDiagnostic>? diagnostic = null)
        => RunTransactionAsync(item, target, paste, selfWindow, selfProcessId, plainTextOnly,
            restoreClipboardAfterPaste, cancellationToken, sessionGeneration, isSessionCurrent, diagnostic);

    internal Task<PasteOutcome> PasteMainAsync(ClipItem item, PasteTargetIdentity target, bool paste,
        IntPtr selfWindow, uint selfProcessId, bool plainTextOnly, CancellationToken cancellationToken,
        long sessionGeneration, Func<bool> isSessionCurrent, Func<PasteFailure> checkWrite,
        PasteFailure unverifiedReason, Action<PasteDiagnostic> diagnostic)
        => RunTransactionAsync(item, target, paste, selfWindow, selfProcessId, plainTextOnly,
            false, cancellationToken, sessionGeneration, isSessionCurrent, diagnostic, checkWrite, unverifiedReason);

    internal Task<PasteOutcome> PasteCompactAsync(ClipItem item, PasteTargetIdentity target, IntPtr selfWindow,
        CancellationToken token, long generation, Func<bool> isCurrent, Func<PasteFailure> checkWrite,
        PasteFailure unverifiedReason, Action<PasteDiagnostic> diagnostic, FloatingPasteSender? sender = null)
        => RunTransactionAsync(item, target, true, selfWindow, (uint)Environment.ProcessId, false,
            true, token, generation, isCurrent, diagnostic, checkWrite, unverifiedReason, sender);

    private async Task<PasteOutcome> RunTransactionAsync(ClipItem item, PasteTargetIdentity target, bool paste,
        IntPtr selfWindow, uint selfProcessId, bool plainTextOnly, bool restoreClipboardAfterPaste,
        CancellationToken cancellationToken, long sessionGeneration, Func<bool>? isSessionCurrent,
        Action<PasteDiagnostic>? diagnostic, Func<PasteFailure>? checkWrite = null,
        PasteFailure unverifiedReason = PasteFailure.None, FloatingPasteSender? sender = null)
    {
        var selfPid = selfProcessId == 0 ? (uint)Environment.ProcessId : selfProcessId;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        void Report(PasteDiagnostic entry)
        {
            try { diagnostic?.Invoke(entry with { SessionGeneration = sessionGeneration, ElapsedMilliseconds = clock.ElapsedMilliseconds }); }
            catch { }
        }
        try
        {
            return await _pasteTransactionGate.RunAsync(() => PasteCoreAsync(
                item, target, paste, selfWindow, selfPid, plainTextOnly, restoreClipboardAfterPaste,
                cancellationToken, isSessionCurrent, Report, checkWrite, unverifiedReason, sender)).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Report(new(0, PasteStage.Session, PasteFailure.SessionCancelled, 0));
            return PasteOutcome.Cancelled;
        }
    }

    private async Task<PasteOutcome> PasteCoreAsync(
        ClipItem item,
        PasteTargetIdentity target,
        bool paste,
        IntPtr selfWindow,
        uint selfProcessId,
        bool plainTextOnly,
        bool restoreClipboardAfterPaste,
        CancellationToken cancellationToken,
        Func<bool>? isSessionCurrent,
        Action<PasteDiagnostic> diagnostic,
        Func<PasteFailure>? checkWrite,
        PasteFailure unverifiedReason, FloatingPasteSender? sender)
    {
        PasteOutcome RefuseWrite(PasteFailure reason)
        {
            var stage = reason switch
            {
                PasteFailure.ClipboardChanged => PasteStage.Clipboard,
                PasteFailure.ForegroundChanged => PasteStage.Foreground,
                PasteFailure.TargetChanged => PasteStage.Target,
                _ => PasteStage.Session,
            };
            diagnostic(new(0, stage, reason, 0));
            return PasteOutcome.Cancelled;
        }

        // A request cancelled while queued must not even overwrite the user's clipboard.
        cancellationToken.ThrowIfCancellationRequested();
        if (isSessionCurrent is not null && !isSessionCurrent()) return RefuseWrite(PasteFailure.SessionCancelled);
        if (checkWrite?.Invoke() is { } queuedRefusal && queuedRefusal != PasteFailure.None) return RefuseWrite(queuedRefusal);
        (bool Written, uint Sequence) written;
        try
        {
            if (_writeClipboard is { } fakeWrite)
                written = await fakeWrite(item, plainTextOnly, cancellationToken).ConfigureAwait(true);
            else
            {
                var result = await WriteClipboardAsync(item, plainTextOnly, cancellationToken, checkWrite).ConfigureAwait(true);
                if (result.Refusal != PasteFailure.None) return RefuseWrite(result.Refusal);
                written = (result.Written, result.Sequence);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            diagnostic(new(0, PasteStage.Copy, PasteFailure.CopyFailed, 0));
            return PasteOutcome.CopyFailed;
        }
        if (!written.Written)
        {
            diagnostic(new(0, PasteStage.Copy, PasteFailure.CopyFailed, 0));
            return PasteOutcome.CopyFailed;
        }
        diagnostic(new(0, PasteStage.Copy, PasteFailure.None, 0));

        cancellationToken.ThrowIfCancellationRequested();
        // Use the generation observed right after our own write, not a fresh sample: a foreign
        // write in the gap would otherwise become the baseline and the handoff's equality check
        // could accept it as this clip (F-046). If something already replaced it, keep the copy
        // and skip the keystroke rather than pasting unknown content.
        var clipboardSequence = written.Sequence;
        if (!paste)
        {
            diagnostic(new(0, PasteStage.Copy, PasteFailure.CopyOnlyRequested, 0));
            return PasteOutcome.CopiedOnly;
        }

        // The handoff owns sequence validation too: a foreign replacement gets Cancelled,
        // never a copy-only hint inviting Ctrl+V of somebody else's newer clipboard data.
        var outcome = await new PasteHandoff(_handoffEnvironment, FocusedPaste, sender).SendAsync(
            target, clipboardSequence, selfProcessId, selfWindow, cancellationToken,
            isSessionCurrent: isSessionCurrent, diagnostic: diagnostic, unverifiedReason: unverifiedReason).ConfigureAwait(true);

        if (outcome == PasteOutcome.Pasted && restoreClipboardAfterPaste)
        {
            _ = _restoreClipboard(item, clipboardSequence, cancellationToken);
        }

        return outcome;
    }

    internal static Task<bool> WaitForKeyReleaseAsync(Func<bool> anyOtherKeyDown, Func<int, Task> delay)
        => PasteHandoff.WaitForKeyReleaseAsync(anyOtherKeyDown, delay);

    /// <summary>
    /// Keeps the selected plain text available on the clipboard after the paste. Runs the WPF
    /// clipboard call on the STA dispatcher and leaves any newer clipboard generation untouched.
    /// </summary>
    private async Task RestoreClipboardAsync(ClipItem item, uint pasteSequence, CancellationToken cancellationToken)
    {
        if (item.Kind != ClipKind.Text || string.IsNullOrEmpty(item.Text))
        {
            return;
        }

        try
        {
            await Task.Delay(1200, cancellationToken).ConfigureAwait(false);
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.HasShutdownStarted)
            {
                return;
            }

            await dispatcher.InvokeAsync(() =>
            {
                if (cancellationToken.IsCancellationRequested
                    || !PasteClipboardPolicy.MayRestore(pasteSequence, NativeMethods.GetClipboardSequenceNumber()))
                {
                    return;
                }

                _suppress(TimeSpan.FromMilliseconds(700), item.Hash);
                Clipboard.SetText(item.Text);
            }).Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            AppLog.Write($"Restore clipboard after paste failed, type={ex.GetType().Name}");
        }
    }

}
