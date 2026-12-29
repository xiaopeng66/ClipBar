using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ClipBar.App.Localization;
using ClipBar.App.Services;
using ClipBar.App.ViewModels;
using ClipBar.Core.Models;

namespace ClipBar.App.Controls;

/// <summary>Shared, saved-content-only reading surface; never executes clipboard HTML.</summary>
public partial class HistoryHoverPreviewContent : UserControl, IDisposable
{
    private const int InlineTextLimit = 16 * 1024;
    private const int InlineLineLimit = 512;
    private const int SegmentLimit = 256; // Bounds the cost of virtual rows, not the overflow decision.
    private const int DecodeBufferCopies = 4;
    // Match v33's largest working area without reserving the whole shared budget or capping either axis at 1600.
    private const int MaxDecodePixels = 1600 * 1600;
    private readonly ClipItemViewModel _item;
    private readonly ImageAdmissionController _images;
    private CancellationTokenSource? _textCts;
    private ImageAdmissionSubscription? _imageRequest;
    private bool _disposed;

    internal bool ReserveReadingViewport { get; }
    internal Func<bool>? ValidatePublication { private get; set; }
    internal event EventHandler? ContentChanged;

    public HistoryHoverPreviewContent(ClipItem item) : this(item, ImageAdmissionController.Shared) { }

    internal HistoryHoverPreviewContent(ClipItem item, ImageAdmissionController images)
    {
        InitializeComponent();
        ApplyHighContrast();
        SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
        _images = images;
        _item = new ClipItemViewModel(item);
        var saved = _item.Model;
        var isImage = saved.Kind == ClipKind.Image;
        ReserveReadingViewport = !isImage && NeedsLargeText(saved);
        FullImage.Visibility = isImage ? Visibility.Visible : Visibility.Collapsed;
        PreviewTitle.Visibility = FullImage.Visibility;
        if (isImage || ReserveReadingViewport) ContentScroll.Visibility = Visibility.Collapsed;
        TruncationNotice.Text = _item.TruncationDescription;
        TruncationNotice.Visibility = saved.IsTruncated ? Visibility.Visible : Visibility.Collapsed;
        if (isImage) SetStatus(_item.HasThumbnail ? "Preview.Loading" : "Preview.ImageUnavailable");
        else if (ReserveReadingViewport)
        {
            // Off-thread segmentation bounds the layout cost, not the decision to show a bar.
            LargeText.Visibility = Visibility.Visible;
            SetStatus("Preview.Loading");
            _textCts = new CancellationTokenSource();
            _ = PrepareLargeTextAsync(saved, _textCts.Token);
        }
        else FullText.Text = SavedText(saved, CancellationToken.None);
        DataContext = _item;
    }

    private void OnSystemParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SystemParameters.HighContrast) || _disposed) return;
        if (Dispatcher.CheckAccess()) ApplyHighContrast();
        else if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_disposed) ApplyHighContrast();
        }));
    }

    private void ApplyHighContrast()
    {
        // High contrast uses the system's paired colors and does not depend on a soft shadow.
        PreviewShadow.Visibility = SystemParameters.HighContrast ? Visibility.Collapsed : Visibility.Visible;
    }

    internal bool HasInlineBody => !ReserveReadingViewport && _item.Model.Kind != ClipKind.Image;

    internal bool HasReadingSpace => PreviewBody.ActualHeight >= FontSize;

    internal bool InlineBarVisible => ContentScroll.ComputedVerticalScrollBarVisibility == Visibility.Visible;

    internal void SetInlineOverflow(bool overflow)
    {
        // Hidden still measures the complete extent but leaves both side slots collapsed.
        ContentScroll.VerticalScrollBarVisibility = overflow ? ScrollBarVisibility.Visible : ScrollBarVisibility.Hidden;
    }

    // Read directly from the laid-out presenter; ScrollViewer's public extent/viewport
    // properties are synchronized later by its LayoutUpdated handler.
    internal double? InlineHeightDeficit => ContentScroll.Template?.FindName("PART_ScrollContentPresenter", ContentScroll)
        is System.Windows.Controls.Primitives.IScrollInfo body && body.ViewportWidth > 0 && body.ViewportHeight > 0
            ? body.ExtentHeight - body.ViewportHeight : null;

    internal double MeasureDetachedInlineWidth(FrameworkElement frame, Size limit, double scale)
    {
        // Include the scrollbar slots in the preferred width if the spacious trial
        // already overflows. They must not take width away from truly long text later.
        ContentScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        frame.Measure(limit);
        var textDpi = VisualTreeHelper.GetDpi(FullText);
        if (textDpi.DpiScaleX != scale || textDpi.DpiScaleY != scale)
        {
            // New detached template visuals can cache rounded sizes at system DPI.
            VisualTreeHelper.SetRootDpi(frame, new DpiScale(scale, scale));
            InvalidateSubtreeMeasure(frame);
            frame.Measure(limit);
        }
        var width = frame.DesiredSize.Width;
        SetInlineOverflow(false);
        return width;
    }

    internal Size MeasureNonInlineForPlacement(Size limit, double scale)
    {
        if (ReserveReadingViewport) return limit;
        Measure(limit);
        var saved = _item.Model;
        if (!_item.HasThumbnail) return DesiredSize;
        // Older records can lack dimensions. Reserve a stable body for the worker's result.
        if (saved.ImageWidth <= 0 || saved.ImageHeight <= 0) return limit;

        // Arrange only the closed, image-free surface so the real header, borders, padding
        // and current layout DPI are included. The status is in the same slot as the image.
        Arrange(new Rect(limit));
        var body = PreviewBody.RenderSize;
        var fitted = FitImage(body);
        var width = Math.Clamp(limit.Width - body.Width + fitted.Width, DesiredSize.Width, limit.Width);
        if (width < limit.Width)
        {
            // A narrower header can wrap the truncation notice and cost additional height.
            var remeasure = new Size(width, limit.Height);
            Measure(remeasure);
            Arrange(new Rect(remeasure));
            body = PreviewBody.RenderSize;
            fitted = FitImage(body);
        }
        var height = Math.Clamp(limit.Height - body.Height + fitted.Height, DesiredSize.Height, limit.Height);
        return new Size(width, height);

        Size FitImage(Size available)
        {
            var factor = Math.Min(1 / scale, Math.Min(available.Width / saved.ImageWidth, available.Height / saved.ImageHeight));
            return new Size(saved.ImageWidth * factor, saved.ImageHeight * factor);
        }
    }

    private static void InvalidateSubtreeMeasure(DependencyObject visual)
    {
        if (visual is UIElement element) element.InvalidateMeasure();
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(visual); i++)
            InvalidateSubtreeMeasure(VisualTreeHelper.GetChild(visual, i));
    }

    internal void SetPreviewViewport(Size size, double scale)
    {
        if (_disposed) return;
        Width = size.Width;
        Height = size.Height;
        var saved = _item.Model;
        if (saved.Kind != ClipKind.Image || !_item.HasThumbnail || _imageRequest is not null) return;
        Measure(size);
        Arrange(new Rect(size));
        if (_disposed || _imageRequest is not null) return;
        var body = PreviewBody.RenderSize;
        if (body.Width <= 0 || body.Height <= 0)
        {
            SetStatus("Preview.ImageUnavailable");
            return;
        }
        var width = Math.Max(1, (int)Math.Round(body.Width * scale));
        var height = Math.Max(1, (int)Math.Round(body.Height * scale));
        if (saved.ImageWidth > 0 && saved.ImageHeight > 0)
        {
            // The known aspect avoids reserving unused corners of a tall/wide body's box.
            var fit = Math.Min(1, Math.Min((double)width / saved.ImageWidth, (double)height / saved.ImageHeight));
            width = Math.Clamp((int)Math.Ceiling(saved.ImageWidth * fit), 1, width);
            height = Math.Clamp((int)Math.Ceiling(saved.ImageHeight * fit), 1, height);
        }
        var pixels = (long)width * height;
        if (pixels > MaxDecodePixels)
        {
            var fit = Math.Sqrt((double)MaxDecodePixels / pixels);
            width = Math.Clamp((int)Math.Floor(width * fit), 1, MaxDecodePixels);
            height = Math.Clamp((int)Math.Floor(height * fit), 1, MaxDecodePixels / width);
        }
        // Decode only the final physical body, not the old row thumbnail bounds. The shared
        // worker fits the real PNG within this budget, without modifying the stored image.
        var key = new ImageRequestKey(saved.Id, $"{saved.Hash}:{saved.ImageWidth}x{saved.ImageHeight}",
            saved.ImagePath!, ImageUse.Detail, width, height);
        _imageRequest = _images.Subscribe(new ImageDecodeRequest(key, DecodeBufferCopies, saved.ImagePath), ImageSurface.Preview);
        _ = PublishImageAsync(_imageRequest);
    }

    private static bool NeedsLargeText(ClipItem item)
    {
        if (item.Kind != ClipKind.Files || item.FilePaths.Count == 0)
        {
            var text = item.Text.AsSpan();
            if (text.Length > InlineTextLimit) return true;
            var lines = 0;
            while (text.IndexOfAny('\r', '\n') is var newline && newline >= 0)
            {
                if (++lines >= InlineLineLimit) return true;
                var breakLength = text[newline] == '\r' && newline + 1 < text.Length && text[newline + 1] == '\n' ? 2 : 1;
                text = text[(newline + breakLength)..];
            }
            return false;
        }
        if (item.FilePaths.Count > InlineLineLimit) return true;
        long length = 0;
        foreach (var path in item.FilePaths)
        {
            length += (path?.Length ?? 0) + 1L;
            if (length > InlineTextLimit) return true;
        }
        return false;
    }

    private static string SavedText(ClipItem item, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (item.Kind != ClipKind.Files || item.FilePaths.Count == 0) return item.Text ?? string.Empty;
        var body = new StringBuilder();
        foreach (var path in item.FilePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(path)) continue;
            if (body.Length > 0) body.Append('\n');
            body.Append(path);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return body.ToString();
    }

    internal sealed record TextSegment(string Text, string LineBreak);

    private static IReadOnlyList<TextSegment> SegmentText(string text, CancellationToken cancellationToken)
    {
        var segments = new List<TextSegment>();
        var start = 0;
        while (start < text.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var newline = text.AsSpan(start).IndexOfAny('\r', '\n');
            var end = newline < 0 ? text.Length : start + newline;
            // An unbroken paragraph also needs bounded measure work. These are soft visual
            // wraps; every original character and line terminator remains in the segment model.
            while (end - start > SegmentLimit)
            {
                var next = start;
                while (next - start < SegmentLimit)
                {
                    var remaining = SegmentLimit - (next - start);
                    var length = StringInfo.GetNextTextElementLength(text.AsSpan(next, Math.Min(end - next, remaining + 2)));
                    if (length > remaining)
                    {
                        if (next == start)
                        {
                            // A pathological grapheme must not create an unbounded WPF run.
                            next += remaining;
                            if (char.IsHighSurrogate(text[next - 1]) && char.IsLowSurrogate(text[next])) next--;
                        }
                        break;
                    }
                    next += length;
                }
                segments.Add(new TextSegment(text[start..next], string.Empty));
                start = next;
                cancellationToken.ThrowIfCancellationRequested();
            }
            var breakLength = end == text.Length ? 0
                : text[end] == '\r' && end + 1 < text.Length && text[end + 1] == '\n' ? 2 : 1;
            segments.Add(new TextSegment(text[start..end], text.Substring(end, breakLength)));
            start = end + breakLength;
        }
        if (text.Length == 0 || text[^1] is '\r' or '\n') segments.Add(new TextSegment(string.Empty, string.Empty));
        return segments;
    }

    private bool CanPublish() => ValidatePublication?.Invoke() != false && !_disposed;

    private async Task PrepareLargeTextAsync(ClipItem saved, CancellationToken cancellationToken)
    {
        try
        {
            var segments = await Task.Run(() => SegmentText(SavedText(saved, cancellationToken), cancellationToken),
                cancellationToken).ConfigureAwait(false);
            await Dispatcher.InvokeAsync(() =>
            {
                if (!CanPublish()) return;
                LargeText.ItemsSource = segments;
                SetStatus(null);
                ContentChanged?.Invoke(this, EventArgs.Empty);
            }, DispatcherPriority.Background, cancellationToken).Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            AppLog.Error("Hover preview text preparation", exception);
            if (_disposed || Dispatcher.HasShutdownStarted) return;
            try
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (CanPublish()) SetStatus("Preview.ContentUnavailable");
                }, DispatcherPriority.Background, cancellationToken).Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
        }
    }

    private async Task PublishImageAsync(ImageAdmissionSubscription request)
    {
        ImageBitmapLease? lease;
        try { lease = await request.Completion.ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        catch (Exception) { lease = null; }
        try
        {
            await Dispatcher.InvokeAsync(() =>
            {
                if (!ReferenceEquals(_imageRequest, request) || !CanPublish())
                {
                    request.Dispose();
                    return;
                }
                FullImage.Source = lease?.Bitmap;
                SetStatus(lease is null ? "Preview.ImageUnavailable" : null);
                ContentChanged?.Invoke(this, EventArgs.Empty);
            }, DispatcherPriority.DataBind).Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) { request.Dispose(); }
    }

    private void SetStatus(string? key)
    {
        PreviewStatus.Text = key is null ? string.Empty : L.Get(key);
        PreviewStatus.Visibility = key is null ? Visibility.Collapsed : Visibility.Visible;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ValidatePublication = null;
        SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
        _textCts?.Cancel();
        _textCts?.Dispose();
        _textCts = null;
        ContentChanged = null;
        FullImage.Source = null;
        _imageRequest?.Dispose();
        _imageRequest = null;
        FullText.Text = string.Empty;
        LargeText.ItemsSource = null;
        SetStatus(null);
        DataContext = null;
    }
}
