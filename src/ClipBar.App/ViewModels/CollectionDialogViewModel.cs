using System.Collections.ObjectModel;
using ClipBar.App.Localization;
using ClipBar.App.Services;
using ClipBar.Core.Clipboard;
using ClipBar.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ClipBar.App.ViewModels;

public readonly record struct CollectionMutationResult(bool Committed, bool DialogRefreshed, bool ConsumerRefreshed)
{
    public bool RefreshSucceeded => DialogRefreshed && ConsumerRefreshed;
    public bool NeedsAttention => !Committed || !RefreshSucceeded;
}

/// <summary>Collection management/assignment state, independent of showing an owned window.</summary>
public sealed partial class CollectionDialogViewModel : ObservableObject
{
    private readonly IClipRepository _repository;
    private readonly Func<Task> _changed;

    public CollectionDialogViewModel(IClipRepository repository, Func<Task> changed)
    {
        _repository = repository;
        _changed = changed;
    }

    public ObservableCollection<ClipCollection> Collections { get; } = [];

    [ObservableProperty]
    private ClipCollection? _selectedCollection;

    [ObservableProperty]
    private string _nameInput = string.Empty;

    [ObservableProperty]
    private string _errorText = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    public bool CanEdit => !IsBusy;
    public bool HasSelection => SelectedCollection is not null && !IsBusy;
    public bool IsEmpty => Collections.Count == 0;

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(HasSelection));
    }

    partial void OnSelectedCollectionChanged(ClipCollection? value)
    {
        NameInput = value?.Name ?? string.Empty;
        OnPropertyChanged(nameof(HasSelection));
    }

    public async Task<bool> RefreshAsync()
    {
        if (IsBusy) return false;
        IsBusy = true;
        try
        {
            await ReloadAsync(SelectedCollection?.Id).ConfigureAwait(true);
            ErrorText = string.Empty;
            return true;
        }
        catch
        {
            ErrorText = L.Get("Favorites.Failed");
            return false;
        }
        finally { IsBusy = false; }
    }

    public Task<CollectionMutationResult> CreateAsync() => MutateAsync(async () =>
    {
        var created = await _repository.CreateCollectionAsync(NameInput).ConfigureAwait(true);
        return (true, created.Id);
    });

    public Task<CollectionMutationResult> RenameAsync() => MutateAsync(async () =>
    {
        if (SelectedCollection is not { } selected) return (false, null);
        var renamed = await _repository.RenameCollectionAsync(selected.Id, NameInput).ConfigureAwait(true);
        return (renamed is not null, renamed?.Id);
    });

    public Task<CollectionMutationResult> DeleteAsync() => MutateAsync(async () =>
    {
        if (SelectedCollection is not { } selected) return (false, null);
        return (await _repository.DeleteCollectionAsync(selected.Id).ConfigureAwait(true), null);
    });

    /// <summary>
    /// Acts on the captured clip id, not the panel's current selection. A stale remove/move may
    /// not clobber a newer folder assignment; the repository also rechecks missing clips/folders.
    /// </summary>
    public Task<CollectionMutationResult> AssignAsync(string clipId, string? targetCollectionId, string? expectedCollectionId)
        => MutateAsync(async () =>
        {
            var current = await _repository.GetAsync(clipId).ConfigureAwait(true);
            if (current is null || !string.Equals(current.CollectionId, expectedCollectionId, StringComparison.Ordinal))
                return (false, targetCollectionId);
            if (targetCollectionId is not null
                && !(await _repository.GetCollectionsAsync().ConfigureAwait(true)).Any(folder => folder.Id == targetCollectionId))
                return (false, targetCollectionId);
            return (await _repository.SetCollectionAsync(clipId, targetCollectionId).ConfigureAwait(true), targetCollectionId);
        });

    private async Task<CollectionMutationResult> MutateAsync(Func<Task<(bool Applied, string? SelectedId)>> mutation)
    {
        if (IsBusy) return default;
        IsBusy = true;
        ErrorText = string.Empty;
        var committed = false;
        string? selectedId = null;
        await ImageReferenceMutationGate.Semaphore.WaitAsync().ConfigureAwait(true);
        try
        {
            var result = await mutation().ConfigureAwait(true);
            if (!result.Applied)
            {
                ErrorText = L.Get("Favorites.Expired");
                return default;
            }
            committed = true;
            selectedId = result.SelectedId;
        }
        catch (KeyNotFoundException)
        {
            ErrorText = L.Get("Favorites.Expired");
            return default;
        }
        catch
        {
            // Never reset the editor or replace its selected object on a failed CRUD operation.
            ErrorText = L.Get("Favorites.Failed");
            return default;
        }
        finally
        {
            ImageReferenceMutationGate.Semaphore.Release();
            if (!committed) IsBusy = false;
        }

        var dialogRefreshed = false;
        var consumerRefreshed = false;
        try
        {
            try
            {
                await ReloadAsync(selectedId).ConfigureAwait(true);
                dialogRefreshed = true;
            }
            catch { ErrorText = L.Get("Favorites.RefreshFailed"); }

            // A failed dialog reload must not skip invalidation of the panel/settings consumer.
            try
            {
                await _changed().ConfigureAwait(true);
                consumerRefreshed = true;
            }
            catch { ErrorText = L.Get("Favorites.RefreshFailed"); }
        }
        finally { IsBusy = false; }
        return new CollectionMutationResult(true, dialogRefreshed, consumerRefreshed);
    }

    private async Task ReloadAsync(string? selectedId)
    {
        var folders = await _repository.GetCollectionsAsync().ConfigureAwait(true);
        var input = NameInput;
        Collections.Clear();
        foreach (var folder in folders) Collections.Add(folder);
        SelectedCollection = Collections.FirstOrDefault(folder => folder.Id == selectedId);
        NameInput = input;
        OnPropertyChanged(nameof(IsEmpty));
    }
}
