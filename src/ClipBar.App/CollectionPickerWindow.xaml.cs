using System.Windows;
using System.Windows.Input;
using ClipBar.App.Localization;
using ClipBar.App.Platform;
using ClipBar.App.Services;
using ClipBar.App.ViewModels;
using ClipBar.Core.Clipboard;

namespace ClipBar.App;

public partial class CollectionPickerWindow : Window
{
    private readonly IClipRepository _repository;
    private readonly string _capturedClipId;
    private readonly Func<Task> _changed;
    private string? _expectedCollectionId;
    private bool _loading;
    private bool _managerInteractionActive;
    private bool _assignmentCommitted;
    internal CollectionDialogSession ManagerSession { get; set; }

    public CollectionPickerWindow(IClipRepository repository, string capturedClipId, Func<Task> changed,
        Func<IDisposable>? beginOwnedInteraction = null)
    {
        InitializeComponent();
        _repository = repository;
        _capturedClipId = capturedClipId;
        _changed = changed;
        ManagerSession = new CollectionDialogSession(beginOwnedInteraction ?? (() => new EmptyInteraction()));
        ViewModel = new CollectionDialogViewModel(repository, changed);
        DataContext = ViewModel;
        CollectionDialogChrome.Attach(this);
        Loaded += async (_, _) => await LoadCurrentAsync();
        Closing += (_, args) => args.Cancel = ViewModel.IsBusy || _loading || _managerInteractionActive;
    }

    public CollectionDialogViewModel ViewModel { get; }

    internal bool IsModelessInteraction { get; set; }

    internal void CompleteAssignment()
    {
        if (IsModelessInteraction) Close();
        else DialogResult = true;
    }

    private Task LoadCurrentAsync() => RefreshPickerAsync(restoreDraft: false, draftId: null);

    private async Task RefreshPickerAsync(bool restoreDraft, string? draftId)
    {
        _loading = true;
        RemoveButton.IsEnabled = false;
        try
        {
            if (!await ViewModel.RefreshAsync()) return;
            var current = await _repository.GetAsync(_capturedClipId);
            if (current is null || (restoreDraft && current.CollectionId != _expectedCollectionId))
            {
                ViewModel.SelectedCollection = null;
                ViewModel.ErrorText = L.Get("Favorites.Expired");
                return;
            }
            // Only the initial load establishes the assignment that Apply and Remove may replace.
            if (!restoreDraft) _expectedCollectionId = current.CollectionId;
            var selectedId = restoreDraft ? draftId : current.CollectionId;
            ViewModel.SelectedCollection = ViewModel.Collections.FirstOrDefault(folder => folder.Id == selectedId);
            if (selectedId is not null && ViewModel.SelectedCollection is null)
                ViewModel.ErrorText = L.Get("Favorites.Expired");
            RemoveButton.IsEnabled = current.CollectionId is not null;
        }
        catch { ViewModel.ErrorText = L.Get("Favorites.Failed"); }
        finally { _loading = false; }
    }

    private async void Apply_Click(object sender, RoutedEventArgs args)
    {
        args.Handled = true;
        if (!_loading && !_assignmentCommitted && ViewModel.SelectedCollection is { } selected)
            FinishAssignment(await ViewModel.AssignAsync(_capturedClipId, selected.Id, _expectedCollectionId));
    }

    private async void Remove_Click(object sender, RoutedEventArgs args)
    {
        args.Handled = true;
        if (!_loading && !_assignmentCommitted && _expectedCollectionId is not null)
            FinishAssignment(await ViewModel.AssignAsync(_capturedClipId, null, _expectedCollectionId));
    }

    private void FinishAssignment(CollectionMutationResult result)
    {
        if (!result.Committed) return;
        _assignmentCommitted = true;
        if (result.RefreshSucceeded)
        {
            CompleteAssignment();
            return;
        }

        // Keep the success-with-refresh-warning visible, without offering to repeat the write.
        ApplyButton.IsEnabled = false;
        RemoveButton.IsEnabled = false;
        ManageButton.IsEnabled = false;
    }

    private void Manage_Click(object sender, RoutedEventArgs args)
    {
        args.Handled = true;
        if (_loading || _assignmentCommitted || ViewModel.IsBusy || ManagerSession.IsOpen) return;
        var draftId = ViewModel.SelectedCollection?.Id;
        try
        {
            IsEnabled = false;
            // A modal manager can close synchronously inside TryOpen, so establish this first.
            _managerInteractionActive = true;
            if (!ManagerSession.TryOpen(() => new CollectionManagerWindow(_repository, _changed),
                    IsModelessInteraction ? null : this, IsModelessInteraction, async () =>
                    {
                        _managerInteractionActive = false;
                        IsEnabled = true;
                        await RefreshPickerAsync(restoreDraft: true, draftId);
                    }))
            {
                _managerInteractionActive = false;
                IsEnabled = true;
            }
        }
        catch
        {
            _managerInteractionActive = false;
            IsEnabled = true;
            ViewModel.ErrorText = L.Get("Favorites.Failed");
        }
    }

    private sealed class EmptyInteraction : IDisposable
    {
        public void Dispose() { }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs args)
        => CollectionDialogChrome.TryDrag(this, args);

    private void Cancel_Click(object sender, RoutedEventArgs args) => Close();
}
