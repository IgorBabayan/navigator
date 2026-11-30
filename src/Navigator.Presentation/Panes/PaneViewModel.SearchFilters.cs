using CommunityToolkit.Mvvm.Input;
using Navigator.Core.Search;
using Navigator.Core.Settings;
using Navigator.Presentation.Menus;
using Navigator.Presentation.Services;

namespace Navigator.Presentation.Panes;

/// <summary>The search box's filter menu (Kind, Date modified, Size) and saved searches.</summary>
public sealed partial class PaneViewModel
{
    private IRelayCommand<string>? _applySearchFilterCommand;
    private IRelayCommand? _clearSearchFiltersCommand;
    // Concrete type (CA1859): RaiseNavigationState calls NotifyCanExecuteChanged on every navigation, non-virtually.
    private AsyncRelayCommand? _saveSearchCommand;

    /// <summary>Sets one filter of the search ("kind:folder"; "kind:" removes it) and runs the search.</summary>
    public IRelayCommand<string> ApplySearchFilterCommand => _applySearchFilterCommand ??= new RelayCommand<string>(ApplySearchFilter);

    /// <summary>Removes every filter from the search text, keeping the words.</summary>
    public IRelayCommand ClearSearchFiltersCommand => _clearSearchFiltersCommand ??= new RelayCommand(ClearSearchFilters);

    /// <summary>Keeps the search shown in the sidebar's "Saved searches".</summary>
    public IAsyncRelayCommand SaveSearchCommand => _saveSearchCommand ??= new AsyncRelayCommand(SaveSearchAsync, () => IsSearch);

    /// <summary>The menu of the filter button in the search box.</summary>
    public PaneMenu CreateSearchFilterMenu()
    {
        var commands = new SearchFilterCommands(ApplySearchFilterCommand, ClearSearchFiltersCommand, SaveSearchCommand);
        return new PaneMenu(SearchFilterMenu.Build(_services.Localizer, SearchText, commands, IsSearch), new CancellationTokenSource(), shell: null);
    }

    private void ApplySearchFilter(string? filter)
    {
        var colon = filter?.IndexOf(':', StringComparison.Ordinal) ?? -1;
        if (colon <= 0)
            return;
        SearchText = SearchSyntax.SetFilter(SearchText, filter![..colon], filter[(colon + 1)..]);
        RunSearchText();
    }

    private void ClearSearchFilters()
    {
        SearchText = SearchSyntax.ClearFilters(SearchText);
        RunSearchText();
    }

    /// <summary>
    /// After a filter change: searches with the new text. An empty text leaves search results through the
    /// <see cref="SearchText"/> setter (back to the folder), so nothing more is needed then.
    /// </summary>
    private void RunSearchText()
    {
        if (SearchText.Trim().Length > 0)
            StartSearch();
    }

    private async Task SaveSearchAsync()
    {
        if (!IsSearch || _location.Path is not { } root || _location.Query is not { Length: > 0 } query)
            return;

        var localizer = _services.Localizer;
        var name = await _services.Dialogs.PromptTextAsync(new TextInputRequest(localizer["Command.SaveSearch"], localizer["Dialog.NameLabel"], query,
            localizer["Dialog.Ok"], value => value.Trim().Length == 0 ? localizer["Validation.Empty"] : null)).ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(name))
            return;

        _services.Settings.Update("savedSearches", s => SaveSearch(s.Search, name.Trim(), root, query));
    }

    /// <summary>Adds a saved search; saving the same folder and query again renames it instead of adding a duplicate.</summary>
    internal static void SaveSearch(SearchSettings search, string name, string root, string query)
    {
        ArgumentNullException.ThrowIfNull(search);
        var existing = search.Saved.Find(s => Core.IO.PathUtil.AreEqual(s.Root, root) && string.Equals(s.Query, query, StringComparison.Ordinal));
        if (existing is not null)
        {
            existing.Name = name;
            return;
        }

        search.Saved.Add(new SavedSearch { Name = name, Root = root, Query = query });
        if (search.Saved.Count > SearchSettings.MaxSaved)
            search.Saved.RemoveRange(0, search.Saved.Count - SearchSettings.MaxSaved);
    }
}
