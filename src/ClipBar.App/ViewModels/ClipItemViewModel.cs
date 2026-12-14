using System.Globalization;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ClipBar.Core.Models;
using ClipBar.App.Localization;
using ClipBar.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using Wpf.Ui.Controls;

namespace ClipBar.App.ViewModels;

public sealed class ClipItemViewModel : ObservableObject
{
    // Only the existing injected-loader compatibility path uses this gate. Default consumers
    // (both public construction and prepared production rows) always use Shared admission.
    private static readonly SemaphoreSlim ThumbnailLoadGate = new(2, 2);
    private readonly Dispatcher _dispatcher;
    private readonly Func<ClipItem, BitmapImage?>? _thumbnailLoader;
    private readonly ImageSurface _imageSurface;
    private readonly Func<(int Width, int Height)>? _thumbnailPixelPlan;
    private ImageAdmissionSubscription? _thumbnailSubscription;
    private ImageAdmissionSubscription? _retainedThumbnailSubscription;
    private (int Width, int Height)? _visiblePixelPlan;
    private (int Width, int Height) _thumbnailDesiredPixels;
    private (int Width, int Height) _pendingThumbnailPixels;
    private (double Width, double Height, DpiScale Dpi)? _visibleImageRequest;
    private bool _thumbnailSuspended;
    private ClipItem _model;
    private string _title = string.Empty;
    private string _subtitle = string.Empty;
    private bool _isTruncated;
    private string _truncationDescription = string.Empty;
    private string _accessibleName = string.Empty;
    private string _groupLabel = string.Empty;
    private SymbolRegular _iconSymbol;
    private bool _isPinned;
    private string? _collectionId;
    private string _collectionName = string.Empty;
    private string _collectionBadge = string.Empty;
    private string _collectionTooltip = string.Empty;
    private string _protectionDescription = string.Empty;
    private long _updatedAt;
    private bool _hasThumbnail;
    private BitmapImage? _thumbnail;
    private bool _thumbnailLoaded;
    private int _thumbnailVersion;
    private CancellationTokenSource? _thumbnailCts;

    /// <summary>
    /// The image path whose decode already failed. Panel shows re-apply the model on every row
    /// (refresh diff → Update → ApplyModel), and File.Exists stays true for a corrupt file —
    /// without this memory the fallback was reset and the row flipped back to a blank preview
    /// on the next show (probe-measured, G-04).
    /// </summary>
    private string? _decodeFailedPath;
    private string _imagePreviewMode = "Large";
    private bool _showPreview;
    private bool _showTextRow;
    private bool _showIconImage;
    private bool _showIconSymbol;

    public ClipItemViewModel(ClipItem model)
        : this(Prepare(CopyModel(model), new DisplayContext(DateTimeOffset.Now, TimeZoneInfo.Local),
            MainViewModel.SourceDisplayName(model), null), null, "Large")
    {
    }

    internal ClipItemViewModel(ClipItem model, Func<ClipItem, BitmapImage?> thumbnailLoader)
        : this(Prepare(CopyModel(model), new DisplayContext(DateTimeOffset.Now, TimeZoneInfo.Local),
            MainViewModel.SourceDisplayName(model), null), thumbnailLoader, "Large")
    {
    }

    internal ClipItemViewModel(ClipItem model, ImageSurface surface, Func<(int Width, int Height)> pixelPlan)
        : this(Prepare(CopyModel(model), new DisplayContext(DateTimeOffset.Now, TimeZoneInfo.Local),
            MainViewModel.SourceDisplayName(model), null), null, "Large", surface, pixelPlan)
    {
    }

    internal ClipItemViewModel(PreparedItem item, string imagePreviewMode)
        : this(item, null, imagePreviewMode)
    {
    }

    private ClipItemViewModel(PreparedItem item, Func<ClipItem, BitmapImage?>? thumbnailLoader, string imagePreviewMode,
        ImageSurface surface = ImageSurface.Main, Func<(int Width, int Height)>? pixelPlan = null)
    {
        _model = item.Model;
        _thumbnailLoader = thumbnailLoader;
        _imageSurface = surface;
        _thumbnailPixelPlan = pixelPlan;
        _dispatcher = Dispatcher.CurrentDispatcher;
        _imagePreviewMode = imagePreviewMode;
        _thumbnailDesiredPixels = DefaultThumbnailPixelPlan;
        SetPendingThumbnailPixels(ThumbnailRequestPixels(_thumbnailDesiredPixels));
        ApplyPrepared(item);
        RefreshLayout();
    }

    // L fixes the language at startup. Both panels can share these labels without
    // looking up resources or creating a time projection for each compact row.
    private static class TitleText
    {
        internal static readonly CultureInfo Culture = L.DisplayCulture;
        internal static readonly string ImageDimensions = L.Get("History.ImageDimensions");
        internal static readonly string Image = L.Get("History.Image");
        internal static readonly string Files = L.Get("History.Files");
        internal static readonly string FilesMany = L.Get("History.FilesMany");
        internal static readonly string EmptyText = L.Get("History.EmptyText");
    }

    // Pure data only: a worker may prepare these, but never constructs a row/Dispatcher/view.
    // Resource lookups and folder/source metadata are shared by the whole projection batch.
    internal sealed class DisplayContext(DateTimeOffset now, TimeZoneInfo timeZone)
    {
        internal DateTime UtcNow { get; } = now.UtcDateTime;
        internal DateTime Now { get; } = TimeZoneInfo.ConvertTime(now, timeZone).DateTime;
        internal TimeZoneInfo TimeZone { get; } = timeZone;
        internal DateTime NextDayUtc { get; } = StartOfNextDay(now, timeZone);

        private static DateTime StartOfNextDay(DateTimeOffset instant, TimeZoneInfo zone)
        {
            var next = TimeZoneInfo.ConvertTime(instant, zone).Date.AddDays(1);
            // A few zones jump at midnight. Expire at the first valid local time of that day.
            while (zone.IsInvalidTime(next)) next = next.AddMinutes(1);
            if (zone.IsAmbiguousTime(next))
                return new DateTimeOffset(next, zone.GetAmbiguousTimeOffsets(next).Max()).UtcDateTime;
            return TimeZoneInfo.ConvertTimeToUtc(next, zone);
        }
        internal CultureInfo Culture { get; } = L.DisplayCulture;
        internal string Language { get; } = L.CurrentLanguage;
        internal string NowText { get; } = L.Get("History.Now");
        internal string MinutesAgo { get; } = L.Get("History.MinutesAgo");
        internal string Pinned { get; } = L.Get("History.Group.Pinned");
        internal string Today { get; } = L.Get("History.Group.Today");
        internal string Yesterday { get; } = L.Get("History.Group.Yesterday");
        internal string Older { get; } = L.Get("History.Group.Older");
        internal string TruncatedText { get; } = L.Get("History.Truncation.Text");
        internal string TruncatedHtml { get; } = L.Get("History.Truncation.Html");
        internal string TruncatedBoth { get; } = L.Get("History.Truncation.Both");
        internal string AccessibleTruncated { get; } = L.Get("History.AccessibleTruncated");
        internal string FavoriteBadge { get; } = L.Get("Favorites.Badge");
        internal string FavoriteChoose { get; } = L.Get("Favorites.Choose");
        internal string FavoriteAdd { get; } = L.Get("Favorites.Add");
        internal string Protected { get; } = L.Get("Favorites.Protected");
        internal string SourceAll { get; } = L.Get("Source.All");
        internal string SourceUnknown { get; } = L.Get("Source.Unknown");
    }

    internal sealed record PreparedItem(
        ClipItem Model, string Title, string Subtitle, string GroupLabel,
        string TruncationDescription, string AccessibleName, SymbolRegular IconSymbol,
        string CollectionName, string CollectionBadge, string CollectionTooltip,
        string ProtectionDescription, DateTime ValidUntil);

    internal static ClipItem CopyModel(ClipItem item) => new()
    {
        Id = item.Id,
        Kind = item.Kind,
        Text = item.Text,
        Html = item.Html,
        Truncation = item.Truncation,
        ImagePath = item.ImagePath,
        FilePaths = [.. item.FilePaths],
        SourceApp = item.SourceApp,
        Hash = item.Hash,
        IsPinned = item.IsPinned,
        CollectionId = item.CollectionId,
        CreatedAt = item.CreatedAt,
        UpdatedAt = item.UpdatedAt,
        SizeBytes = item.SizeBytes,
        ImageWidth = item.ImageWidth,
        ImageHeight = item.ImageHeight,
    };

    internal static PreparedItem Prepare(ClipItem model, DisplayContext context, string sourceName, string? collectionName)
    {
        var title = BuildTitle(model);
        var relativeTime = RelativeTime(model.UpdatedAt, context, out var validUntil);
        var name = model.IsTruncated
            ? string.Format(context.Culture, context.AccessibleTruncated, title) : title;
        var folder = model.IsFavorite ? collectionName ?? string.Empty : string.Empty;
        var badge = model.IsFavorite ? string.Format(context.Culture, context.FavoriteBadge,
            string.IsNullOrEmpty(folder) ? context.FavoriteChoose : folder) : string.Empty;
        var protection = model.IsProtected ? context.Protected : string.Empty;
        if (model.IsFavorite) name += " · " + badge;
        if (model.IsProtected) name += " · " + protection;
        var truncation = !model.IsTruncated ? string.Empty
            : (model.Truncation & (ClipTruncation.Text | ClipTruncation.Html)) switch
            {
                ClipTruncation.Text => context.TruncatedText,
                ClipTruncation.Html => context.TruncatedHtml,
                _ => context.TruncatedBoth,
            };
        return new(model, title, sourceName + " · " + relativeTime, BuildGroupLabel(model, context),
            truncation, name, model.Kind switch
            {
                ClipKind.Image => SymbolRegular.Image24,
                ClipKind.Files => SymbolRegular.Folder24,
                _ => SymbolRegular.TextDescription24,
            }, folder, badge, model.IsFavorite ? badge + " · " + protection : context.FavoriteAdd,
            protection, validUntil);
    }

    public ClipItem Model => _model;
    public int PendingThumbnailPixelWidth => _pendingThumbnailPixels.Width;
    public int PendingThumbnailPixelHeight => _pendingThumbnailPixels.Height;

    public string Id => _model.Id;

    public ClipKind Kind => _model.Kind;

    private bool _isMenuAnchor;

    /// <summary>
    /// True while this row's context menu is open. The menu window sits at the pointer, so the
    /// row stops being hovered; freezing the hover appearance keeps the panel pixel-identical
    /// for the whole right-click gesture instead of dropping the highlight under the cursor.
    /// </summary>
    public bool IsMenuAnchor
    {
        get => _isMenuAnchor;
        set => SetProperty(ref _isMenuAnchor, value);
    }

    /// <summary>
    /// Observable, unlike a plain pass-through to the model: the card's pin colour is bound to
    /// it, and pinning a row now updates this instance in place instead of replacing it.
    /// </summary>
    public bool IsPinned
    {
        get => _isPinned;
        private set
        {
            if (SetProperty(ref _isPinned, value)) OnPropertyChanged(nameof(PinActionText));
        }
    }

    public string PinActionText => L.Get(IsPinned ? "Main.ItemUnpin" : "Main.ItemPin");

    public string? CollectionId => _collectionId;
    public string CollectionName => _collectionName;
    public bool IsFavorite => _collectionId is not null;
    public bool IsProtected => IsPinned || IsFavorite;
    public string CollectionBadge => _collectionBadge;
    public string CollectionTooltip => _collectionTooltip;
    public string ProtectionDescription => _protectionDescription;

    /// <summary>A rename is presentation metadata, never an image-content change.</summary>
    public void SetCollectionName(string? name)
    {
        if (SetProperty(ref _collectionName, IsFavorite ? name ?? string.Empty : string.Empty, nameof(CollectionName)))
        {
            RefreshCollectionPresentation();
        }
    }

    private void RefreshCollectionPresentation()
    {
        var badge = IsFavorite ? L.Format("Favorites.Badge",
            string.IsNullOrEmpty(CollectionName) ? L.Get("Favorites.Choose") : CollectionName) : string.Empty;
        var protection = IsProtected ? L.Get("Favorites.Protected") : string.Empty;
        SetProperty(ref _collectionBadge, badge, nameof(CollectionBadge));
        SetProperty(ref _protectionDescription, protection, nameof(ProtectionDescription));
        SetProperty(ref _collectionTooltip, IsFavorite ? badge + " · " + protection : L.Get("Favorites.Add"), nameof(CollectionTooltip));
        var name = BuildAccessibleName(Title, IsTruncated);
        if (IsFavorite) name += " · " + badge;
        if (IsProtected) name += " · " + protection;
        AccessibleName = name;
    }

    /// <summary>Also a sort key, so a touch (same content copied again) has to notify.</summary>
    public long UpdatedAt
    {
        get => _updatedAt;
        private set => SetProperty(ref _updatedAt, value);
    }

    public string Title
    {
        get => _title;
        private set => SetProperty(ref _title, value);
    }

    public string Subtitle
    {
        get => _subtitle;
        private set => SetProperty(ref _subtitle, value);
    }

    internal void UpdateSubtitle(string subtitle)
    {
        _dispatcher.VerifyAccess();
        Subtitle = subtitle;
    }

    public bool IsTruncated
    {
        get => _isTruncated;
        private set => SetProperty(ref _isTruncated, value);
    }

    public string TruncationDescription
    {
        get => _truncationDescription;
        private set => SetProperty(ref _truncationDescription, value);
    }

    public string AccessibleName
    {
        get => _accessibleName;
        private set => SetProperty(ref _accessibleName, value);
    }

    /// <summary>Group key for the "已固定 / 今天 / 昨天 / 更早" sections.</summary>
    public string GroupLabel
    {
        get => _groupLabel;
        private set => SetProperty(ref _groupLabel, value);
    }

    /// <summary>
    /// Whether the pointer is currently over this row, tracked by the window with explicit
    /// MouseEnter/MouseLeave handling and cleared whenever the list shifts or the panel shows.
    /// WPF's own ListBoxItem.IsMouseOver goes stale — hiding the window under a stationary
    /// mouse or shifting the rows on a new capture never delivers the leave, and the card
    /// kept its hover highlight (and the pin/delete buttons) with the mouse elsewhere.
    /// </summary>
    public bool IsPointerOver
    {
        get => _isPointerOver;
        set => SetProperty(ref _isPointerOver, value);
    }
    private bool _isPointerOver;

    public SymbolRegular IconSymbol
    {
        get => _iconSymbol;
        private set => SetProperty(ref _iconSymbol, value);
    }

    /// <summary>
    /// True when this clip has an image file to show, independent of whether it is decoded yet.
    /// Cached: the old property called File.Exists() on every binding evaluation, and the card
    /// binds it twice — once for the preview, once for the fallback icon.
    /// </summary>
    public bool HasThumbnail
    {
        get => _hasThumbnail;
        private set
        {
            if (SetProperty(ref _hasThumbnail, value))
            {
                RefreshLayout();
            }
        }
    }

    /// <summary>True when the row renders the image preview instead of a text row.</summary>
    public bool ShowPreview => _showPreview;

    /// <summary>True when the row renders the icon slot plus title/subtitle.</summary>
    public bool ShowTextRow => _showTextRow;

    /// <summary>True when the icon slot shows the picture (small preview) rather than a symbol.</summary>
    public bool ShowIconImage => _showIconImage;

    public bool ShowIconSymbol => _showIconSymbol;

    /// <summary>
    /// Applies the image preview size chosen in 设置 (Large / Medium / Small), keeping both existing
    /// rows and newly captured clips on the same observable layout.
    /// </summary>
    public void SetImagePreviewMode(string mode)
    {
        var normalised = ClipBar.Core.Models.AppSettings.CanonicalImagePreview(mode);
        if (string.Equals(_imagePreviewMode, normalised, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var oldUse = ThumbnailUse;
        _imagePreviewMode = normalised;
        if (_model.Kind == ClipKind.Image && oldUse != ThumbnailUse)
        {
            ChangeThumbnailFraming();
        }
        else if (_model.Kind == ClipKind.Image && !_thumbnailSuspended && _visibleImageRequest is { } visible)
        {
            ResumeVisibleThumbnail(visible.Width, visible.Height, visible.Dpi);
        }
        else
        {
            _thumbnailDesiredPixels = DefaultThumbnailPixelPlan;
            if (SetPendingThumbnailPixels(ThumbnailRequestPixels(_thumbnailDesiredPixels)))
                NotifyPendingThumbnailPixels();
        }
        RefreshLayout();
    }

    private void ChangeThumbnailFraming()
    {
        _visiblePixelPlan = !_thumbnailSuspended && _visibleImageRequest is { } visible
            ? VisibleThumbnailPixelPlan(visible.Width, visible.Height, visible.Dpi) : null;
        _thumbnailDesiredPixels = _visiblePixelPlan ?? DefaultThumbnailPixelPlan;
        var pendingPixelsChanged = SetPendingThumbnailPixels(ThumbnailRequestPixels(_thumbnailDesiredPixels));
        // The inline preview sizes from the same property as the badge. Even if the plan
        // didn't change size, retire the incompatible frame before exposing the new layout.
        var refreshThumbnail = _thumbnail is not null || _thumbnailSubscription is not null || _thumbnailCts is not null;
        var version = ClearThumbnail(pendingPixelsChanged);
        if (version != _thumbnailVersion || _thumbnailSuspended) return;
        _thumbnailLoaded = false;
        if (refreshThumbnail) OnPropertyChanged(nameof(Thumbnail));
    }

    private ImageUse ThumbnailUse => _imageSurface switch
    {
        ImageSurface.Preview => ImageUse.Detail,
        ImageSurface.Main when _imagePreviewMode == "Small" => ImageUse.TopLeftCroppedThumbnail,
        _ => ImageUse.Thumbnail,
    };

    private (int Width, int Height) DefaultThumbnailPixelPlan => _imagePreviewMode switch
    {
        "Small" => (ThumbnailBadgePresentation.MainIconSize, ThumbnailBadgePresentation.MainIconSize),
        "Medium" => (160, 120),
        _ => (1600, 1600),
    };

    private (int Width, int Height) ThumbnailRequestPixels((int Width, int Height) desired)
        // A badge needs the full physical bounds. The worker crops the saved PNG before
        // scaling; fitting against row metadata here would discard the detail it needs.
        => ThumbnailUse == ImageUse.TopLeftCroppedThumbnail
            ? (Math.Clamp(desired.Width, 1, 1600), Math.Clamp(desired.Height, 1, 1600))
            : FitThumbnailRequestPixels(_model.ImageWidth, _model.ImageHeight, desired);

    internal static (int Width, int Height) FitThumbnailRequestPixels(int sourceWidth, int sourceHeight,
        (int Width, int Height) desired)
    {
        var width = Math.Clamp(desired.Width, 1, 1600);
        var height = Math.Clamp(desired.Height, 1, 1600);
        if (sourceWidth > 0 && sourceHeight > 0)
        {
            var factor = Math.Min(1, Math.Min((double)width / sourceWidth, (double)height / sourceHeight));
            width = Math.Max(1, (int)Math.Ceiling(sourceWidth * factor));
            height = Math.Max(1, (int)Math.Ceiling(sourceHeight * factor));
        }
        return (width, height);
    }

    private bool SetPendingThumbnailPixels((int Width, int Height) pixels)
    {
        var pending = _model.Kind == ClipKind.Image && _model.ImageWidth > 0 && _model.ImageHeight > 0
            ? pixels : default;
        if (_pendingThumbnailPixels == pending) return false;
        _pendingThumbnailPixels = pending;
        return true;
    }

    private void NotifyPendingThumbnailPixels()
    {
        OnPropertyChanged(nameof(PendingThumbnailPixelWidth));
        OnPropertyChanged(nameof(PendingThumbnailPixelHeight));
    }

    /// <summary>
    /// Pure layout decision, exposed for tests: which of the four row parts is visible.
    /// </summary>
    public static (bool Preview, bool TextRow, bool IconImage, bool IconSymbol) ComputeLayout(
        bool hasThumbnail,
        string? mode)
    {
        var small = string.Equals(mode?.Trim(), "Small", StringComparison.OrdinalIgnoreCase);
        return (
            Preview: hasThumbnail && !small,
            TextRow: !hasThumbnail || small,
            IconImage: hasThumbnail && small,
            IconSymbol: !hasThumbnail);
    }

    private void RefreshLayout()
    {
        var (preview, textRow, iconImage, iconSymbol) = ComputeLayout(_hasThumbnail, _imagePreviewMode);

        if (_showPreview != preview)
        {
            _showPreview = preview;
            OnPropertyChanged(nameof(ShowPreview));
        }

        if (_showTextRow != textRow)
        {
            _showTextRow = textRow;
            OnPropertyChanged(nameof(ShowTextRow));
        }

        if (_showIconImage != iconImage)
        {
            _showIconImage = iconImage;
            OnPropertyChanged(nameof(ShowIconImage));
        }

        if (_showIconSymbol != iconSymbol)
        {
            _showIconSymbol = iconSymbol;
            OnPropertyChanged(nameof(ShowIconSymbol));
        }
    }

    /// <summary>
    /// Starts a bounded background decode on first access and publishes only a frozen bitmap on
    /// the row's dispatcher. Virtualisation keeps work limited to rows that actually render.
    /// </summary>
    public BitmapImage? Thumbnail
    {
        get
        {
            if (!_thumbnailSuspended && !_thumbnailLoaded && _hasThumbnail)
            {
                _thumbnailLoaded = true;
                var version = _thumbnailVersion;
                var request = new ClipItem
                {
                    Id = _model.Id,
                    Kind = _model.Kind,
                    ImagePath = _model.ImagePath,
                    ImageWidth = _model.ImageWidth,
                    ImageHeight = _model.ImageHeight,
                };
                if (_thumbnailLoader is not null)
                {
                    // Retain the old explicit observation/injection seam for its existing callers.
                    // It is never selected by a default production Main or Preview row.
                    _thumbnailCts?.Dispose();
                    _thumbnailCts = new CancellationTokenSource();
                    _ = LoadThumbnailAsync(request, _thumbnailVersion, _thumbnailCts.Token);
                }
                else
                {
                    _thumbnailDesiredPixels = _visiblePixelPlan ?? _thumbnailPixelPlan?.Invoke() ?? DefaultThumbnailPixelPlan;
                    var (width, height) = ThumbnailRequestPixels(_thumbnailDesiredPixels);
                    if (SetPendingThumbnailPixels((width, height))) NotifyPendingThumbnailPixels();
                    if (version != _thumbnailVersion) return _thumbnail;
                    var key = new ImageRequestKey(request.Id, $"{_model.Hash}:{request.ImageWidth}x{request.ImageHeight}",
                        request.ImagePath!, ThumbnailUse, width, height);
                    var subscription = ImageAdmissionController.Shared.Subscribe(
                        new ImageDecodeRequest(key, LiveBufferCopies: 4, SourcePath: request.ImagePath), _imageSurface);
                    _thumbnailSubscription = subscription;
                    _ = PublishAdmittedThumbnailAsync(subscription, version);
                }
            }

            return _thumbnail;
        }
    }

    /// <summary>
    /// Applies a freshly queried copy of the same row in place. Returns true when a sort or
    /// group key changed, which is the only case the collection view must be told to re-order.
    /// </summary>
    public bool Update(ClipItem model)
        => Update(Prepare(CopyModel(model), new DisplayContext(DateTimeOffset.Now, TimeZoneInfo.Local),
            MainViewModel.SourceDisplayName(model), model.CollectionId == CollectionId ? CollectionName : null));

    internal bool NeedsRegroup(PreparedItem item)
        => _isPinned != item.Model.IsPinned || _updatedAt != item.Model.UpdatedAt
            || !string.Equals(_groupLabel, item.GroupLabel, StringComparison.Ordinal);

    internal bool Update(PreparedItem item)
    {
        _dispatcher.VerifyAccess();
        var model = item.Model;
        if (!string.Equals(_model.Id, model.Id, StringComparison.Ordinal))
        {
            throw new ArgumentException("Only a copy of the same clip can update this item.", nameof(item));
        }

        var needsRegroup = NeedsRegroup(item);
        var imageChanged = _model.Kind != model.Kind
            || !string.Equals(_model.ImagePath, model.ImagePath, StringComparison.Ordinal)
            || !string.Equals(_model.Hash, model.Hash, StringComparison.Ordinal)
            || _model.ImageWidth != model.ImageWidth || _model.ImageHeight != model.ImageHeight;
        if (imageChanged)
        {
            // Fence/cancel queued work before notifying bindings for new path/dimensions.
            CancelPendingThumbnail();
            _decodeFailedPath = null;
            _thumbnail = null;
            _thumbnailLoaded = false;
        }

        _model = model;
        var pendingPixelsChanged = imageChanged && SetPendingThumbnailPixels(
            ThumbnailRequestPixels(_visiblePixelPlan ?? _thumbnailDesiredPixels));
        ApplyPrepared(item);
        if (imageChanged)
        {
            if (pendingPixelsChanged) NotifyPendingThumbnailPixels();
            OnPropertyChanged(nameof(Thumbnail));
        }
        return needsRegroup;
    }

    private void ApplyPrepared(PreparedItem item)
    {
        var wasProtected = IsProtected;
        var wasFavorite = IsFavorite;
        IsPinned = _model.IsPinned;
        SetProperty(ref _collectionId, _model.CollectionId, nameof(CollectionId));
        SetProperty(ref _collectionName, item.CollectionName, nameof(CollectionName));
        if (wasFavorite != IsFavorite) OnPropertyChanged(nameof(IsFavorite));
        if (wasProtected != IsProtected) OnPropertyChanged(nameof(IsProtected));
        UpdatedAt = _model.UpdatedAt;
        Title = item.Title;
        Subtitle = item.Subtitle;
        IsTruncated = _model.IsTruncated;
        TruncationDescription = item.TruncationDescription;
        SetProperty(ref _collectionBadge, item.CollectionBadge, nameof(CollectionBadge));
        SetProperty(ref _collectionTooltip, item.CollectionTooltip, nameof(CollectionTooltip));
        SetProperty(ref _protectionDescription, item.ProtectionDescription, nameof(ProtectionDescription));
        AccessibleName = item.AccessibleName;
        GroupLabel = item.GroupLabel;
        IconSymbol = item.IconSymbol;
        // Keep a corrupt-path fallback sticky across refreshes, as before.
        if (!string.Equals(_decodeFailedPath, _model.ImagePath, StringComparison.Ordinal))
            _decodeFailedPath = null;
        HasThumbnail = _model.Kind == ClipKind.Image
            && !string.IsNullOrWhiteSpace(_model.ImagePath)
            && !string.Equals(_decodeFailedPath, _model.ImagePath, StringComparison.Ordinal);
    }

    internal static string BuildAccessibleName(string title, bool isTruncated)
        => isTruncated ? L.Format("History.AccessibleTruncated", title) : title;

    internal static string DescribeTruncation(ClipItem item)
    {
        if (!item.IsTruncated) return string.Empty;

        // Deduplication retains prior capture evidence; this is not a claim about the latest copy.
        return (item.Truncation & (ClipTruncation.Text | ClipTruncation.Html)) switch
        {
            ClipTruncation.Text => L.Get("History.Truncation.Text"),
            ClipTruncation.Html => L.Get("History.Truncation.Html"),
            _ => L.Get("History.Truncation.Both"),
        };
    }

    internal static string BuildTitle(ClipItem item)
    {
        switch (item.Kind)
        {
            case ClipKind.Image:
                return item.ImageWidth > 0 && item.ImageHeight > 0
                    ? string.Format(TitleText.Culture, TitleText.ImageDimensions, item.ImageWidth, item.ImageHeight)
                    : TitleText.Image;
            case ClipKind.Files:
                if (item.FilePaths.Count == 0) return TitleText.Files;
                var path = item.FilePaths[0];
                if (string.IsNullOrWhiteSpace(path)) return TitleText.Files;
                var first = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
                if (string.IsNullOrWhiteSpace(first)) first = path;
                return item.FilePaths.Count > 1
                    ? string.Format(TitleText.Culture, TitleText.FilesMany, first, item.FilePaths.Count) : first;
            default:
                // Trim/slice spans, not the entire document into an array of lines. Only the
                // first non-empty line contributes to the bounded title; stored text is intact.
                var text = (item.Text ?? string.Empty).AsSpan().TrimStart();
                if (text.IsEmpty) return TitleText.EmptyText;
                var newline = text.IndexOfAny('\r', '\n');
                var line = (newline < 0 ? text : text[..newline]).TrimEnd();
                return line.Length > 180 ? string.Concat(line[..180], "…") : line.ToString();
        }
    }

    internal static string RelativeTime(long unixMilliseconds, DisplayContext context, out DateTime validUntil)
    {
        var instant = DateTimeOffset.FromUnixTimeMilliseconds(unixMilliseconds);
        var time = TimeZoneInfo.ConvertTime(instant, context.TimeZone).DateTime;
        var now = context.Now;
        var delta = context.UtcNow - instant.UtcDateTime;
        validUntil = context.NextDayUtc;
        if (delta.TotalSeconds < 45)
        {
            var expires = instant.UtcDateTime.AddSeconds(45);
            if (expires < validUntil) validUntil = expires;
            return context.NowText;
        }

        if (delta.TotalMinutes < 60)
        {
            // At 45–59 seconds display one minute, but keep the first full-minute deadline.
            var elapsedMinutes = (int)delta.TotalMinutes;
            var expires = instant.UtcDateTime.AddMinutes(elapsedMinutes + 1);
            if (expires < validUntil) validUntil = expires;
            return string.Format(context.Culture, context.MinutesAgo, Math.Max(1, elapsedMinutes));
        }

        // Dates, including the year across a year boundary, retain the existing presentation.
        var english = context.Language == "en";
        return time.Year == now.Year
            ? time.ToString(english ? "MMM d HH:mm" : "M月d日 HH:mm", context.Culture)
            : time.ToString(english ? "MMM d, yyyy HH:mm" : "yyyy年M月d日 HH:mm", context.Culture);
    }

    private static string BuildGroupLabel(ClipItem item, DisplayContext context)
    {
        if (item.IsPinned) return context.Pinned;
        var time = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(item.UpdatedAt), context.TimeZone).DateTime;
        var today = context.Now.Date;
        return time.Date == today ? context.Today
            : time.Date == today.AddDays(-1) ? context.Yesterday : context.Older;
    }

    internal void SuspendVisibleThumbnail()
    {
        _thumbnailSuspended = true;
        CancelPendingThumbnail();
    }

    internal void ResumeVisibleThumbnail(double availableWidth, double availableHeight, DpiScale dpi,
        bool explicitEntry = false, bool deferUpdate = false)
    {
        _dispatcher.VerifyAccess();
        if (_model.Kind != ClipKind.Image) return;
        _visibleImageRequest = (availableWidth, availableHeight, dpi);
        // Native sizing still lays out and realizes rows. Only an already displayed image's
        // replacement waits for the final plan; newly entering images can load immediately.
        if (deferUpdate && !_thumbnailSuspended && _thumbnail is not null) return;
        var plan = VisibleThumbnailPixelPlan(availableWidth, availableHeight, dpi);
        var reenter = _thumbnailSuspended;
        var changed = _visiblePixelPlan != plan;
        _visiblePixelPlan = plan;
        _thumbnailDesiredPixels = plan;
        var pendingPixelsChanged = SetPendingThumbnailPixels(ThumbnailRequestPixels(plan));
        if (!reenter && !changed && !(explicitEntry && _decodeFailedPath is not null))
        {
            if (pendingPixelsChanged) NotifyPendingThumbnailPixels();
            return;
        }
        var retryFailure = explicitEntry && _decodeFailedPath is not null;
        // A mere layout/DPI poll must never turn a failed path into an automatic retry loop.
        if (_decodeFailedPath is not null && !retryFailure)
        {
            if (pendingPixelsChanged) NotifyPendingThumbnailPixels();
            return;
        }
        BeginThumbnailReplacement();
        _thumbnailSuspended = false;
        if (retryFailure) _decodeFailedPath = null;
        HasThumbnail = _model.Kind == ClipKind.Image && !string.IsNullOrWhiteSpace(_model.ImagePath);
        _thumbnailLoaded = false;
        if (pendingPixelsChanged) NotifyPendingThumbnailPixels();
        OnPropertyChanged(nameof(Thumbnail));
    }

    private (int Width, int Height) VisibleThumbnailPixelPlan(double availableWidth, double availableHeight, DpiScale dpi)
    {
        var (width, height) = _imageSurface == ImageSurface.Preview && _thumbnailPixelPlan is not null
            ? _thumbnailPixelPlan()
            : _imagePreviewMode switch
            {
                "Small" => ThumbnailBadgePresentation.PixelBounds(ThumbnailBadgePresentation.MainIconSize, dpi, 1600, 1600),
                "Medium" => ((int)Math.Ceiling(Math.Min(160, availableWidth) * dpi.DpiScaleX), (int)Math.Ceiling(120 * dpi.DpiScaleY)),
                _ => ((int)Math.Ceiling(availableWidth * dpi.DpiScaleX), (int)Math.Ceiling(availableHeight * dpi.DpiScaleY)),
            };
        return (Math.Clamp(width, 1, 1600), Math.Clamp(height, 1, 1600));
    }

    private void BeginThumbnailReplacement()
    {
        _thumbnailCts?.Cancel();
        _thumbnailCts?.Dispose();
        _thumbnailCts = null;
        _thumbnailVersion++;
        var pending = _thumbnailSubscription;
        _thumbnailSubscription = null;
        if (_thumbnail is not null && _retainedThumbnailSubscription is null)
            _retainedThumbnailSubscription = pending;
        else
            pending?.Dispose();
    }

    internal void CancelPendingThumbnail() => ClearThumbnail(pendingPixelsChanged: false);

    private int ClearThumbnail(bool pendingPixelsChanged)
    {
        _dispatcher.VerifyAccess();
        _thumbnailCts?.Cancel();
        _thumbnailCts?.Dispose();
        _thumbnailCts = null;
        var version = ++_thumbnailVersion;
        _thumbnailLoaded = true;
        var subscription = _thumbnailSubscription;
        var retained = _retainedThumbnailSubscription;
        _thumbnailSubscription = _retainedThumbnailSubscription = null;
        var hadThumbnail = _thumbnail is not null;
        _thumbnail = null;
        // Bindings relinquish their strong reference before the active lease returns its bytes.
        // Release only the captured old leases: notification may reenter and attach a new one.
        ExceptionDispatchInfo? failure = null;
        try { if (pendingPixelsChanged) NotifyPendingThumbnailPixels(); }
        catch (Exception exception) { failure = ExceptionDispatchInfo.Capture(exception); }
        try { if (hadThumbnail) OnPropertyChanged(nameof(Thumbnail)); }
        catch (Exception exception) { failure ??= ExceptionDispatchInfo.Capture(exception); }
        try { subscription?.Dispose(); }
        catch (Exception exception) { failure ??= ExceptionDispatchInfo.Capture(exception); }
        try { retained?.Dispose(); }
        catch (Exception exception) { failure ??= ExceptionDispatchInfo.Capture(exception); }
        failure?.Throw();
        return version;
    }

    private async Task PublishAdmittedThumbnailAsync(ImageAdmissionSubscription subscription, int version)
    {
        ImageBitmapLease? lease;
        try { lease = await subscription.Completion.ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        catch (Exception) { lease = null; }
        try
        {
            await _dispatcher.InvokeAsync(() =>
            {
                if (version != _thumbnailVersion || !ReferenceEquals(_thumbnailSubscription, subscription)) return;
                var replacement = lease?.Bitmap as BitmapImage;
                var retained = _retainedThumbnailSubscription;
                _retainedThumbnailSubscription = null;
                if (replacement is not null)
                {
                    _thumbnail = replacement;
                    try { OnPropertyChanged(nameof(Thumbnail)); }
                    finally { retained?.Dispose(); }
                    return;
                }
                if (_thumbnail is not null)
                {
                    // Rejection or decode failure must not blank a valid displayed image.
                    _thumbnailSubscription = retained;
                    subscription.Dispose();
                    return;
                }
                if (subscription.State == ImageAdmissionState.NoImage)
                {
                    _decodeFailedPath = _model.ImagePath;
                    HasThumbnail = false;
                }
                OnPropertyChanged(nameof(Thumbnail));
                retained?.Dispose();
            }, DispatcherPriority.DataBind).Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            subscription.Dispose();
        }
    }

    private async Task LoadThumbnailAsync(ClipItem request, int version, CancellationToken cancellationToken)
    {
        BitmapImage? thumbnail;
        try { await ThumbnailLoadGate.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        try
        {
            // Cancellation removes queued work; it cannot interrupt an entered native decoder.
            thumbnail = await Task.Run(() => _thumbnailLoader!(request), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
        catch (Exception)
        {
            thumbnail = null;
        }
        finally
        {
            ThumbnailLoadGate.Release();
        }
        if (cancellationToken.IsCancellationRequested) return;

        try
        {
            await _dispatcher.InvokeAsync(() =>
            {
                if (cancellationToken.IsCancellationRequested || version != _thumbnailVersion
                    || !string.Equals(_model.Id, request.Id, StringComparison.Ordinal)
                    || !string.Equals(_model.ImagePath, request.ImagePath, StringComparison.Ordinal)
                    || _model.ImageWidth != request.ImageWidth
                    || _model.ImageHeight != request.ImageHeight)
                {
                    return;
                }

                _thumbnail = thumbnail;
                if (_thumbnail is null && _hasThumbnail)
                {
                    // Missing, corrupt, or locked images fall back without blocking the panel.
                    _decodeFailedPath = request.ImagePath;
                    HasThumbnail = false;
                }

                OnPropertyChanged(nameof(Thumbnail));
            }, DispatcherPriority.DataBind).Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The window's dispatcher is shutting down; there is no view left to update.
        }
    }

    private static BitmapImage? LoadThumbnail(ClipItem item)
    {
        if (item.Kind != ClipKind.Image || string.IsNullOrWhiteSpace(item.ImagePath) || !File.Exists(item.ImagePath))
        {
            return null;
        }

        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            // WPF caches decoded frames per URI: a file replaced at the same path (a clip
            // re-stored at another resolution) used to keep serving the old pixels even after
            // the cache reset below (G-14).
            image.CreateOptions = BitmapCreateOptions.IgnoreImageCache;

            // Previews render near their original size, so decode at the source resolution up to
            // a sane cap. Measured: DecodePixelWidth SCALES A SMALLER SOURCE UP (32×24 →
            // 1600×1200), so the cap only goes on sources that need it (G-05): a known oversized
            // image, or an unknown width (0, written by older versions) where a huge source would
            // otherwise decode at full size on the UI thread.
            if (item.ImageWidth > 1600 || item.ImageWidth == 0)
            {
                image.DecodePixelWidth = 1600;
            }

            image.UriSource = new Uri(item.ImagePath, UriKind.Absolute);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
