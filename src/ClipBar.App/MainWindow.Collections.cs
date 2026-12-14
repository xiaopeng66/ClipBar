using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using ClipBar.App.Localization;
using ClipBar.App.Platform;
using ClipBar.App.Services;
using ClipBar.App.ViewModels;
using Wpf.Ui.Controls;

namespace ClipBar.App;

public partial class MainWindow
{
    private CollectionDialogSession? _collectionManagerSession;
    private CollectionDialogSession? _collectionPickerSession;
    private readonly CollectionFilterRequestGate _collectionFilterRequests = new();
    private TrayMenuWindow? _collectionFilterMenu;
    private bool _collectionFilterDeactivationAttached;

    private CollectionDialogSession CollectionManagerSession
        => _collectionManagerSession ??= new CollectionDialogSession(SuppressAutoHideForOwnedInteraction);

    private CollectionDialogSession CollectionPickerSession
        => _collectionPickerSession ??= new CollectionDialogSession(SuppressAutoHideForOwnedInteraction);

    /// <summary>Settings retain a modal owner; a pinned-panel origin is genuinely modeless.</summary>
    public void OpenCollectionManager(Window? owner = null)
    {
        if (_isClosed) return;
        var modeless = CollectionDialogSession.UseModeless(IsPanelPinned, owner, this);
        try
        {
            CollectionManagerSession.TryOpen(
                () => new CollectionManagerWindow(ViewModel.Repository, () => ViewModel.RefreshAsync()),
                owner ?? (IsVisible ? this : null), modeless);
        }
        catch (Exception exception) { ReportMutationFailure(exception); }
    }

    private void ManageCollections_Click(object sender, RoutedEventArgs args)
    {
        args.Handled = true;
        OpenCollectionManager();
    }

    private void CollectionItem_Click(object sender, RoutedEventArgs args)
    {
        args.Handled = true;
        if (!ViewModel.CanInteractWithHistory) return;
        if (sender is FrameworkElement { DataContext: ClipItemViewModel row })
            OpenCollectionPicker(row.Id);
    }

    /// <summary>Called by the main right-click builder, with the right-clicked id already captured.</summary>
    private IEnumerable<TrayMenuEntry> BuildCollectionItemMenuEntries(string capturedClipId)
    {
        var expectedCollectionId = ViewModel.Items.FirstOrDefault(row => row.Id == capturedClipId)?.CollectionId;
        var entries = new List<TrayMenuEntry>
        {
            TrayMenuEntry.Separator(),
            TrayMenuEntry.Item(L.Get(expectedCollectionId is null ? "Favorites.Add" : "Favorites.Move"),
                () => OpenCollectionPicker(capturedClipId),
                icon: MenuGlyph(expectedCollectionId is null
                    ? SymbolRegular.FolderAdd24
                    : SymbolRegular.FolderArrowRight24)),
        };
        if (expectedCollectionId is not null)
        {
            entries.Add(TrayMenuEntry.Item(L.Get("Favorites.Remove"),
                () => { _ = RemoveCapturedCollectionAsync(capturedClipId, expectedCollectionId); }));
        }
        entries.Add(TrayMenuEntry.Item(L.Get("Favorites.Manage"), () => OpenCollectionManager(),
            icon: MenuGlyph(SymbolRegular.FolderMultiple24)));
        return entries;
    }

    private void OpenCollectionPicker(string capturedClipId)
    {
        if (_isClosed) return;
        var modeless = IsPanelPinned;
        try
        {
            CollectionPickerSession.TryOpen(() => new CollectionPickerWindow(ViewModel.Repository,
                capturedClipId, () => ViewModel.RefreshAsync(), SuppressAutoHideForOwnedInteraction)
            {
                IsModelessInteraction = modeless,
                ManagerSession = CollectionManagerSession,
            }, IsVisible ? this : null, modeless);
        }
        catch (Exception exception) { ReportMutationFailure(exception); }
    }

    private async Task RemoveCapturedCollectionAsync(string capturedClipId, string expectedCollectionId)
    {
        using var interaction = SuppressAutoHideForOwnedInteraction();
        var generation = PanelSessionGeneration;
        try
        {
            var operation = new CollectionDialogViewModel(ViewModel.Repository, () => ViewModel.RefreshAsync());
            var result = await operation.AssignAsync(capturedClipId, null, expectedCollectionId);
            ReportCollectionMutation(result, operation.ErrorText, _isClosed, IsVisible, generation, PanelSessionGeneration,
                message => NotifyOwned(message, SymbolRegular.Warning24, L.Get("Favorites.Manage")));
        }
        catch (Exception exception)
        {
            // Actions are fire-and-forget menu delegates, so their faults must be observed.
            ReportMutationFailure(exception);
        }
    }

    internal static void ReportCollectionMutation(CollectionMutationResult result, string message,
        bool closed, bool visible, long expectedGeneration, long currentGeneration, Action<string> notify)
    {
        if (result.NeedsAttention && !closed && visible && expectedGeneration == currentGeneration)
            notify(message);
    }

    private async void CollectionFilter_Click(object sender, RoutedEventArgs args)
    {
        args.Handled = true;
        if (sender is not FrameworkElement anchor || _isClosed) return;
        var keyboardInvocation = InputManager.Current.MostRecentInputDevice is KeyboardDevice;
        var request = _collectionFilterRequests.Begin(PanelSessionGeneration, _panelSession.CancellationToken,
            new WindowInteropHelper(this).Handle, keyboardInvocation);
        AttachCollectionFilterDeactivation();
        try
        {
            var entries = await PrepareCollectionFilterMenuAsync(request.CancellationToken,
                () => IsCollectionFilterRequestCurrent(request));
            if (entries is not null) ShowCollectionFilterMenu(anchor, entries, request);
        }
        catch (Exception exception)
        {
            if (!IsCollectionFilterRequestCurrent(request)) return;
            _collectionFilterRequests.End(request);
            ReportRefreshFailure(exception);
        }
    }

    internal async Task<IReadOnlyList<TrayMenuEntry>?> PrepareCollectionFilterMenuAsync(
        CancellationToken token, Func<bool> isCurrent)
    {
        var generation = ViewModel.RequestedHistoryGeneration;
        bool Stale() => generation != ViewModel.RequestedHistoryGeneration || !isCurrent();
        if (Stale()) return null;
        // Collection mutations already refresh the published options. Opening a picker must
        // leave the history generation, cursor and any in-flight page query alone.
        IEnumerable<CollectionOption>? fallback = null;
        if (!ViewModel.CanInteractWithHistory)
        {
            var repository = ViewModel.Repository;
            try
            {
                var (folders, total) = await Task.Run(async () =>
                {
                    var collections = await repository.GetCollectionsAsync(token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    return (collections, await repository.CountAsync(token).ConfigureAwait(false));
                }, token);
                fallback = folders.Select(folder => new CollectionOption(folder.Id, folder.Name, folder.ItemCount))
                    .Prepend(new CollectionOption(null, L.Get("Favorites.All"), total));
            }
            catch (Exception) when (Stale()) { return null; }
        }

        // Keep the existing input turn before opening, including on a cache hit. A publication
        // in that turn can supply newer options or invalidate the entire request.
        await Dispatcher.Yield(DispatcherPriority.Input);
        if (Stale()) return null;
        var options = ViewModel.CanInteractWithHistory || fallback is null ? ViewModel.CollectionOptions : fallback;
        var entries = new List<TrayMenuEntry>();
        foreach (var option in options)
        {
            var id = option.Id;
            var selected = id == ViewModel.SelectedCollectionId;
            var title = option.Label + " · " + L.Format("Favorites.Total", option.ItemCount);
            entries.Add(TrayMenuEntry.Item(title, () => ViewModel.SelectedCollectionId = id,
                bold: selected, icon: selected ? MenuGlyph(SymbolRegular.Checkmark24) : null));
        }
        entries.Add(TrayMenuEntry.Separator());
        entries.Add(TrayMenuEntry.Item(L.Get("Favorites.Manage"), () => OpenCollectionManager(),
            icon: MenuGlyph(SymbolRegular.FolderMultiple24)));
        return entries;
    }

    private bool IsCollectionFilterRequestCurrent(CollectionFilterRequest request, TrayMenuWindow? menu = null)
        => _collectionFilterRequests.IsCurrent(request, PanelSessionGeneration,
            IsCurrentPanelSession(request.Generation), IsVisible, NativeMethods.GetForegroundWindow(),
            menu is null ? IntPtr.Zero : new WindowInteropHelper(menu).Handle);

    private void AttachCollectionFilterDeactivation()
    {
        if (_collectionFilterDeactivationAttached) return;
        _collectionFilterDeactivationAttached = true;
        Deactivated += (_, _) =>
        {
            var menuHandle = _collectionFilterMenu is null ? IntPtr.Zero : new WindowInteropHelper(_collectionFilterMenu).Handle;
            // Keyboard Show can deactivate its panel in favor of exactly this menu. No other
            // same-process window (nor a later return from another app) preserves the intent.
            if (menuHandle == IntPtr.Zero || NativeMethods.GetForegroundWindow() != menuHandle)
                _collectionFilterRequests.Invalidate();
        };
    }

    private void ShowCollectionFilterMenu(FrameworkElement anchor, IReadOnlyList<TrayMenuEntry> entries,
        CollectionFilterRequest request)
    {
        var generation = ViewModel.RequestedHistoryGeneration;
        bool Current(TrayMenuWindow? menu = null) => generation == ViewModel.RequestedHistoryGeneration
            && IsCollectionFilterRequestCurrent(request, menu);
        TrayMenuWindow? menu = null;
        IDisposable? lifetime = null;
        try
        {
            if (!_collectionFilterRequests.TryConsume(request, PanelSessionGeneration,
                    IsCurrentPanelSession(request.Generation), IsVisible, NativeMethods.GetForegroundWindow())) return;
            _openMenu?.Close();
            if (!Current()) return;
            var buttonBounds = new Rect(anchor.PointToScreen(new Point()),
                anchor.PointToScreen(new Point(anchor.ActualWidth, anchor.ActualHeight)));
            menu = TrayMenuWindow.Create(entries, width: 0);
            menu.Owner = this;
            menu.FocusFirstRowOnShow = request.KeyboardInvocation;
            _collectionFilterMenu = menu;
            var shownMenu = menu;
            menu.CanActivateOnShow = () => Current(shownMenu);
            menu.Closed += (_, _) =>
            {
                _collectionFilterRequests.End(request);
                if (ReferenceEquals(_collectionFilterMenu, shownMenu)) _collectionFilterMenu = null;
            };
            lifetime = AttachMenuLifetime(menu);
            if (!Current())
            {
                menu.CloseWithoutOwnerActivation();
                return;
            }
            menu.ShowForButton(buttonBounds);
        }
        catch (Exception exception)
        {
            _collectionFilterRequests.End(request);
            try { menu?.CloseWithoutOwnerActivation(); }
            finally { lifetime?.Dispose(); }
            AppLog.Error("Open collection filter", exception);
        }
    }
}
