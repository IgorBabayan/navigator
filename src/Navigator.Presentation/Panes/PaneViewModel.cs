using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Navigator.Core.IO;
using Navigator.Core.Monitoring;
using Navigator.Core.Navigation;
using Navigator.Core.Platform;
using Navigator.Core.Search;
using Navigator.Core.Settings;
using Navigator.Core.Sorting;
using Navigator.Presentation.Collections;
using Navigator.Presentation.Items;
using Navigator.Presentation.Services;
using Navigator.Presentation.Shell;

namespace Navigator.Presentation.Panes;

/// <summary>
/// One file browsing pane (a tab has one, or two in split view). Owns navigation history, the incremental
/// listing, sorting/grouping/filtering, selection, file system monitoring and all item commands.
/// </summary>
public sealed partial class PaneViewModel : ObservableObject, IDisposable
{
    private const int PublishIntervalMilliseconds = 250;

    private readonly PaneServices _services;
    private readonly PinnedFolders _pins;
    private readonly ILogger _logger;
    private readonly Dictionary<string, FileEntry> _entries = new(PathUtil.Comparer);
    private readonly Dictionary<string, FileItemViewModel> _itemsByPath = new(PathUtil.Comparer);
    private List<FileItemViewModel> _ordered = [];
    private CancellationTokenSource? _load;
    private DirectoryMonitor? _monitor;
    private ItemDisplayContext _displayContext;
    private Location _location;
    private bool _isLoading;
    private string? _errorText;
    private string _addressText = string.Empty;
    private bool _isEditingAddress;
    private string _filterText = string.Empty;
    private FolderLayout _layout;
    private SortOptions _sort;
    private GroupBy _groupBy;
    private double _viewportWidth = 800;
    private int _tileColumns = 1;
    private string _statusText = string.Empty;
    private string _selectionText = string.Empty;
    private string _searchText = string.Empty;
    private bool _isActive;
    private long _lastLoadMilliseconds;
    private bool _disposed;

    public PaneViewModel(PaneServices services, PinnedFolders pins, Location initial)
    {
        _services = services;
        _pins = pins;
        _logger = services.LoggerFactory.CreateLogger<PaneViewModel>();
        _location = initial;
        History = new NavigationHistory(initial);
        _displayContext = CreateDisplayContext();
        var files = services.Settings.Current.FilesAndFolders;
        _layout = files.DefaultLayout;
        _sort = new SortOptions(files.DefaultSortColumn, files.DefaultSortDirection, files.ListFoldersFirst);
        _groupBy = files.DefaultGroupBy;

        Selection.Changed += (_, _) => OnSelectionChanged();
        Home = new HomeViewModel(services, pins, (location, newTab) =>
        {
            if (newTab)
                OpenInNewTabRequested?.Invoke(this, location);
            else
                Navigate(location);
        });

        GoBackCommand = new RelayCommand(() => GoBack(), () => History.CanGoBack);
        GoForwardCommand = new RelayCommand(() => GoForward(), () => History.CanGoForward);
        GoUpCommand = new RelayCommand(GoUp, () => ParentPath is not null);
        RefreshCommand = new RelayCommand(Refresh);
        NavigateToAddressCommand = new AsyncRelayCommand(NavigateToAddressAsync);
        NavigateToBreadcrumbCommand = new RelayCommand<BreadcrumbViewModel>(NavigateToBreadcrumb);
        InitializeAddressCommands();
        SetLayoutCommand = new RelayCommand<FolderLayout>(l => Layout = l);
        SetLayoutFamilyCommand = new RelayCommand<Navigator.Core.Interaction.LayoutFamily>(SetLayoutFamily);
        SortByCommand = new RelayCommand<SortColumn>(SortBy);
        SetGroupByCommand = new RelayCommand<GroupBy>(g => GroupBy = g);
        ToggleSortDirectionCommand = new RelayCommand(() => Sort = Sort with { Direction = Sort.Direction == SortDirection.Ascending ? SortDirection.Descending : SortDirection.Ascending });
        ToggleFoldersFirstCommand = new RelayCommand(() => Sort = Sort with { FoldersFirst = !Sort.FoldersFirst });
        SearchCommand = new RelayCommand(StartSearch, () => SearchRoot is not null);
        InitializeItemCommands();
        History.Changed += (_, _) => RaiseNavigationState();
        services.TrashStatus.PropertyChanged += OnTrashStatusChanged;
    }

    /// <summary>
    /// Keeps an open trash view in step when the trash is emptied or filled elsewhere (the sidebar's "Empty trash", other
    /// apps). Only a mismatch between the view and the new state reloads, so the view's own actions never load twice.
    /// </summary>
    private void OnTrashStatusChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        // A load in progress already reads the current trash.
        if (!IsTrash || _disposed || _isLoading || e.PropertyName != nameof(TrashStatus.HasItems) || _services.TrashStatus.HasItems is not { } hasItems)
            return;
        if (hasItems != (_ordered.Count > 0))
            Refresh();
    }

    public NavigationHistory History { get; }

    public ItemSelection Selection { get; } = new();

    public HomeViewModel Home { get; }

    /// <summary>Rows bound to the virtualized list: FileItemViewModel, GroupHeaderViewModel or TileRowViewModel.</summary>
    public RangeObservableCollection<object> Rows { get; } = [];

    public ObservableCollection<BreadcrumbViewModel> Breadcrumbs { get; } = [];

    /// <summary>Items in display order (what selection and keyboard navigation operate on).</summary>
    public IReadOnlyList<FileItemViewModel> Items => _ordered;

    public Location Location
    {
        get => _location;
        private set
        {
            if (SetProperty(ref _location, value))
            {
                OnPropertyChanged(nameof(IsHome));
                OnPropertyChanged(nameof(IsTrash));
                OnPropertyChanged(nameof(IsSearch));
                OnPropertyChanged(nameof(IsFolder));
                OnPropertyChanged(nameof(IsRemote));
                OnPropertyChanged(nameof(IsArchive));
                OnPropertyChanged(nameof(CanCreateFolders));
                OnPropertyChanged(nameof(IsBrowsingList));
                OnPropertyChanged(nameof(Title));
                OnPropertyChanged(nameof(CurrentDirectory));
                OnPropertyChanged(nameof(CanCreateItems));
            }
        }
    }

    public bool IsHome => _location.Kind == LocationKind.Home;

    public bool IsTrash => _location.Kind == LocationKind.Trash;

    public bool IsSearch => _location.Kind == LocationKind.Search;

    public bool IsFolder => _location.Kind == LocationKind.Folder;

    public bool IsBrowsingList => !IsHome;

    /// <summary>Folder in which new items are created and pasted (null for Home/Trash/Tag views).</summary>
    public string? CurrentDirectory => IsFolder ? _location.Path : null;

    /// <summary>Folder that receives items dropped on the pane's empty area: a local folder or a server folder (upload).</summary>
    public string? DropDestination => IsFolder || IsWritableRemote ? _location.Path : null;

    public bool CanCreateItems => IsFolder;

    /// <summary>The "New" menu is available: local folders, and server folders (new folder only).</summary>
    public bool CanCreateFolders => IsFolder || IsWritableRemote;

    public string? ParentPath => _location.Path is not { } path ? null
        : IsFolder ? Path.GetDirectoryName(path) ?? _services.Remote.TryGetRemoteParent(path)
        : IsRemote ? RemoteUri.GetParent(path) ?? RemoteFileService.TryGetLocalParent(path)
        : IsSearch ? path
        : null;

    public string Title => _location.Kind switch
    {
        LocationKind.Home => _services.Localizer["Location.Home"],
        LocationKind.Trash => _services.Localizer[OperatingSystem.IsWindows() ? "Location.RecycleBin" : "Location.Trash"],
        LocationKind.Search => _services.Localizer.Format("Location.SearchResults", _location.Query),
        LocationKind.Tag => _services.Settings.Current.Tags.FirstOrDefault(t => t.Id == _location.Query)?.Name ?? _services.Localizer["Location.Tag"],
        LocationKind.Remote => _services.Remote.TryGetDisplayName(_location.Path!) ?? RemoteUri.GetName(_location.Path!),
        LocationKind.Library => LibraryTitle,
        LocationKind.Gallery => _services.Localizer["Location.Gallery"],
        _ => FolderDisplayName(_location.Path!),
    };

    public bool IsActive
    {
        get => _isActive;
        set => SetProperty(ref _isActive, value);
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set => SetProperty(ref _isLoading, value);
    }

    public string? ErrorText
    {
        get => _errorText;
        private set
        {
            if (SetProperty(ref _errorText, value))
                OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => _errorText is not null;

    public bool IsEmpty => !IsLoading && !HasError && !IsHome && _ordered.Count == 0;

    public string EmptyText => IsSearch ? _services.Localizer["Pane.NoSearchResults"] : _filterText.Length > 0 ? _services.Localizer["Pane.NoFilterMatches"] : _services.Localizer["Pane.EmptyFolder"];

    public string AddressText
    {
        get => _addressText;
        set
        {
            if (SetProperty(ref _addressText, value) && _isEditingAddress && !_suppressAddressSuggestions)
                ScheduleAddressSuggestions();
        }
    }

    public bool IsEditingAddress
    {
        get => _isEditingAddress;
        set
        {
            if (!SetProperty(ref _isEditingAddress, value))
                return;
            if (value)
                SetAddressTextSilently(_location.Path ?? string.Empty);
            else
                CloseAddressDropDown();
        }
    }

    /// <summary>
    /// Search box text. Clearing it while search results are shown leaves the search and returns to the folder
    /// that was searched (like Files/Explorer); typing alone never starts a search — Enter does.
    /// </summary>
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value) && IsSearch && string.IsNullOrWhiteSpace(value))
                ExitSearch();
        }
    }

    public string FilterText
    {
        get => _filterText;
        set
        {
            if (SetProperty(ref _filterText, value))
                ApplyView();
        }
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string SelectionText
    {
        get => _selectionText;
        private set => SetProperty(ref _selectionText, value);
    }

    /// <summary>Last directory listing time in milliseconds (performance overlay).</summary>
    public long LastLoadMilliseconds
    {
        get => _lastLoadMilliseconds;
        private set => SetProperty(ref _lastLoadMilliseconds, value);
    }

    public event EventHandler<Location>? OpenInNewTabRequested;

    public event EventHandler? Navigated;

    public IRelayCommand GoBackCommand { get; }

    public IRelayCommand GoForwardCommand { get; }

    public IRelayCommand GoUpCommand { get; }

    public IRelayCommand RefreshCommand { get; }

    public IAsyncRelayCommand NavigateToAddressCommand { get; }

    public IRelayCommand<BreadcrumbViewModel> NavigateToBreadcrumbCommand { get; }

    public IRelayCommand<FolderLayout> SetLayoutCommand { get; }

    /// <summary>The layout flyout's buttons (see <see cref="SetLayoutFamily"/>).</summary>
    public IRelayCommand<Navigator.Core.Interaction.LayoutFamily> SetLayoutFamilyCommand { get; }

    public IRelayCommand<SortColumn> SortByCommand { get; }

    public IRelayCommand<GroupBy> SetGroupByCommand { get; }

    public IRelayCommand ToggleSortDirectionCommand { get; }

    public IRelayCommand ToggleFoldersFirstCommand { get; }

    public IRelayCommand SearchCommand { get; }

    private string? SearchRoot => _location.Kind switch
    {
        LocationKind.Folder => _location.Path,
        LocationKind.Search => _location.Path,
        LocationKind.Home => _services.Platform.HomeDirectory,
        _ => null,
    };

    /// <summary>Starts (or restarts) the pane after creation or session restore.</summary>
    public void Start() => ApplyLocation(countVisit: false);

    public void Navigate(Location location)
    {
        ArgumentNullException.ThrowIfNull(location);
        // A plugin address that stands for a local folder (network share) opens that folder, so history only holds it.
        if (location.IsRemote && _services.Remote.TryMapToLocal(location.Path!) is { } local)
            location = Location.Folder(local);

        if (location.IsFolder && _services.Settings.Current.General.OpenFoldersInNewTab && !IsHome && !location.Equals(_location))
        {
            OpenInNewTabRequested?.Invoke(this, location);
            return;
        }

        if (!History.Navigate(location))
        {
            Refresh();
            return;
        }

        ApplyLocation();
    }

    public bool GoBack(int steps = 1)
    {
        if (History.GoBack(steps) is null)
            return false;
        ApplyLocation();
        return true;
    }

    public bool GoForward(int steps = 1)
    {
        if (History.GoForward(steps) is null)
            return false;
        ApplyLocation();
        return true;
    }

    public void GoUp()
    {
        if (ParentPath is { } parent)
        {
            var child = _location.Path;
            Navigate(Location.FromPath(parent));
            if (child is not null)
                _reselectAfterLoad = [child];
        }
    }

    public void Refresh()
    {
        var keep = Selection.SelectedItems.Select(i => i.FullPath).ToList();
        _reselectAfterLoad = keep;
        _nextDecorationReason = Navigator.Plugins.FolderDecorationReason.Refresh;
        ApplyLocation();
    }

    private List<string>? _reselectAfterLoad;

    /// <summary>The folder whose complete listing is in <see cref="_entries"/> (kept current by the monitor).</summary>
    private (string Path, EnumerationFilter Filter)? _listingToCache;

    /// <param name="countVisit">Opening a folder counts toward Frequent folders; restoring a session does not.</param>
    private void ApplyLocation(bool countVisit = true)
    {
        CancelLoad();
        StopMonitoring();
        RememberListing();
        // The folder being left: in the column layout its listing becomes the column next to the new one.
        var previousFolder = IsFolder ? _location.Path : null;
        var previousItems = _sortedAll;
        var leaving = _location.Path;
        Location = History.Current;
        // A new item still waiting to be named belongs to the folder being left (a refresh keeps it).
        if (!string.Equals(leaving, _location.Path, StringComparison.Ordinal))
        {
            _renameWhenListed = null;
            _library = null;
            if (countVisit && IsFolder && _services.Settings.Current.General.ShowFrequentFolders)
                _services.Frequent.Record(_location.Path!);
        }
        IsEditingAddress = false;
        ErrorText = null;
        FilterText = string.Empty;
        SyncSearchText();
        _entries.Clear();
        _itemsByPath.Clear();
        // The sorted list belongs to the previous location: keeping it made the next view (e.g. Recycle Bin) show stale items.
        _sortedAll = [];
        _ordered = [];
        Selection.SetItems([]);
        Rows.ReplaceAll([]);
        UpdateBreadcrumbs();
        ResetDecorations();
        LoadViewPreferences();
        UpdateTrailColumns(previousFolder, previousItems);
        RaiseNavigationState();
        Navigated?.Invoke(this, EventArgs.Empty);

        var load = new CancellationTokenSource();
        _load = load;
        _ = RunLoadAsync(load.Token);
    }

    private async Task RunLoadAsync(CancellationToken token)
    {
        IsLoading = true;
        OnPropertyChanged(nameof(IsEmpty));
        var stopwatch = Stopwatch.StartNew();
        try
        {
            switch (_location.Kind)
            {
                case LocationKind.Home:
                    await Home.LoadAsync(token).ConfigureAwait(true);
                    break;
                case LocationKind.Folder:
                    await LoadFolderAsync(_location.Path!, token).ConfigureAwait(true);
                    break;
                case LocationKind.Trash:
                    await LoadTrashAsync(token).ConfigureAwait(true);
                    break;
                case LocationKind.Search:
                    await RunSearchAsync(token).ConfigureAwait(true);
                    break;
                case LocationKind.Tag:
                    await LoadTagAsync(_location.Query!, token).ConfigureAwait(true);
                    break;
                case LocationKind.Remote:
                    await LoadRemoteAsync(_location.Path!, token).ConfigureAwait(true);
                    break;
                case LocationKind.Library:
                    await LoadLibraryAsync(_location.Path!, token).ConfigureAwait(true);
                    break;
                case LocationKind.Gallery:
                    await LoadGalleryAsync(token).ConfigureAwait(true);
                    break;
            }

            LastLoadMilliseconds = stopwatch.ElapsedMilliseconds;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (DirectoryEnumerationException ex)
        {
            ErrorText = ex.Kind switch
            {
                EnumerationErrorKind.AccessDenied => _services.Localizer["Error.AccessDenied"],
                EnumerationErrorKind.NotFound => _services.Localizer["Error.FolderNotFound"],
                EnumerationErrorKind.DeviceNotReady => _services.Localizer["Error.DeviceNotReady"],
                EnumerationErrorKind.NotADirectory => _services.Localizer["Error.NotAFolder"],
                _ => ex.InnerException?.Message ?? ex.Message,
            };
        }
        catch (Navigator.Plugins.RemoteFileSystemException ex)
        {
            ErrorText = RemoteErrorText(ex);
        }
        catch (NoRemoteFileSystemException ex)
        {
            ErrorText = _services.Localizer.Format("Remote.NoPlugin", ex.Scheme);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Loading a location failed");
            ErrorText = ex.Message;
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                IsLoading = false;
                OnPropertyChanged(nameof(IsEmpty));
                OnPropertyChanged(nameof(EmptyText));
            }
        }
    }

    private async Task LoadFolderAsync(string path, CancellationToken token)
    {
        _displayContext = CreateDisplayContext();
        var filter = CurrentFilter();

        if (_services.DirectoryCache.TryGet(path, filter) is { } cached)
        {
            await RevalidateCachedListingAsync(path, filter, cached, token).ConfigureAwait(true);
        }
        else
        {
            var lastPublish = 0L;
            var first = true;
            await foreach (var batch in DirectoryEnumerator.EnumerateBatchesAsync(path, filter, token).ConfigureAwait(true))
            {
                foreach (var entry in batch)
                    _entries[entry.FullPath] = entry;
                var now = Environment.TickCount64;
                if (first || now - lastPublish >= PublishIntervalMilliseconds)
                {
                    await PublishAsync(token).ConfigureAwait(true);
                    first = false;
                    lastPublish = Environment.TickCount64;
                }
            }

            await PublishAsync(token).ConfigureAwait(true);
        }

        _services.DirectoryCache.Store(path, filter, _entries.Values);
        _listingToCache = (path, filter);
        StartMonitoring(path);
        ScheduleFolderSizes(token);
        StartDecorations(_nextDecorationReason);
    }

    /// <summary>
    /// Settings → Performance → "Recently visited folders kept in memory": the cached listing is shown at once, then
    /// the folder is enumerated again. Unchanged entries keep their instances (and so their item view models,
    /// thumbnails and selection); the rows are rebuilt only when something was added, removed or changed.
    /// </summary>
    private async Task RevalidateCachedListingAsync(string path, EnumerationFilter filter, FileEntry[] cached, CancellationToken token)
    {
        foreach (var entry in cached)
            _entries[entry.FullPath] = entry;
        await PublishAsync(token).ConfigureAwait(true);

        var fresh = new Dictionary<string, FileEntry>(cached.Length, PathUtil.Comparer);
        var changed = false;
        try
        {
            await foreach (var batch in DirectoryEnumerator.EnumerateBatchesAsync(path, filter, token).ConfigureAwait(true))
            {
                foreach (var entry in batch)
                {
                    if (_entries.TryGetValue(entry.FullPath, out var known) && known.IsEquivalentTo(entry))
                    {
                        fresh[entry.FullPath] = known;
                    }
                    else
                    {
                        fresh[entry.FullPath] = entry;
                        changed = true;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is DirectoryEnumerationException or IOException or UnauthorizedAccessException)
        {
            // The folder is gone or no longer readable: drop the stale items before the error is shown.
            _services.DirectoryCache.Invalidate(path);
            _entries.Clear();
            ApplySorted([]);
            throw;
        }

        if (!changed && fresh.Count == _entries.Count)
            return;
        _entries.Clear();
        foreach (var pair in fresh)
            _entries[pair.Key] = pair.Value;
        await PublishAsync(token).ConfigureAwait(true);
    }

    /// <summary>Puts the listing being left into the shared cache, including changes applied by the monitor since loading.</summary>
    private void RememberListing()
    {
        if (_listingToCache is { } listing)
            _services.DirectoryCache.Store(listing.Path, listing.Filter, _entries.Values);
        _listingToCache = null;
    }

    private async Task LoadTrashAsync(CancellationToken token)
    {
        var context = CreateDisplayContext();
        _displayContext = context;
        var comparer = new FileEntryComparer(_sort);
        var items = await _services.Trash.ListAsync(token).ConfigureAwait(true);

        // Building and sorting the models can be large for a full bin: keep it off the UI thread.
        var models = await Task.Run(() => BuildTrashModels(items, context, comparer), token).ConfigureAwait(true);
        token.ThrowIfCancellationRequested();

        foreach (var model in models)
        {
            _entries[model.FullPath] = model.Entry;
            _itemsByPath[model.FullPath] = model;
        }

        _sortedAll = models;
        ApplyView();
    }

    private static List<FileItemViewModel> BuildTrashModels(IReadOnlyList<TrashItem> items, ItemDisplayContext context, FileEntryComparer comparer)
    {
        var models = new List<FileItemViewModel>(items.Count);
        foreach (var item in items)
        {
            var deleted = item.DeletedAt?.UtcDateTime ?? DateTime.MinValue;
            var entry = new FileEntry(item.Name, item.StoragePath, item.IsDirectory, Math.Max(0, item.Length), deleted, deleted, FileAttributes.Normal);
            models.Add(new FileItemViewModel(entry, context, item));
        }

        models.Sort((a, b) => comparer.Compare(a.Entry, b.Entry));
        return models;
    }

    private async Task LoadTagAsync(string tagId, CancellationToken token)
    {
        _displayContext = CreateDisplayContext();
        var entries = await Task.Run(() => _services.Tags.FindByTag(tagId)
            .Select(p => Directory.Exists(p) ? FileEntry.FromInfo(new DirectoryInfo(p)) : File.Exists(p) ? FileEntry.FromInfo(new FileInfo(p)) : null)
            .Where(e => e is not null)
            .Select(e => e!)
            .ToList(), token).ConfigureAwait(true);
        foreach (var entry in entries)
            _entries[entry.FullPath] = entry;
        await PublishAsync(token).ConfigureAwait(true);
    }

    /// <summary>
    /// Runs the search of the location's query: words and Explorer-style filters (<see cref="SearchSyntax"/>). With
    /// "search file contents" on, items match by name or by contents, as in Explorer.
    /// </summary>
    private async Task RunSearchAsync(CancellationToken token)
    {
        _displayContext = CreateDisplayContext();
        var settings = _services.Settings.Current;
        var query = BuildSearchQuery(_location.Path!, _location.Query, settings, DateTime.Now);

        var lastPublish = 0L;
        await foreach (var batch in SearchAsync(query, token).ConfigureAwait(true))
        {
            foreach (var entry in batch)
                _entries[entry.FullPath] = entry;
            if (Environment.TickCount64 - lastPublish >= PublishIntervalMilliseconds)
            {
                await PublishAsync(token).ConfigureAwait(true);
                lastPublish = Environment.TickCount64;
            }
        }

        await PublishAsync(token).ConfigureAwait(true);
    }

    /// <summary>The engine query for a search text in <paramref name="root"/> under the current settings.</summary>
    internal static SearchQuery BuildSearchQuery(string root, string? text, AppSettings settings, DateTime nowLocal)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var parsed = SearchSyntax.Parse(text, nowLocal, ItemCategories.ExtensionsForSearchKind);
        var query = new SearchQuery
        {
            Root = root,
            Recursive = settings.Search.IncludeSubfolders,
            IncludeHidden = settings.FilesAndFolders.ShowHiddenItems,
            MaxResults = settings.Search.MaxResults,
        };
        return SearchSyntax.Apply(parsed, query, settings.Search.SearchFileContents);
    }

    /// <summary>Sorts a snapshot off the UI thread, then swaps the rows in with one notification.</summary>
    private async Task PublishAsync(CancellationToken token)
    {
        var snapshot = _entries.Values.ToArray();
        var sort = _sort;
        var sorted = await Task.Run(() =>
        {
            var list = new List<FileEntry>(snapshot);
            EntrySorter.Sort(list, sort);
            return list;
        }, token).ConfigureAwait(true);

        token.ThrowIfCancellationRequested();
        ApplySorted(sorted);
    }

    private void StartSearch()
    {
        var text = SearchText.Trim();
        if (text.Length == 0 || SearchRoot is not { } root)
            return;

        var history = _services.Settings.Current.Search;
        if (history.KeepHistory)
        {
            _services.Settings.Update("search", s =>
            {
                s.Search.History.RemoveAll(h => string.Equals(h, text, StringComparison.OrdinalIgnoreCase));
                s.Search.History.Insert(0, text);
            });
        }

        Navigate(Location.Search(root, text));
    }

    /// <summary>
    /// Returns from search results to the searched folder. When that folder is the previous history entry
    /// (the usual case) this is a Back step, so history doesn't grow a duplicate entry and the cached listing is reused.
    /// Never opens a new tab, whatever "open folders in new tab" says: the user is leaving a view, not opening a folder.
    /// </summary>
    private void ExitSearch()
    {
        if (_location.Path is not { } root)
            return;

        var folder = Location.Folder(root);
        if (History.CanGoBack && folder.Equals(History.BackEntries.First()))
        {
            GoBack();
            return;
        }

        if (History.Navigate(folder))
            ApplyLocation();
    }

    /// <summary>
    /// A crumb with a path navigates there. Home, Trash and Tag views have a single path-less crumb: clicking it
    /// switches the omnibar to the editable address box instead of navigating to an empty path.
    /// </summary>
    private void NavigateToBreadcrumb(BreadcrumbViewModel? crumb)
    {
        if (crumb is null)
            return;
        if (string.IsNullOrEmpty(crumb.Path))
            IsEditingAddress = true;
        else
            Navigate(Location.FromPath(crumb.Path));
    }

    /// <summary>
    /// Keeps the search box in step with the location: Back/Forward into results shows their query, leaving them
    /// clears it. Written to the field directly so the change can't re-enter <see cref="ExitSearch"/>.
    /// </summary>
    private void SyncSearchText()
    {
        var text = IsSearch ? _location.Query ?? string.Empty : string.Empty;
        if (string.Equals(_searchText, text, StringComparison.Ordinal))
            return;
        _searchText = text;
        OnPropertyChanged(nameof(SearchText));
    }

    private void UpdateBreadcrumbs()
    {
        Breadcrumbs.Clear();
        if (_location.Kind is LocationKind.Folder or LocationKind.Search && _location.Path is { } path)
        {
            AddLocalCrumbs(path, lastIsCurrent: !IsSearch);
            if (IsSearch)
                Breadcrumbs.Add(new BreadcrumbViewModel(Title, path, isLast: true));
        }
        else if (_location.Kind == LocationKind.Remote && _location.Path is { } remote)
        {
            var segments = RemoteUri.GetSegments(remote);

            // Inside an archive the trail starts with the folders holding it: "C: › Downloads › photos.zip › 2024".
            if (segments.Count > 0 && RemoteFileService.TryGetLocalParent(segments[0].Address) is { } archiveFolder)
                AddLocalCrumbs(archiveFolder, lastIsCurrent: false);
            for (var i = 0; i < segments.Count; i++)
                Breadcrumbs.Add(new BreadcrumbViewModel(_services.Remote.TryGetDisplayName(segments[i].Address) ?? segments[i].Name, segments[i].Address, i == segments.Count - 1));
        }
        else
        {
            Breadcrumbs.Add(new BreadcrumbViewModel(Title, string.Empty, isLast: true));
        }
    }

    /// <summary>One crumb per folder of a local path; each lists its subfolders.</summary>
    private void AddLocalCrumbs(string path, bool lastIsCurrent)
    {
        var segments = PathUtil.GetSegments(path);
        for (var i = 0; i < segments.Count; i++)
        {
            var name = i == 0 && segments[i].Name == "/" ? _services.Localizer["Drive.FileSystem"]
                : i == 0 && OperatingSystem.IsWindows() && IsDriveRoot(segments[i].FullPath) ? DriveCrumbName(segments[i].FullPath)
                : FolderDisplayName(segments[i].FullPath, segments[i].Name);
            var following = i + 1 < segments.Count ? segments[i + 1].FullPath : null;
            Breadcrumbs.Add(new BreadcrumbViewModel(name, segments[i].FullPath, lastIsCurrent && i == segments.Count - 1, canExpand: true, following));
        }
    }

    /// <summary>Explorer-style names of drive roots ("Windows (C:)"), shared by every pane; read once per drive.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, VolumeInfo> DriveFacts = new(StringComparer.OrdinalIgnoreCase);

    private static bool IsDriveRoot(string path)
        => path.Length is 2 or 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && (path.Length == 2 || path[2] is '\\' or '/');

    /// <summary>
    /// "Label (C:)", or the drive type for unlabeled drives ("Local Disk (C:)"). A local disk's label is read right away
    /// (no I/O beyond the volume header); network and optical drives can stall, so theirs is read in the background and
    /// the breadcrumb is refreshed when it arrives.
    /// </summary>
    private string DriveCrumbName(string root)
    {
        var letter = root[..2].ToUpperInvariant();
        if (DriveFacts.TryGetValue(letter, out var known))
            return HomeViewModel.WindowsVolumeName(known, _services.Localizer);

        DriveType type;
        try
        {
            type = new DriveInfo(letter).DriveType;
        }
        catch (ArgumentException)
        {
            return letter;
        }

        var kind = type switch
        {
            DriveType.Network => VolumeKind.Network,
            DriveType.CDRom => VolumeKind.Optical,
            DriveType.Removable => VolumeKind.Removable,
            DriveType.Ram => VolumeKind.Ram,
            _ => VolumeKind.Fixed,
        };
        if (kind is VolumeKind.Fixed or VolumeKind.Ram)
        {
            var facts = ReadDriveFacts(letter, kind);
            DriveFacts[letter] = facts;
            return HomeViewModel.WindowsVolumeName(facts, _services.Localizer);
        }

        var shownFor = _location;
        _ = Task.Run(() =>
        {
            DriveFacts[letter] = ReadDriveFacts(letter, kind);
            _services.Dispatcher.Post(() =>
            {
                if (shownFor.Equals(_location))
                    UpdateBreadcrumbs();
            });
        });
        return HomeViewModel.WindowsVolumeName(new VolumeInfo(letter, string.Empty, kind, string.Empty, 0, 0, false), _services.Localizer);
    }

    private static VolumeInfo ReadDriveFacts(string letter, VolumeKind kind)
    {
        var label = string.Empty;
        try
        {
            var drive = new DriveInfo(letter);
            if (drive.IsReady)
                label = drive.VolumeLabel;
        }
        catch (Exception unreadable) when (unreadable is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // An unreadable label falls back to the drive type's name.
        }

        return new VolumeInfo(letter, label, kind, string.Empty, 0, 0, true);
    }

    private string FolderDisplayName(string path, string? fallback = null)
    {
        if (_pins.KnownFolderFor(path) is { } known)
            return _services.Localizer["KnownFolder." + known];
        var name = Path.GetFileName(PathUtil.TrimTrailingSeparator(path));
        return string.IsNullOrEmpty(name) ? fallback ?? path : name;
    }

    private EnumerationFilter CurrentFilter()
    {
        var files = _services.Settings.Current.FilesAndFolders;
        return new EnumerationFilter(files.ShowHiddenItems, files.ShowProtectedSystemItems, files.ShowDotFiles || files.ShowHiddenItems);
    }

    private ItemDisplayContext CreateDisplayContext()
        => new(_services.Localizer, _services.Settings.Current.FilesAndFolders.ShowFileExtensions,
            _services.Settings.Current.FilesAndFolders.UseSystemIcons ? _services.SystemIcons : null)
        {
            ColorEncryptedAndCompressed = _services.Settings.Current.FilesAndFolders.ShowEncryptedOrCompressedInColor,
        };

    private void RaiseNavigationState()
    {
        GoBackCommand.NotifyCanExecuteChanged();
        GoForwardCommand.NotifyCanExecuteChanged();
        GoUpCommand.NotifyCanExecuteChanged();
        SearchCommand.NotifyCanExecuteChanged();
        _saveSearchCommand?.NotifyCanExecuteChanged();
        CopyAddressCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ParentPath));
    }

    private void CancelLoad()
    {
        var load = _load;
        _load = null;
        if (load is null)
            return;
        load.Cancel();
        load.Dispose();
    }

    private void StartMonitoring(string path)
    {
        StopMonitoring();
        try
        {
            _monitor = new DirectoryMonitor(path, batch => _services.Dispatcher.Post(() => ApplyChanges(batch)));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // e.g. inotify watch limit reached: the folder still works, it just will not auto-refresh.
            _logger.LogInformation(ex, "Change monitoring unavailable for a folder");
        }
    }

    private void StopMonitoring()
    {
        _monitor?.Dispose();
        _monitor = null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _services.TrashStatus.PropertyChanged -= OnTrashStatusChanged;
        CancelDecorations();
        DetachDecorations();
        CancelLoad();
        CancelAddressSuggestions();
        StopMonitoring();
        RememberListing();
        ClearTrailColumns();
        _remoteWork.Cancel();
        _remoteWork.Dispose();
        foreach (var item in _ordered)
            item.CancelThumbnail();
    }
}
