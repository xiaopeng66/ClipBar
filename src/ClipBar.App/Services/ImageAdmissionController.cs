using System.Buffers.Binary;
using System.IO;
using System.Windows.Media.Imaging;

namespace ClipBar.App.Services;

internal enum ImageSurface { Main, Compact, Preview }
// Framing is part of the work key. CroppedThumbnail is the existing centered Compact crop.
internal enum ImageUse { Thumbnail, Detail, CroppedThumbnail, TopLeftCroppedThumbnail }
internal enum ImageAdmissionState { Queued, Decoding, Ready, NoImage, Canceled, Rejected }

/// <summary>Opaque content/path identities come from the caller, never from UI-thread file I/O.</summary>
internal readonly record struct ImageRequestKey(
    string RecordId, string ContentVersion, string PathIdentity,
    ImageUse Use, int PixelWidth, int PixelHeight);

/// <summary>
/// The decoder must account for every simultaneously live target-sized buffer. Pixel dimensions
/// may be conservative output bounds; unknown source dimensions must be read with bounded
/// background metadata work before allocating the fitted output inside those admitted bounds.
/// Native codec workspace and WPF textures are not claimed to fit in this image-data estimate.
/// SourcePath is separate from opaque PathIdentity; only the terminal worker may open it.
/// </summary>
internal readonly record struct ImageDecodeRequest(ImageRequestKey Key, int LiveBufferCopies = 2, string? SourcePath = null)
{
    internal long TargetBytes => checked((long)Key.PixelWidth * Key.PixelHeight * 4);
    internal long ReservationBytes => checked(TargetBytes * LiveBufferCopies);
}

internal static class ImageAdmissionLimits
{
    internal const long DataBytes = 64L * 1024 * 1024;
    internal const int RunningDecodes = 2;
    internal const int QueuedUniqueKeys = 128;
    internal const int ThumbnailSubscriptionsPerSurface = 128;
    // Includes the displayed lease and its replacement during a DPI transition.
    internal const int CompactThumbnailSubscriptions = 24;
    internal const int DetailSubscriptionsPerSurface = 1;
}

/// <summary>Image-data reservations/residents only, not codec workspace or process memory.</summary>
internal readonly record struct ImageAdmissionUsage(
    long UsedBytes, long PeakUsedBytes, int RunningDecodes, int PeakRunningDecodes,
    int QueuedUniqueKeys, int PeakQueuedUniqueKeys, int TotalSubscriptions,
    int CompactThumbnailSubscriptions, int PeakCompactThumbnailSubscriptions,
    long CompactThumbnailRequests, long CompactThumbnailRejections);

/// <summary>
/// One application-wide image-data admission gate. Only entered decoders get background tasks;
/// queued keys and subscribers are bounded separately. There is no idle bitmap cache yet: the
/// last lease relinquishes the unique resident instance immediately. This controller is not
/// loader wiring or an assertion about native codec workspace / total process memory.
/// </summary>
internal sealed class ImageAdmissionController(Func<ImageDecodeRequest, Task<BitmapSource?>> decode,
    Func<ImageDecodeRequest, Task<BitmapSource?>>? decodeCroppedThumbnail = null)
{
    internal static ImageAdmissionController Shared { get; } = new(DecodeStoredPngAsync);

    private readonly object _sync = new();
    private readonly Func<ImageDecodeRequest, Task<BitmapSource?>> _decode = decode
        ?? throw new ArgumentNullException(nameof(decode));
    private readonly Func<ImageDecodeRequest, Task<BitmapSource?>>? _decodeCroppedThumbnail = decodeCroppedThumbnail;
    private readonly Dictionary<ImageRequestKey, Work> _work = new();
    private readonly LinkedList<Work> _queue = new();
    private readonly Dictionary<BitmapSource, Resident> _residents = new(ReferenceEqualityComparer.Instance);
    private readonly int[,] _subscribers = new int[3, 2];
    private long _usedBytes;
    private long _peakUsedBytes;
    private int _running;
    private int _peakRunning;
    private int _peakQueued;
    private int _peakCompact;
    // Bounded, content-free admission diagnostics: rejected retry loops must be measurable even
    // when no decoder ever starts and live image-data counters therefore remain unchanged.
    private long _compactThumbnailRequests;
    private long _compactThumbnailRejections;
    // One shared generation, not one waiter/event registration per rejected key. A caller may
    // await the captured generation once, with its own row-lifetime cancellation token.
    private TaskCompletionSource _capacityChanged = NewCapacitySignal();
    private readonly TaskCompletionSource[,] _surfaceCapacityChanged = NewSurfaceSignals();

    internal ImageAdmissionUsage CaptureUsage()
    {
        lock (_sync)
        {
            var total = 0;
            foreach (var count in _subscribers) total += count;
            return new(_usedBytes, _peakUsedBytes, _running, _peakRunning, _queue.Count, _peakQueued,
                total, _subscribers[(int)ImageSurface.Compact, (int)ImageUse.Thumbnail], _peakCompact,
                _compactThumbnailRequests, _compactThumbnailRejections);
        }
    }

    private static TaskCompletionSource NewCapacitySignal()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource[,] NewSurfaceSignals()
    {
        var signals = new TaskCompletionSource[3, 2];
        for (var surface = 0; surface < 3; surface++)
            for (var use = 0; use < 2; use++) signals[surface, use] = NewCapacitySignal();
        return signals;
    }

    private void SignalCapacityChange()
    {
        if (_queue.Count >= ImageAdmissionLimits.QueuedUniqueKeys) return;
        var previous = _capacityChanged;
        _capacityChanged = NewCapacitySignal();
        previous.TrySetResult();
    }

    private void SignalSurfaceCapacityChange(ImageSurface surface, ImageUse use)
    {
        var previous = _surfaceCapacityChanged[(int)surface, (int)use];
        _surfaceCapacityChanged[(int)surface, (int)use] = NewCapacitySignal();
        previous.TrySetResult();
    }

    private void TrackPeaks()
    {
        _peakUsedBytes = Math.Max(_peakUsedBytes, _usedBytes);
        _peakRunning = Math.Max(_peakRunning, _running);
        _peakQueued = Math.Max(_peakQueued, _queue.Count);
        _peakCompact = Math.Max(_peakCompact, _subscribers[(int)ImageSurface.Compact, (int)ImageUse.Thumbnail]);
    }

    internal ImageAdmissionSubscription Subscribe(
        ImageDecodeRequest request, ImageSurface surface, CancellationToken cancellationToken = default)
    {
        var use = request.Key.Use;
        if (use is not (ImageUse.Thumbnail or ImageUse.Detail)
            && !(surface == ImageSurface.Main && use == ImageUse.TopLeftCroppedThumbnail))
            throw new ArgumentOutOfRangeException(nameof(request), "Expected a contain request or a top-left Main thumbnail.");
        return SubscribeCore(request, surface, cancellationToken);
    }

    internal ImageAdmissionSubscription SubscribeCroppedThumbnail(
        ImageDecodeRequest request, CancellationToken cancellationToken = default)
    {
        if (request.Key.Use != ImageUse.CroppedThumbnail)
            throw new ArgumentOutOfRangeException(nameof(request), "Expected a cropped thumbnail request.");
        return SubscribeCore(request, ImageSurface.Compact, cancellationToken);
    }

    private static bool IsCrop(ImageUse use) => use is ImageUse.CroppedThumbnail or ImageUse.TopLeftCroppedThumbnail;

    private static ImageUse QuotaUse(ImageUse use) => IsCrop(use) ? ImageUse.Thumbnail : use;

    private ImageAdmissionSubscription SubscribeCore(ImageDecodeRequest request, ImageSurface surface,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Key.RecordId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Key.ContentVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Key.PathIdentity);
        if (!Enum.IsDefined(surface) || request.Key.PixelWidth <= 0 || request.Key.PixelHeight <= 0 || request.LiveBufferCopies <= 0)
            throw new ArgumentOutOfRangeException(nameof(request), "A valid surface and positive decode plan are required.");
        var reservation = request.ReservationBytes;
        var quotaUse = QuotaUse(request.Key.Use);
        var subscription = new ImageAdmissionSubscription(this, request, surface);
        lock (_sync)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                subscription.CancelCompletion();
                return subscription;
            }
            var compactThumbnail = surface == ImageSurface.Compact && quotaUse == ImageUse.Thumbnail;
            if (compactThumbnail) _compactThumbnailRequests++;
            var limit = quotaUse == ImageUse.Detail ? ImageAdmissionLimits.DetailSubscriptionsPerSurface
                : surface == ImageSurface.Compact ? ImageAdmissionLimits.CompactThumbnailSubscriptions
                : ImageAdmissionLimits.ThumbnailSubscriptionsPerSurface;
            if (reservation > ImageAdmissionLimits.DataBytes)
            {
                if (compactThumbnail) _compactThumbnailRejections++;
                subscription.Reject(); // A permanent oversize request cannot be fixed by a release.
                return subscription;
            }
            if (_subscribers[(int)surface, (int)quotaUse] >= limit)
            {
                if (compactThumbnail) _compactThumbnailRejections++;
                subscription.Reject(_surfaceCapacityChanged[(int)surface, (int)quotaUse].Task);
                return subscription;
            }
            if (!_work.TryGetValue(request.Key, out var work))
            {
                var canStart = _running < ImageAdmissionLimits.RunningDecodes
                    && reservation <= ImageAdmissionLimits.DataBytes - _usedBytes;
                if (!canStart && _queue.Count >= ImageAdmissionLimits.QueuedUniqueKeys)
                {
                    if (compactThumbnail) _compactThumbnailRejections++;
                    subscription.Reject(_capacityChanged.Task);
                    return subscription;
                }
                work = new Work(request);
                _work.Add(request.Key, work);
                work.QueueNode = _queue.AddLast(work);
            }
            subscription.Attached = true;
            subscription.WhenSettled = work.Settled.Task;
            work.Subscribers.Add(subscription);
            _subscribers[(int)surface, (int)quotaUse]++;
            if (work.Resident is { } resident) PublishLease(subscription, resident);
            else if (work.Running) subscription.SetState(ImageAdmissionState.Decoding);
            // Register under the same lock; an already-canceled token invokes Cancel reentrantly.
            // Unregister never waits on a callback while holding this lock.
            if (cancellationToken.CanBeCanceled)
            {
                var registration = cancellationToken.Register(subscription.Dispose);
                if (subscription.Attached) subscription.CancellationRegistration = registration;
                else registration.Unregister();
            }
            Schedule();
            TrackPeaks();
        }
        return subscription;
    }

    private void Schedule()
    {
        for (var node = _queue.First; node is not null && _running < ImageAdmissionLimits.RunningDecodes;)
        {
            var next = node.Next;
            var work = node.Value;
            var reservation = work.Request.ReservationBytes;
            if (reservation <= ImageAdmissionLimits.DataBytes - _usedBytes)
            {
                _queue.Remove(node);
                work.QueueNode = null;
                work.Running = true;
                _running++;
                _usedBytes += reservation;
                TrackPeaks();
                foreach (var subscription in work.Subscribers) subscription.SetState(ImageAdmissionState.Decoding);
                _ = DecodeAsync(work);
            }
            node = next;
        }
    }

    private async Task DecodeAsync(Work work)
    {
        BitmapSource? bitmap = null;
        Exception? failure = null;
        long actualBytes = 0;
        try
        {
            // No cancellation token on this await: an entered native decoder owns its slot and
            // reservation until the real callback finishes, even after its last consumer exits.
            bitmap = await Task.Run(() => DecodeRequestAsync(work.Request)).ConfigureAwait(false);
            if (bitmap is not null)
            {
                if (!bitmap.IsFrozen) throw new InvalidOperationException("The background decoder must return a frozen bitmap.");
                if (bitmap.PixelWidth > work.Request.Key.PixelWidth || bitmap.PixelHeight > work.Request.Key.PixelHeight)
                    throw new InvalidOperationException("The decoder exceeded an admitted pixel axis.");
                actualBytes = ImageBitmapLease.Bytes(bitmap);
                if (actualBytes > work.Request.ReservationBytes)
                    throw new InvalidOperationException("The decoder returned more image data than its admitted plan.");
            }
        }
        catch (Exception exception) { failure = exception; bitmap = null; }

        lock (_sync)
        {
            work.Running = false;
            _running--;
            _usedBytes -= work.Request.ReservationBytes;
            if (bitmap is not null && work.Subscribers.Count > 0)
            {
                if (!_residents.TryGetValue(bitmap, out var resident))
                {
                    resident = new Resident(bitmap, actualBytes);
                    _residents.Add(bitmap, resident);
                    _usedBytes += actualBytes;
                }
                work.Resident = resident;
                foreach (var subscription in work.Subscribers) PublishLease(subscription, resident);
            }
            else
            {
                foreach (var subscription in work.Subscribers.ToArray())
                {
                    Detach(subscription, work);
                    subscription.CompleteWithoutImage(failure);
                }
                _work.Remove(work.Request.Key);
            }
            // Reservation -> unique active-instance handoff and wakeup share this lock: there
            // is no moment when a waiting job can spend bytes still owned by the published image.
            TrackPeaks();
            Schedule();
            SignalCapacityChange();
            work.Settled.TrySetResult();
        }
    }

    private Task<BitmapSource?> DecodeRequestAsync(ImageDecodeRequest request)
    {
        // Framing is selected on the admitted worker, not stored in every queued job.
        if (!IsCrop(request.Key.Use)) return _decode(request);
        return _decodeCroppedThumbnail is { } decode ? decode(request) : CroppedThumbnailDecoder.Decode(request);
    }

    internal static Task<BitmapSource?> DecodeStoredPngAsync(ImageDecodeRequest request)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(request.SourcePath)) return Task.FromResult<BitmapSource?>(null);
            // ImageStore publishes PNGs. Read only the fixed signature/IHDR prefix for dimensions,
            // on an admitted worker, then decode from the SAME open file. No URI cache or UI I/O.
            using var stream = new FileStream(request.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            Span<byte> header = stackalloc byte[24];
            stream.ReadExactly(header);
            ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
            if (!header[..8].SequenceEqual(signature)
                || BinaryPrimitives.ReadInt32BigEndian(header[8..12]) != 13
                || !header[12..16].SequenceEqual("IHDR"u8))
                throw new InvalidDataException("The stored image has no valid PNG signature/IHDR prefix.");
            var width = BinaryPrimitives.ReadInt32BigEndian(header[16..20]);
            var height = BinaryPrimitives.ReadInt32BigEndian(header[20..24]);
            if (width <= 0 || height <= 0) throw new InvalidDataException("The stored PNG has invalid dimensions.");
            stream.Position = 0;

            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            // StreamSource has no URI cache key; IgnoreImageCache would remove a null URI key.
            if (width > request.Key.PixelWidth || height > request.Key.PixelHeight)
            {
                // Set only the limiting dimension so WPF preserves aspect ratio. A small source
                // receives no DecodePixel setting: WPF otherwise scales it UP to the target.
                if ((long)request.Key.PixelWidth * height <= (long)request.Key.PixelHeight * width)
                    image.DecodePixelWidth = request.Key.PixelWidth;
                else image.DecodePixelHeight = request.Key.PixelHeight;
            }
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return Task.FromResult<BitmapSource?>(image);
        }
        catch (Exception exception)
        {
            // The gate already records decode failures on Completion. Keep the real failure
            // observable while the row still supplies the missing/corrupt/locked-image fallback.
            return Task.FromException<BitmapSource?>(exception);
        }
    }

    // Both badges use the same original-frame crop path. Contain never enters it.
    private static class CroppedThumbnailDecoder
    {
        internal static Task<BitmapSource?> Decode(ImageDecodeRequest request)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(request.SourcePath)) return Task.FromResult<BitmapSource?>(null);
                // Read dimensions from the original PNG, not a fitted bitmap or saved row metadata.
                using var stream = new FileStream(request.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                Span<byte> header = stackalloc byte[24];
                stream.ReadExactly(header);
                ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
                if (!header[..8].SequenceEqual(signature)
                    || BinaryPrimitives.ReadInt32BigEndian(header[8..12]) != 13
                    || !header[12..16].SequenceEqual("IHDR"u8))
                    throw new InvalidDataException("The stored image has no valid PNG signature/IHDR prefix.");
                var width = BinaryPrimitives.ReadInt32BigEndian(header[16..20]);
                var height = BinaryPrimitives.ReadInt32BigEndian(header[20..24]);
                if (width <= 0 || height <= 0) throw new InvalidDataException("The stored PNG has invalid dimensions.");
                stream.Position = 0;

                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                var key = request.Key;
                if (width > key.PixelWidth || height > key.PixelHeight)
                {
                    var crop = Crop(width, height, key);
                    // WIC applies this rectangle to the original frame before scaling.
                    image.SourceRect = crop;
                    if (crop.Width >= key.PixelWidth && crop.Height >= key.PixelHeight)
                    {
                        // Both rounded source axes can fill the target without enlarging texels.
                        image.DecodePixelWidth = key.PixelWidth;
                        image.DecodePixelHeight = key.PixelHeight;
                    }
                }
                image.StreamSource = stream;
                image.EndInit();
                image.Freeze();
                return Task.FromResult<BitmapSource?>(image);
            }
            catch (Exception exception)
            {
                return Task.FromException<BitmapSource?>(exception);
            }
        }

        private static System.Windows.Int32Rect Crop(int width, int height, ImageRequestKey key)
        {
            // Compare aspect ratios and round the shortened axis in original source pixels.
            var cropWidth = width;
            var cropHeight = height;
            if ((long)width * key.PixelHeight > (long)height * key.PixelWidth)
                cropWidth = RoundedAxis(height, key.PixelWidth, key.PixelHeight);
            else
                cropHeight = RoundedAxis(width, key.PixelHeight, key.PixelWidth);
            var centered = key.Use == ImageUse.CroppedThumbnail;
            return new System.Windows.Int32Rect(centered ? (width - cropWidth) / 2 : 0,
                centered ? (height - cropHeight) / 2 : 0, cropWidth, cropHeight);
        }

        private static int RoundedAxis(int keptAxis, int targetCroppedAxis, int targetKeptAxis)
            => Math.Max(1, (int)(((long)keptAxis * targetCroppedAxis + targetKeptAxis / 2) / targetKeptAxis));
    }

    private void PublishLease(ImageAdmissionSubscription subscription, Resident resident)
    {
        resident.Leases++;
        var lease = new ImageBitmapLease(resident.Bitmap, resident.Bytes,
            () => ReleaseLease(subscription, resident));
        subscription.Lease = lease;
        subscription.Publish(lease);
    }

    private void Detach(ImageAdmissionSubscription subscription, Work work)
    {
        subscription.Attached = false;
        subscription.CancellationRegistration.Unregister();
        var quotaUse = QuotaUse(subscription.Request.Key.Use);
        _subscribers[(int)subscription.Surface, (int)quotaUse]--;
        work.Subscribers.Remove(subscription);
        SignalSurfaceCapacityChange(subscription.Surface, quotaUse);
    }

    internal void Cancel(ImageAdmissionSubscription subscription)
    {
        lock (_sync)
        {
            if (!subscription.Attached) return;
            var work = _work[subscription.Request.Key];
            Detach(subscription, work);
            subscription.CancelCompletion();
            RemoveUnowned(work);
            // Clear the unowned job's reference, then the lease, before returning its bytes.
            subscription.Lease?.Dispose();
            subscription.Lease = null;
            Schedule();
            SignalCapacityChange();
        }
    }

    private void ReleaseLease(ImageAdmissionSubscription subscription, Resident resident)
    {
        lock (_sync)
        {
            if (subscription.Attached && _work.TryGetValue(subscription.Request.Key, out var work))
            {
                Detach(subscription, work);
                subscription.Lease = null;
                RemoveUnowned(work);
            }
            if (--resident.Leases == 0)
            {
                _residents.Remove(resident.Bitmap);
                _usedBytes -= resident.Bytes;
            }
            Schedule();
            SignalCapacityChange();
        }
    }

    private void RemoveUnowned(Work work)
    {
        if (work.Subscribers.Count != 0 || work.Running) return;
        if (work.QueueNode is { } node) _queue.Remove(node);
        work.QueueNode = null;
        work.Resident = null;
        _work.Remove(work.Request.Key);
        work.Settled.TrySetResult();
    }

    private sealed class Work(ImageDecodeRequest request)
    {
        internal ImageDecodeRequest Request { get; } = request;
        internal HashSet<ImageAdmissionSubscription> Subscribers { get; } = new();
        internal TaskCompletionSource Settled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal LinkedListNode<Work>? QueueNode { get; set; }
        internal bool Running { get; set; }
        internal Resident? Resident { get; set; }
    }

    private sealed class Resident(BitmapSource bitmap, long bytes)
    {
        internal BitmapSource Bitmap { get; } = bitmap;
        internal long Bytes { get; } = bytes;
        internal int Leases { get; set; }
    }
}

internal sealed class ImageAdmissionSubscription : IDisposable
{
    private readonly ImageAdmissionController _owner;
    private readonly TaskCompletionSource<ImageBitmapLease?> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _state = (int)ImageAdmissionState.Queued;
    internal ImageDecodeRequest Request { get; }
    internal ImageSurface Surface { get; }
    internal ImageAdmissionState State => (ImageAdmissionState)Volatile.Read(ref _state);
    internal Task<ImageBitmapLease?> Completion => _completion.Task;
    internal Task WhenSettled { get; set; } = Task.CompletedTask;
    /// <summary>
    /// For a temporary rejection only: one capacity-generation signal, captured atomically
    /// with rejection. Consumers may retry once after this completes, never in a dispatch loop.
    /// This is an opportunity to revalidate/retry, not a reservation or a promise of admission.
    /// </summary>
    internal Task? RetryWhenCapacityAvailable { get; private set; }
    internal bool Attached { get; set; }
    internal ImageBitmapLease? Lease { get; set; }
    internal CancellationTokenRegistration CancellationRegistration { get; set; }

    internal ImageAdmissionSubscription(ImageAdmissionController owner, ImageDecodeRequest request, ImageSurface surface)
    {
        _owner = owner;
        Request = request;
        Surface = surface;
    }
    internal void SetState(ImageAdmissionState state) => Volatile.Write(ref _state, (int)state);
    internal void Publish(ImageBitmapLease lease)
    {
        SetState(ImageAdmissionState.Ready);
        _completion.TrySetResult(lease);
    }
    internal void Reject(Task? retryWhenCapacityAvailable = null)
    {
        RetryWhenCapacityAvailable = retryWhenCapacityAvailable;
        SetState(ImageAdmissionState.Rejected);
        _completion.TrySetResult(null);
    }
    internal void CompleteWithoutImage(Exception? failure)
    {
        SetState(ImageAdmissionState.NoImage);
        if (failure is null) _completion.TrySetResult(null);
        else _completion.TrySetException(failure);
    }
    internal void CancelCompletion()
    {
        SetState(ImageAdmissionState.Canceled);
        _completion.TrySetCanceled();
    }
    public void Dispose() => _owner.Cancel(this);
}

internal sealed class ImageBitmapLease : IDisposable
{
    private BitmapSource? _bitmap;
    private Action? _release;
    internal ImageBitmapLease(BitmapSource bitmap, long bytes, Action release)
    {
        _bitmap = bitmap;
        ByteCount = bytes;
        _release = release;
    }
    internal static long Bytes(BitmapSource bitmap)
        => checked(((long)bitmap.PixelWidth * bitmap.Format.BitsPerPixel + 31) / 32 * 4 * bitmap.PixelHeight);
    internal BitmapSource Bitmap => Volatile.Read(ref _bitmap) ?? throw new ObjectDisposedException(nameof(ImageBitmapLease));
    internal long ByteCount { get; }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _bitmap, null) is not null)
            Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
