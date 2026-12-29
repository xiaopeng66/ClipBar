using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using ClipBar.App.Platform;
using ClipBar.Core.Clipboard;
using ClipBar.Core.Models;
using ClipBar.Core.Settings;
using System.IO;

namespace ClipBar.App.Services;

public sealed class ClipboardMonitor : IDisposable
{
    /// <summary>Longest clip text we store. A larger paste is truncated, not rejected.</summary>
    public const int MaxTextLength = 1024 * 1024;

    /// <summary>Most file paths we store for one CF_HDROP clip.</summary>
    public const int MaxFilePaths = 200;
    public const int MaxFilePathCharacters = 1_048_576;

    private readonly IClipRepository _repository;
    private readonly Func<AppSettings> _settings;
    private readonly Action<ClipItem> _onCaptured;
    private readonly Func<RetentionPolicySnapshotV1?> _retentionPolicy;
    private readonly HwndSource? _source;
    private readonly ClipboardPayloadReader.ISession _session;
    private readonly DispatcherTimer _debounce;
    /// <summary>
    /// Session-scoped capture pause from the tray menu. Deliberately not persisted: a forgotten
    /// pause would silently stop recording for weeks.
    /// </summary>
    public bool IsPaused
    {
        get;
        set
        {
            if (_disposed || field == value) return;
            field = value;
            _ignoredSequence = value ? 0 : _session.Sequence;
            CancelPending();
        }
    }

    private uint _ignoredSequence;
    private uint _readingSequence;
    private bool _notifiedWhileReading;
    private (uint Sequence, string? Source)? _pending;
    private (uint Sequence, ClipboardPayloadReader.CaptureFormats Formats)? _busyFormats;
    private CancellationTokenSource? _activeCapture;
    private bool _disposed;
    internal bool IsDisposed => _disposed;

    private static readonly TimeSpan DebounceInterval = TimeSpan.FromMilliseconds(140);

    public ClipboardMonitor(
        IClipRepository repository,
        Func<AppSettings> settings,
        Action<ClipItem> onCaptured,
        Func<RetentionPolicySnapshotV1?>? retentionPolicy = null)
        : this(repository, settings, onCaptured, retentionPolicy, null)
    {
    }

    internal ClipboardMonitor(IClipRepository repository, Func<AppSettings> settings,
        Action<ClipItem> onCaptured, Func<RetentionPolicySnapshotV1?>? retentionPolicy,
        ClipboardPayloadReader.ISession? session)
    {
        _repository = repository;
        _settings = settings;
        _onCaptured = onCaptured;
        _retentionPolicy = retentionPolicy ?? (() => null);

        _debounce = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = DebounceInterval,
        };
        _debounce.Tick += async (_, _) => await CaptureAsync().ConfigureAwait(true);
        if (session is not null)
        {
            _session = session;
            return;
        }

        var parameters = new HwndSourceParameters("ClipBar.Listener")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            ParentWindow = new IntPtr(-3),
        };
        _source = new HwndSource(parameters);
        _session = new ClipboardPayloadReader.WindowsSession(_source.Handle);
        _source.AddHook(WndProc);

        if (!NativeMethods.AddClipboardFormatListener(_source.Handle))
        {
            AppLog.Write("AddClipboardFormatListener failed: " + Marshal.GetLastWin32Error());
        }
    }

    public void Suppress(uint previousSequence, uint writtenSequence)
    {
        if (_disposed || IsPaused || writtenSequence == 0 || previousSequence == writtenSequence
            || _session.Sequence != writtenSequence) return;
        _ignoredSequence = writtenSequence;
        CancelPending();
    }

    private void CancelPending()
    {
        _debounce.Stop();
        _pending = null;
        _readingSequence = 0;
        _notifiedWhileReading = false;
        _activeCapture?.Cancel();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WmClipboardUpdate)
        {
            ObserveUpdate(static () => GetProcessName(NativeMethods.GetClipboardOwner()), GetForegroundProcessName);
        }

        return IntPtr.Zero;
    }

    private bool IsRedundant(uint sequence)
        => sequence == 0 || sequence == _ignoredSequence || sequence == _pending?.Sequence;

    internal void ObserveUpdate(Func<string?> readOwner, Func<string?> readForeground)
    {
        if (_disposed || IsPaused) return;
        var sequence = _session.Sequence;
        if (IsRedundant(sequence)) return;
        var source = sequence == _readingSequence ? null
            : ClipboardSourcePolicy.ResolveSource(readOwner(), foregroundProcessName: null) ?? readForeground();
        ObserveChange(sequence, source);
    }

    internal void ObserveChange(uint sequence, string? source)
    {
        if (_disposed || IsPaused || IsRedundant(sequence) || sequence != _session.Sequence) return;
        if (sequence == _readingSequence)
        {
            _notifiedWhileReading = true;
            return;
        }
        CancelPending();
        _pending = (sequence, source);
        _debounce.Start();
    }

    internal async Task CaptureAsync()
    {
        _debounce.Stop();
        if (_disposed || IsPaused || _pending is not { } pending) return;
        _pending = null;
        var (captureSequence, sourceProcess) = pending;
        using var capture = new CancellationTokenSource();
        _activeCapture = capture;
        _readingSequence = captureSequence;
        _notifiedWhileReading = false;
        var token = capture.Token;
        bool Current() => !token.IsCancellationRequested && !_disposed && !IsPaused && captureSequence == _session.Sequence;

        try
        {
            var settings = _settings();
            var initial = _busyFormats is { } busy && busy.Sequence == captureSequence
                ? busy.Formats : new ClipboardPayloadReader.CaptureFormats(settings.CaptureFiles, settings.CaptureHtml, settings.CaptureImages);
            _busyFormats = null;
            ClipboardPayload? data = null;
            var completed = false;
            for (var attempt = 0; attempt < 5; attempt++)
            {
                if (attempt != 0) settings = _settings();
                if (!Current()) return;
                if (ClipboardSourcePolicy.IsIgnored(sourceProcess, settings))
                {
                    _ignoredSequence = captureSequence;
                    return;
                }
                completed = ClipboardPayloadReader.TryRead(_session, settings, ref captureSequence, out data, initial);
                if (completed) break;
                if (attempt < 4) await Task.Delay(40, token).ConfigureAwait(true);
            }
            if (!Current()) return;
            if (!completed)
            {
                _busyFormats = (captureSequence, initial);
                if (_notifiedWhileReading)
                {
                    _pending = pending;
                    _debounce.Start();
                }
                return;
            }
            _ignoredSequence = captureSequence;
            if (data is null) return;

            await ImageReferenceMutationGate.Semaphore.WaitAsync(token).ConfigureAwait(true);
            try
            {
                if (!Current()) return;
                var buildSettings = _settings();
                if (ClipboardSourcePolicy.IsIgnored(sourceProcess, buildSettings)) return;
                var item = await BuildItemAsync(data, buildSettings, sourceProcess, token,
                    computeStructuredHash: _repository is not SqliteClipRepository).ConfigureAwait(true);
                if (item is null) return;
                var latest = _settings();
                if (!Current() || ClipboardSourcePolicy.IsIgnored(sourceProcess, latest)
                    || item.Kind == ClipKind.Image && !latest.CaptureImages
                    || item.Kind == ClipKind.Files && !latest.CaptureFiles
                    || item.Html is not null && !latest.CaptureHtml)
                {
                    if (item.ImagePath is not null)
                        await ImageReleaseCoordinator.For(_repository).ReleaseUnreferencedUnderGateAsync([item.ImagePath])
                            .ConfigureAwait(true);
                    return;
                }

                await CapturePersistence.PersistUnderGateAsync(_repository, item, latest.MaxItems,
                    stored => { if (!_disposed) _onCaptured(stored); },
                    ex => AppLog.Error("Cleanup after captured clip", ex), latest.UnlimitedHistory,
                    _retentionPolicy())
                    .ConfigureAwait(true);
            }
            finally
            {
                ImageReferenceMutationGate.Semaphore.Release();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppLog.Error("Capture clip", ex);
        }
        finally
        {
            if (ReferenceEquals(_activeCapture, capture))
            {
                _activeCapture = null;
                _readingSequence = 0;
                _notifiedWhileReading = false;
            }
        }
    }

    /// <summary>
    /// Applies <see cref="MaxTextLength"/>. Split out of the capture path so the cap itself is
    /// testable without a live clipboard: a 50 MB paste must come back as exactly the first
    /// <see cref="MaxTextLength"/> characters, with no exception and no second copy of the text.
    /// </summary>
    public static (string Text, bool Truncated) ApplyTextCap(string text)
    {
        if (text.Length <= MaxTextLength)
        {
            return (text, false);
        }

        var length = MaxTextLength;
        if (char.IsHighSurrogate(text[length - 1]) && char.IsLowSurrogate(text[length]))
        {
            length--;
        }

        return (text[..length], true);
    }

    /// <summary>
    /// Applies <see cref="MaxFilePaths"/>, reporting how many paths were dropped. A shell
    /// selection of 10,000 files must not turn one row into a megabyte of JSON.
    /// </summary>
    public static (List<string> Kept, int Dropped) ApplyFileCap(IReadOnlyList<string> files)
        => TakeFilePaths(files.Count, index => files[index]);

    internal static (List<string> Kept, int Dropped) TakeFilePaths(int count, Func<int, string?> pathAt)
    {
        var limit = Math.Min(count, MaxFilePaths);
        var kept = new List<string>(limit);
        var characters = 0;
        for (var index = 0; index < limit; index++)
        {
            var path = pathAt(index);
            if (string.IsNullOrEmpty(path)) break;
            var additional = path.Length + (kept.Count == 0 ? 0 : Environment.NewLine.Length);
            if (additional > MaxFilePathCharacters - characters)
                break;
            kept.Add(path);
            characters += additional;
        }

        return (kept, count - kept.Count);
    }

    internal static async Task<ClipItem?> BuildItemAsync(
        ClipboardPayload data,
        AppSettings settings,
        string? sourceProcess,
        CancellationToken cancellationToken = default,
        bool computeStructuredHash = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        if (settings.CaptureFiles && data.Files is { Count: > 0 } files)
        {
            if (data.DroppedFiles > 0)
                AppLog.Write($"剪贴板文件列表已截断：保留 {files.Count} 项，省略 {data.DroppedFiles} 项；限制为最多 {MaxFilePaths} 个路径且累计不超过 {MaxFilePathCharacters} 个字符。");

            var item = new ClipItem
            {
                Kind = ClipKind.Files,
                Truncation = data.DroppedFiles > 0 ? ClipTruncation.Files : ClipTruncation.None,
                Text = string.Join(Environment.NewLine, files),
                FilePaths = files,
                SourceApp = sourceProcess,
                CreatedAt = now,
                SizeBytes = files.Sum(path => SafeFileSize(path)),
            };
            if (computeStructuredHash) item.Hash = ClipHash.Compute(item);
            return item;
        }

        var text = data.Text;
        if (!string.IsNullOrEmpty(text))
        {
            // Same reasoning for text: an unbounded clip (a whole log file) bloats the DB and
            // the list preview. Truncate at a generous cap instead of refusing the clip.
            var (keptText, textTruncated) = ApplyTextCap(text);
            if (textTruncated)
            {
                AppLog.Write($"剪贴板文本长度至少为 {text.Length}，超过上限 {MaxTextLength}，已截断。");
                text = keptText;
            }

            var htmlFormat = settings.CaptureHtml ? data.Html : null;
            var html = HtmlFormatHelper.ExtractFragment(htmlFormat, out var htmlOriginalLength);
            var htmlTruncated = htmlOriginalLength > MaxTextLength;
            if (htmlTruncated)
                AppLog.Write($"剪贴板 HTML 长度 {htmlOriginalLength} 超过上限 {MaxTextLength}，已截断。");

            var item = new ClipItem
            {
                Kind = ClipKind.Text,
                Text = text,
                Html = html,
                Truncation = (textTruncated ? ClipTruncation.Text : ClipTruncation.None)
                    | (htmlTruncated ? ClipTruncation.Html : ClipTruncation.None),
                SourceApp = sourceProcess,
                CreatedAt = now,
                SizeBytes = System.Text.Encoding.UTF8.GetByteCount(text),
            };
            if (computeStructuredHash) item.Hash = ClipHash.Compute(item);
            return item;
        }

        if (settings.CaptureImages && data.Image is { } bitmap)
        {
            var saved = await ImageStore.SavePngAsync(bitmap, AppPaths.ImagesDirectory, cancellationToken).ConfigureAwait(true);
            return new ClipItem
            {
                Kind = ClipKind.Image,
                Text = $"图片 {saved.Width}×{saved.Height}",
                ImagePath = saved.Path,
                ImageWidth = saved.Width,
                ImageHeight = saved.Height,
                SizeBytes = saved.SizeBytes,
                Hash = saved.Hash,
                SourceApp = sourceProcess,
                CreatedAt = now,
            };
        }

        return null;
    }

    private static bool IsNetworkPath(string? path)
        => ClipboardPathPolicy.IsNetworkPath(path);

    /// <summary>
    /// Size of one path in a file-list clip, or 0 when its locality or size cannot be established.
    /// The caller sums this over the selection, so failures must not escape and discard the whole
    /// file-list clip. A fixed local volume and every existing path component are validated before
    /// the target is passed to <see cref="File.Exists"/> or <see cref="FileInfo.Length"/>.
    /// Public so the rule is testable without a live clipboard.
    /// </summary>
    public static long SafeFileSize(string path)
        => SafeFileSize(
            path,
            ClipboardPathPolicy.IsKnownLocalPath,
            File.Exists,
            static candidate => new FileInfo(candidate).Length);

    internal static long SafeFileSize(
        string path,
        Func<string, bool> isKnownLocal,
        Func<string, bool> fileExists,
        Func<string, long> getLength)
    {
        try
        {
            if (!isKnownLocal(path))
            {
                return 0;
            }

            return fileExists(path) ? getLength(path) : 0;
        }
        catch (IOException)
        {
            return 0;
        }
        catch (UnauthorizedAccessException)
        {
            return 0;
        }
        catch (ArgumentException)
        {
            return 0;
        }
    }

    private static string? GetForegroundProcessName()
        => GetProcessName(NativeMethods.GetForegroundWindow());

    private static string? GetProcessName(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0)
            {
                return null;
            }

            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName;
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelPending();
        if (_source is null) return;
        NativeMethods.RemoveClipboardFormatListener(_source.Handle);
        _source.Dispose();
    }
}
