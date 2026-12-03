using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Navigator.Core.IO;
using Navigator.Core.Libraries;
using Navigator.Core.Navigation;
using Navigator.Core.Operations;
using Navigator.Core.Platform;
using Navigator.Core.Settings;
using Navigator.Plugins;
using Navigator.Presentation.Panes;
using Navigator.Presentation.Services;

namespace Navigator.Presentation.Shell;

/// <summary>A plugin action on a sidebar section header or in an entry's context menu.</summary>
public sealed class SidebarCommandViewModel(string title, string iconKey, bool isDestructive, IAsyncRelayCommand command, string? id = null)
{
    /// <summary>Well-known action id (<see cref="SidebarCommandIds"/>), or null for a plugin's own action.</summary>
    public string? Id { get; } = id;

    public string Title { get; } = title;

    public string IconKey { get; } = iconKey;

    public bool IsDestructive { get; } = isDestructive;

    public IAsyncRelayCommand Command { get; } = command;
}

/// <summary>Ids of entry actions the sidebar also shows outside the context menu.</summary>
public static class SidebarCommandIds
{
    /// <summary>"Eject": a drive row also shows it as a button at its end (as Finder does for removable media).</summary>
    public const string Eject = "eject";
}

public sealed class SidebarItemViewModel(string name, string iconKey, Location location, string? detail = null, string? color = null, string? systemIconKey = null, bool isPinned = false) : ObservableObject
{
    private bool _isSelected;

    public string Name { get; } = name;

    /// <summary>Navigator's own icon; also the fallback while (or where) the OS icon is unavailable.</summary>
    public string IconKey { get; } = iconKey;

    private string? _systemIconKey = systemIconKey;

    /// <summary>OS-drawn icon (<see cref="SystemIconKey"/>), or null to always use <see cref="IconKey"/>. Changes for the trash (empty/full).</summary>
    public string? SystemIconKey
    {
        get => _systemIconKey;
        set => SetProperty(ref _systemIconKey, value);
    }

    public Location Location { get; } = location;

    public string? Detail { get; } = detail;

    /// <summary>Path, plus the detail line (e.g. free space of a drive) when there is one.</summary>
    public string? ToolTip { get; } = detail is null ? location.Path : location.Path is null ? detail : location.Path + Environment.NewLine + detail;

    /// <summary>Tag color ("#RRGGBB") for tag entries.</summary>
    public string? Color { get; } = color;

    public bool IsTag => Color is not null;

    /// <summary>A pinned folder (quick access): offers move up/down and unpin.</summary>
    public bool IsPinned { get; } = isPinned;

    public string? Path => Location.Path;

    /// <summary>The Recycle Bin / Trash entry: its context menu starts with "Empty trash".</summary>
    public bool IsTrash => Location.Kind == LocationKind.Trash;

    private readonly IReadOnlyList<SidebarCommandViewModel> _commands = [];

    /// <summary>Context menu actions contributed by a plugin (e.g. "Edit…", "Remove" for a saved server) or a drive's actions.</summary>
    public IReadOnlyList<SidebarCommandViewModel> Commands
    {
        get => _commands;
        init
        {
            _commands = value ?? [];
            // Resolved once here, not on every binding read: the row's eject button binds to it.
            EjectCommand = FindCommand(_commands, SidebarCommandIds.Eject);
        }
    }

    /// <summary>The "Eject" action of a removable drive or mounted image, shown as a button on the drive's row; null otherwise.</summary>
    public IAsyncRelayCommand? EjectCommand { get; private init; }

    public bool CanEject => EjectCommand is not null;

    private static IAsyncRelayCommand? FindCommand(IReadOnlyList<SidebarCommandViewModel> commands, string id)
    {
        for (var i = 0; i < commands.Count; i++)
        {
            if (commands[i].Id == id)
                return commands[i].Command;
        }

        return null;
    }

    public bool HasCommands => Commands.Count > 0;

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class SidebarSectionViewModel(string id, string title, string iconKey, string? systemIconKey = null) : ObservableObject
{
    private bool _isExpanded = true;

    public string Id { get; } = id;

    public string Title { get; } = title;

    /// <summary>Navigator's own section icon; the fallback for <see cref="SystemIconKey"/>.</summary>
    public string IconKey { get; } = iconKey;

    /// <summary>OS-drawn section icon where the OS has a matching one (e.g. "This PC" for drives).</summary>
    public string? SystemIconKey { get; } = systemIconKey;

    public ObservableCollection<SidebarItemViewModel> Items { get; } = [];

    /// <summary>Rows of a section shown as a folder tree (Drives: every drive expands like Explorer's "This PC"); null for flat sections.</summary>
    public FolderTreeRows? TreeRows { get; init; }

    /// <summary>What the section lists: its tree rows, or its entries.</summary>
    public System.Collections.IEnumerable Rows => TreeRows ?? (System.Collections.IEnumerable)Items;

    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
    }

    public bool IsReorderable => Id == "pinned";

    /// <summary>Header buttons contributed by a plugin (e.g. "Add connection").</summary>
    public IReadOnlyList<SidebarCommandViewModel> Commands { get; init; } = [];

    public bool HasCommands => Commands.Count > 0;

    /// <summary>The plugin section this view model shows, or null for Navigator's own sections.</summary>
    internal IPluginSidebarSection? Source { get; init; }
}

/// <summary>
/// Navigation sidebar: Home, pinned folders, drives (a folder tree: each drive expands), plugin sections (Network, Cloud,
/// SSH, FTP…), tags, trash. Shared look, per-window instance. Plugin entries are fetched off the UI thread and each
/// section refreshes on its own.
/// </summary>
public sealed class SidebarViewModel : ObservableObject, IDisposable
{
    private const string DrivesSectionId = "drives";
    private const string SavedSearchesSectionId = "searches";
    private const string LibrariesSectionId = "libraries";

    private readonly PaneServices _services;
    private readonly PinnedFolders _pins;
    private readonly List<IPluginSidebarSection> _subscribedSections = [];
    private readonly HashSet<IPluginSidebarSection> _pendingSectionReloads = [];
    private double _width;
    private bool _isVisible;
    private int _generation;
    private bool _disposed;
    private SidebarItemViewModel? _trashItem;
    private readonly DriveActions _drives;
    private FolderTree? _folderTree;
    private EnumerationFilter? _treeFilter;
    private CancellationTokenSource? _treeWork;
    private Location _location = Location.Home;

    public SidebarViewModel(PaneServices services, PinnedFolders pins)
    {
        _services = services;
        _pins = pins;
        _drives = new DriveActions(services);
        _width = services.Settings.Current.Sidebar.Width;
        _isVisible = services.Settings.Current.Sidebar.IsVisible;
        NavigateCommand = new RelayCommand<SidebarItemViewModel>(item => { if (item is not null) NavigateRequested?.Invoke(this, (item.Location, false)); });
        OpenInNewTabCommand = new RelayCommand<SidebarItemViewModel>(item => { if (item is not null) NavigateRequested?.Invoke(this, (item.Location, true)); });
        OpenInNewWindowCommand = new RelayCommand<SidebarItemViewModel>(item => { if (item is not null) _services.Windows.OpenNewWindow(item.Location); });
        UnpinCommand = new RelayCommand<SidebarItemViewModel>(item => { if (item?.Path is { } path) _pins.Unpin(path); });
        MoveUpCommand = new RelayCommand<SidebarItemViewModel>(item => Move(item, -1));
        MoveDownCommand = new RelayCommand<SidebarItemViewModel>(item => Move(item, +1));
        ToggleSectionCommand = new RelayCommand<SidebarSectionViewModel>(ToggleSection);
        // Unknown (null) counts as "may have items": the confirmation dialog still guards the action.
        EmptyTrashCommand = new AsyncRelayCommand(EmptyTrashAsync, () => _services.TrashStatus.HasItems != false);
        ToggleTreeNodeCommand = new AsyncRelayCommand<FolderTreeNode>(node => node is null || _folderTree is null ? Task.CompletedTask : _folderTree.ToggleAsync(node));
        NavigateTreeNodeCommand = new RelayCommand<FolderTreeNode>(node => OpenTreeNode(node, newTab: false));
        OpenTreeNodeInNewTabCommand = new RelayCommand<FolderTreeNode>(node => OpenTreeNode(node, newTab: true));
        OpenTreeNodeInNewWindowCommand = new RelayCommand<FolderTreeNode>(node =>
        {
            if (node is { IsMore: false })
                _services.Windows.OpenNewWindow(Location.Folder(node.Path));
        });

        _pins.Changed += OnSourcesChanged;
        _services.Volumes.VolumesChanged += OnVolumesChanged;
        _services.Settings.Changed += OnSettingsChanged;
        _services.TrashStatus.PropertyChanged += OnTrashStatusChanged;
        _services.Plugins.Changed += OnPluginsChanged;
        Rebuild();
    }

    public ObservableCollection<SidebarItemViewModel> TopItems { get; } = [];

    public ObservableCollection<SidebarSectionViewModel> Sections { get; } = [];

    /// <summary>Items below the sections: only the trash, and only while the quick access section is hidden.</summary>
    public ObservableCollection<SidebarItemViewModel> BottomItems { get; } = [];

    public bool HasBottomItems => BottomItems.Count > 0;

    public double Width
    {
        get => _width;
        set
        {
            var clamped = Math.Clamp(value, 160, 480);
            if (SetProperty(ref _width, clamped))
                _services.Settings.Update("sidebarWidth", s => s.Sidebar.Width = clamped);
        }
    }

    public bool IsVisible
    {
        get => _isVisible;
        set
        {
            if (SetProperty(ref _isVisible, value))
                _services.Settings.Update("sidebarVisible", s => s.Sidebar.IsVisible = value);
        }
    }

    public event EventHandler<(Location Location, bool NewTab)>? NavigateRequested;

    public IRelayCommand<SidebarItemViewModel> NavigateCommand { get; }

    public IRelayCommand<SidebarItemViewModel> OpenInNewTabCommand { get; }

    public IRelayCommand<SidebarItemViewModel> OpenInNewWindowCommand { get; }

    public IRelayCommand<SidebarItemViewModel> UnpinCommand { get; }

    public IRelayCommand<SidebarItemViewModel> MoveUpCommand { get; }

    public IRelayCommand<SidebarItemViewModel> MoveDownCommand { get; }

    public IRelayCommand<SidebarSectionViewModel> ToggleSectionCommand { get; }

    /// <summary>Empties the Recycle Bin / Trash after confirmation; disabled while the trash is known to be empty.</summary>
    public IAsyncRelayCommand EmptyTrashCommand { get; }

    /// <summary>The drives' folder tree (null while Drives is hidden in Settings → Sidebar).</summary>
    public FolderTree? FolderTree => _folderTree;

    /// <summary>Expander arrow of a tree row: lists the folder and shows its subfolders, or hides them; "more" rows show the rest.</summary>
    public IAsyncRelayCommand<FolderTreeNode> ToggleTreeNodeCommand { get; }

    /// <summary>Click on a tree row: opens the folder in the active pane.</summary>
    public IRelayCommand<FolderTreeNode> NavigateTreeNodeCommand { get; }

    public IRelayCommand<FolderTreeNode> OpenTreeNodeInNewTabCommand { get; }

    public IRelayCommand<FolderTreeNode> OpenTreeNodeInNewWindowCommand { get; }

    /// <summary>A dragged item rests on a collapsed tree folder: the folder unfolds (spring-loaded, like Explorer's navigation pane).</summary>
    public Task ExpandTreeNodeAsync(FolderTreeNode node)
        => _folderTree is null || node.IsExpanded || node.IsMore ? Task.CompletedTask : _folderTree.ExpandAsync(node);

    /// <summary>
    /// Called when the trash entry's context menu opens: re-checks the trash right away (a cheap, off-thread probe) so the
    /// "Empty trash" state follows changes made by other apps, which not every platform reports.
    /// </summary>
    public void RefreshTrashState() => _services.TrashStatus.Invalidate(immediate: true);

    /// <summary>Drag-and-drop reordering of pinned folders.</summary>
    public void MovePinned(SidebarItemViewModel item, int newIndex)
    {
        if (item.Path is { } path)
            _pins.Move(path, newIndex);
    }

    /// <summary>The quick access group is shown, so folders can be dropped on it to pin them.</summary>
    public bool CanPin => _services.Settings.Current.Sidebar.ShowQuickAccess;

    /// <summary>Number of pinned folders: the insertion index after the last one.</summary>
    public int PinnedCount => _pins.Paths.Count;

    /// <summary>Position of a pinned entry in the pin list; the trash (after the pins) maps to the end of the list.</summary>
    public int PinIndexOf(SidebarItemViewModel item)
    {
        if (item.IsPinned && item.Path is { } path)
        {
            var paths = _pins.Paths;
            for (var i = 0; i < paths.Count; i++)
            {
                if (PathUtil.AreEqual(paths[i], path))
                    return i;
            }
        }

        return _pins.Paths.Count;
    }

    /// <summary>Drag and drop onto the pinned group: pins the folders at <paramref name="index"/>.</summary>
    public void PinFolders(IReadOnlyList<string> paths, int index) => _pins.PinAt(paths, index);

    /// <summary>Highlights the entry matching the active pane's location (and its row in the folder tree).</summary>
    public void SyncSelection(Location location)
    {
        _location = location;
        foreach (var item in AllItems())
            item.IsSelected = item.Location.Equals(location);
        _ = RevealInTreeAsync();
    }

    /// <summary>
    /// Highlights the active folder in the tree. With "expand to open folder" (and the tree unfolded) the folders above
    /// it are expanded; otherwise only a row already visible is highlighted, which costs no disk access.
    /// </summary>
    private async Task RevealInTreeAsync()
    {
        if (_folderTree is not { } tree)
            return;
        var token = TreeToken();
        var expand = _services.Settings.Current.Sidebar.ExpandTreeToCurrentFolder && Sections.FirstOrDefault(s => s.Id == DrivesSectionId)?.IsExpanded == true;
        var path = _location.Kind == LocationKind.Folder ? _location.Path : null;
        try
        {
            await tree.RevealAsync(path, expand, token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // A newer navigation took over.
        }
    }

    /// <summary>Token for tree work; a new request (navigation, rebuild) cancels listings still running for an older one.</summary>
    private CancellationToken TreeToken()
    {
        _treeWork?.Cancel();
        _treeWork?.Dispose();
        _treeWork = new CancellationTokenSource();
        return _treeWork.Token;
    }

    private void OpenTreeNode(FolderTreeNode? node, bool newTab)
    {
        if (node is null || _folderTree is null)
            return;
        if (node.IsMore)
        {
            _folderTree.ShowMore(node);
            return;
        }

        _folderTree.SelectNode(node);
        NavigateRequested?.Invoke(this, (Location.Folder(node.Path), newTab));
    }

    private EnumerationFilter CurrentTreeFilter()
    {
        var files = _services.Settings.Current.FilesAndFolders;
        return new EnumerationFilter(files.ShowHiddenItems, files.ShowProtectedSystemItems, files.ShowDotFiles || files.ShowHiddenItems);
    }

    /// <summary>Tree loader: subfolders only, with the same hidden-item rules as the file list, listed on a pool thread.</summary>
    private Task<IReadOnlyList<string>> ListSubfoldersAsync(string path, CancellationToken cancellationToken)
    {
        var filter = _treeFilter ??= CurrentTreeFilter();
        return FolderTree.ListSubfoldersAsync(path, filter, cancellationToken);
    }

    /// <summary>The Libraries group: one entry per .library-ms file (listed on a pool thread); no files, no group.</summary>
    /// <remarks>
    /// Libraries whose folders are all pinned are left out (they would repeat Pinned), and the group appears only when
    /// one remains, after the Drives group, so nothing jumps in after the sidebar is drawn.
    /// </remarks>
    private async Task LoadLibrariesAsync(SidebarSectionViewModel section, string librariesFolder, IReadOnlyCollection<string> shownFolders, int generation)
    {
        var files = await Task.Run(() => LibraryFile.Enumerate(librariesFolder)
            .Where(file => LibraryFile.Load(file, _services.KnownFolders) is { } library && LibraryFile.AddsTo(library, shownFolders))
            .ToList()).ConfigureAwait(true);
        if (_disposed || generation != _librariesGeneration || files.Count == 0)
            return;

        var drives = Sections.ToList().FindIndex(s => s.Id == DrivesSectionId);
        Sections.Insert(drives >= 0 ? drives + 1 : Math.Min(1, Sections.Count), section);
        foreach (var file in files)
        {
            var name = LibraryFile.NameFromFile(file);
            var known = name switch
            {
                "Documents" => KnownFolder.Documents,
                "Music" => KnownFolder.Music,
                "Pictures" => KnownFolder.Pictures,
                "Videos" => KnownFolder.Videos,
                _ => (KnownFolder?)null,
            };
            section.Items.Add(new SidebarItemViewModel(known is { } folder ? _services.Localizer["KnownFolder." + folder] : name, known?.ToString() ?? "Library", Location.Library(file)));
        }
    }

    /// <summary>Watches the expanded folders of the Drives tree so new and deleted subfolders show without re-expanding.</summary>
    private FolderTreeWatcher? _treeWatcher;

    /// <summary>Roots of network shares and phones/cameras: their folders are not watched (slow, or not supported there).</summary>
    private List<string> _unwatchedRoots = [];

    private bool CanWatch(string folder) => !_unwatchedRoots.Any(root => PathUtil.IsSameOrDescendant(root, folder));

    /// <summary>Counts sidebar rebuilds: a library listing that finishes after a newer rebuild is dropped.</summary>
    private int _librariesGeneration;

    private IEnumerable<SidebarItemViewModel> AllItems() => TopItems.Concat(Sections.SelectMany(s => s.Items)).Concat(BottomItems);

    private void Rebuild()
    {
        var localizer = _services.Localizer;
        var settings = _services.Settings.Current.Sidebar;
        var collapsed = settings.CollapsedSections.ToHashSet(StringComparer.Ordinal);

        TopItems.Clear();
        TopItems.Add(new SidebarItemViewModel(localizer["Location.Home"], "Home", Location.Home));
        if (settings.ShowGallery)
            TopItems.Add(new SidebarItemViewModel(localizer["Location.Gallery"], "Gallery", Location.Gallery));

        _trashItem = settings.ShowTrash && _services.Trash.IsSupported
            ? new SidebarItemViewModel(localizer[OperatingSystem.IsWindows() ? "Location.RecycleBin" : "Location.Trash"], "Trash", Location.Trash,
                systemIconKey: _services.TrashStatus.SystemIconKey)
            : null;

        Sections.Clear();
        if (settings.ShowQuickAccess)
        {
            // Windows has no stock "pinned" icon: Navigator's pin glyph is used.
            var pinned = new SidebarSectionViewModel("pinned", localizer["Sidebar.Pinned"], "Pin") { IsExpanded = !collapsed.Contains("pinned") };
            foreach (var path in _pins.Paths)
            {
                var known = _pins.KnownFolderFor(path);
                var name = known is { } folder && folder != KnownFolder.Home ? localizer["KnownFolder." + folder] : System.IO.Path.GetFileName(PathUtil.TrimTrailingSeparator(path));
                pinned.Items.Add(new SidebarItemViewModel(string.IsNullOrEmpty(name) ? path : name, known?.ToString() ?? "Folder", Location.Folder(path),
                    systemIconKey: PinnedFolders.SystemIconKeyFor(path, known), isPinned: true));
            }

            // The trash lives in quick access, after the pinned folders (it is not reorderable or unpinnable).
            if (_trashItem is not null)
                pinned.Items.Add(_trashItem);

            Sections.Add(pinned);
        }

        if (settings.ShowDrives)
        {
            // The tree outlives rebuilds (its expanded folders stay expanded); only the section header is recreated.
            if (_folderTree is null)
            {
                _folderTree = new FolderTree(ListSubfoldersAsync, count => _services.Localizer.Format("Sidebar.MoreFolders", count));
                _treeWatcher = new FolderTreeWatcher(_folderTree, _services.Dispatcher, CanWatch);
            }

            // Header button: "Map network drive" (Windows dialog) or "Connect to server" (smb://, afp://…).
            IReadOnlyList<SidebarCommandViewModel> header = _drives.CanConnectNetworkDrive
                ? [new SidebarCommandViewModel(_drives.ConnectTitle, "MapNetworkDrive", false, new AsyncRelayCommand(_drives.ConnectNetworkDriveAsync))]
                : [];
            Sections.Add(new SidebarSectionViewModel(DrivesSectionId, localizer["Sidebar.Drives"], "Drive", SystemIconKey.Stock(SystemIconKind.Computer))
            {
                IsExpanded = !collapsed.Contains(DrivesSectionId),
                Commands = header,
                TreeRows = _folderTree.Rows,
            });
            _ = LoadVolumesAsync();
        }
        else
        {
            _treeWork?.Cancel();
            _treeWatcher?.Dispose();
            _treeWatcher = null;
            _folderTree = null;
        }

        OnPropertyChanged(nameof(FolderTree));

        var librariesGeneration = ++_librariesGeneration;
        if (settings.ShowLibraries && LibraryFile.LibrariesFolder() is { } librariesFolder)
        {
            var libraries = new SidebarSectionViewModel(LibrariesSectionId, localizer["Sidebar.Libraries"], "Library") { IsExpanded = !collapsed.Contains(LibrariesSectionId) };
            IReadOnlyCollection<string> shown = settings.ShowQuickAccess ? [.. _pins.Paths] : [];
            _ = LoadLibrariesAsync(libraries, librariesFolder, shown, librariesGeneration);
        }

        RebuildPluginSections(collapsed);

        // Saved searches: shown once there is one; each opens its results again (the search runs anew).
        if (_services.Settings.Current.Search.Saved is { Count: > 0 } saved)
        {
            var searches = new SidebarSectionViewModel(SavedSearchesSectionId, localizer["Sidebar.SavedSearches"], "Search") { IsExpanded = !collapsed.Contains(SavedSearchesSectionId) };
            foreach (var search in saved)
            {
                var captured = search;
                searches.Items.Add(new SidebarItemViewModel(search.Name, "Search", Location.Search(search.Root, search.Query), search.Query)
                {
                    Commands = [new SidebarCommandViewModel(localizer["Sidebar.RemoveSavedSearch"], "Delete", true, new AsyncRelayCommand(() =>
                    {
                        RemoveSavedSearch(captured);
                        return Task.CompletedTask;
                    }))],
                });
            }

            Sections.Add(searches);
        }

        if (settings.ShowTags && _services.Settings.Current.Tags.Count > 0)
        {
            // Windows has no stock "tags" icon: Navigator's tag glyph is used.
            var tags = new SidebarSectionViewModel("tags", localizer["Sidebar.Tags"], "Tag") { IsExpanded = !collapsed.Contains("tags") };
            foreach (var tag in _services.Settings.Current.Tags)
                tags.Items.Add(new SidebarItemViewModel(tag.Name, "Tag", Location.Tag(tag.Id), color: tag.Color));
            Sections.Add(tags);
        }

        BottomItems.Clear();
        if (_trashItem is not null && !settings.ShowQuickAccess)
            BottomItems.Add(_trashItem);
        OnPropertyChanged(nameof(HasBottomItems));
    }

    /// <summary>
    /// Local drives: the roots of the Drives tree. Each root keeps its sidebar entry (free space in the tooltip, Eject /
    /// Disconnect in the context menu). Network volumes belong to the Network plugin's section.
    /// </summary>
    private async Task LoadVolumesAsync()
    {
        var volumes = await Task.Run(_services.Volumes.GetVolumes).ConfigureAwait(true);
        if (_disposed || _folderTree is not { } tree)
            return;

        var roots = new List<FolderTreeRoot>(volumes.Count);
        var hideEmpty = _services.Settings.Current.FilesAndFolders.HideEmptyDrives;
        _hidingEmptyDrives = hideEmpty;
        _unwatchedRoots = [.. volumes.Where(v => v.Kind is VolumeKind.Network or VolumeKind.Device).Select(v => v.RootPath)];
        foreach (var volume in volumes)
        {
            if (volume.Kind == VolumeKind.Network || !VolumeFilter.IsShown(volume, hideEmpty))
                continue;
            var model = HomeViewModel.CreateVolumeItem(volume, _services.Localizer);
            var entry = new SidebarItemViewModel(model.Name, model.IconKey, Location.Folder(volume.RootPath), model.Detail, systemIconKey: model.SystemIconKey)
            {
                Commands = _drives.CommandsFor(volume),
            };
            roots.Add(new FolderTreeRoot(model.Name, volume.RootPath, model.IconKey, model.SystemIconKey, entry.ToolTip, entry));
        }

        tree.SetRoots(roots);
        await RevealInTreeAsync().ConfigureAwait(true);
    }

    // ── Plugin sections ───────────────────────────────────────

    private void RebuildPluginSections(HashSet<string> collapsed)
    {
        _generation++;
        foreach (var source in _subscribedSections)
            source.Changed -= OnPluginSectionChanged;
        _subscribedSections.Clear();
        _pendingSectionReloads.Clear();

        var settings = _services.Settings.Current.Sidebar;
        foreach (var source in _services.Plugins.SidebarSections)
        {
            // The Network section and the Cloud group keep their own switches in Settings → Sidebar.
            if ((source.Id == "network" && !settings.ShowNetwork) || (source.Id == PluginSidebarGroups.Cloud && !settings.ShowCloud))
                continue;

            source.Changed += OnPluginSectionChanged;
            _subscribedSections.Add(source);
            var section = CreatePluginSection(source, collapsed.Contains(source.Id));
            if (source.ShowWhenEmpty)
                InsertPluginSection(section);
            _ = LoadPluginSectionAsync(section, _generation);
        }
    }

    private SidebarSectionViewModel CreatePluginSection(IPluginSidebarSection source, bool isCollapsed)
    {
        string title;
        IReadOnlyList<PluginCommand> commands;
        try
        {
            title = source.Title;
            commands = source.Commands;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            title = source.Id;
            commands = [];
            LogPluginFailure(ex, source);
        }

        return new SidebarSectionViewModel(source.Id, title, source.IconKey, source.SystemIconKey)
        {
            IsExpanded = !isCollapsed,
            Source = source,
            Commands = [.. commands.Select(c => CreateCommand(source, c, null))],
        };
    }

    private async Task LoadPluginSectionAsync(SidebarSectionViewModel section, int generation)
    {
        var source = section.Source!;
        IReadOnlyList<PluginSidebarEntry> entries;
        Dictionary<string, VolumeInfo>? volumes = null;
        try
        {
            entries = await Task.Run(() => source.GetEntriesAsync(CancellationToken.None).AsTask()).ConfigureAwait(true);

            // Entries that are mounted volumes (the Network section's shares) get the host's drive actions too.
            if (entries.Any(e => e.Location.Kind == LocationKind.Folder))
            {
                volumes = await Task.Run(() => _services.Volumes.GetVolumes()
                    .GroupBy(v => v.RootPath, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase)).ConfigureAwait(true);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogPluginFailure(ex, source);
            entries = [];
        }

        if (_disposed || generation != _generation)
            return;

        section.Items.Clear();
        foreach (var entry in entries)
        {
            IEnumerable<SidebarCommandViewModel> commands = entry.Commands.Select(c => CreateCommand(source, c, entry));
            if (volumes is not null && entry.Location.Path is { } root && volumes.TryGetValue(root, out var volume))
                commands = commands.Concat(_drives.CommandsFor(volume));
            section.Items.Add(new SidebarItemViewModel(entry.Name, entry.IconKey, entry.Location, entry.Detail, systemIconKey: entry.SystemIconKey)
            {
                Commands = [.. commands],
            });
        }

        if (entries.Count == 0 && !source.ShowWhenEmpty)
            Sections.Remove(section);
        else if (!Sections.Contains(section))
            InsertPluginSection(section);
    }

    /// <summary>Plugin sections sit after Drives and before Saved searches and Tags, ordered by <see cref="IPluginSidebarSection.Order"/>.</summary>
    private void InsertPluginSection(SidebarSectionViewModel section)
    {
        var order = section.Source!.Order;
        var index = Sections.Count;
        for (var i = 0; i < Sections.Count; i++)
        {
            var existing = Sections[i];
            if (existing.Id is "tags" or SavedSearchesSectionId || (existing.Source is { } other && other.Order > order))
            {
                index = i;
                break;
            }
        }

        Sections.Insert(index, section);
    }

    private SidebarCommandViewModel CreateCommand(IPluginSidebarSection source, PluginCommand command, PluginSidebarEntry? entry)
        => new(command.Title, command.IconKey, command.IsDestructive, new AsyncRelayCommand(async () =>
        {
            try
            {
                await source.ExecuteAsync(command.Id, entry, CancellationToken.None).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogPluginFailure(ex, source);
                await _services.Dialogs.ShowMessageAsync(_services.Localizer["Plugin.CommandFailed"], ex.Message).ConfigureAwait(true);
            }
        }));

    /// <summary>A section's entries changed: reload just that section (coalesced per section).</summary>
    private void OnPluginSectionChanged(object? sender, EventArgs e)
    {
        if (sender is not IPluginSidebarSection source)
            return;
        _services.Dispatcher.Post(() =>
        {
            if (_disposed || !_pendingSectionReloads.Add(source))
                return;
            _services.Dispatcher.Post(() =>
            {
                _pendingSectionReloads.Remove(source);
                if (_disposed || !_subscribedSections.Contains(source))
                    return;
                var collapsed = _services.Settings.Current.Sidebar.CollapsedSections.Contains(source.Id);
                var current = Sections.FirstOrDefault(s => ReferenceEquals(s.Source, source));
                var section = CreatePluginSection(source, collapsed);
                if (current is not null)
                    Sections[Sections.IndexOf(current)] = section;
                else if (source.ShowWhenEmpty)
                    InsertPluginSection(section);
                _ = LoadPluginSectionAsync(section, _generation);
            });
        });
    }

    private void OnPluginsChanged(object? sender, EventArgs e) => _services.Dispatcher.Post(() =>
    {
        if (!_disposed)
            Rebuild();
    });

    private void LogPluginFailure(Exception ex, IPluginSidebarSection source)
    {
        _services.LoggerFactory.CreateLogger<SidebarViewModel>().LogWarning(ex, "Plugin sidebar section {Section} failed", source.Id);
    }

    private void Move(SidebarItemViewModel? item, int delta)
    {
        if (item?.Path is not { } path)
            return;
        var index = _pins.Paths.ToList().FindIndex(p => PathUtil.AreEqual(p, path));
        if (index >= 0)
            _pins.Move(path, index + delta);
    }

    private void RemoveSavedSearch(SavedSearch search)
        => _services.Settings.Update("savedSearches", s => s.Search.Saved.RemoveAll(saved =>
            PathUtil.AreEqual(saved.Root, search.Root) && string.Equals(saved.Query, search.Query, StringComparison.Ordinal)));

    private void ToggleSection(SidebarSectionViewModel? section)
    {
        if (section is null)
            return;
        section.IsExpanded = !section.IsExpanded;
        _services.Settings.Update("sidebarSections", s =>
        {
            s.Sidebar.CollapsedSections.Remove(section.Id);
            if (!section.IsExpanded)
                s.Sidebar.CollapsedSections.Add(section.Id);
        });
        if (section.IsExpanded && section.Id == DrivesSectionId)
            _ = RevealInTreeAsync();
    }

    private void OnSourcesChanged(object? sender, EventArgs e) => _services.Dispatcher.Post(Rebuild);

    private void OnVolumesChanged(object? sender, EventArgs e) => _services.Dispatcher.Post(() => _ = LoadVolumesAsync());

    private void OnSettingsChanged(object? sender, string section)
    {
        if (section is "*" or "sidebarOptions" or "tags" or "language" or "savedSearches")
            _services.Dispatcher.Post(Rebuild);
        if (section is "*" or "sidebarVisible")
            _services.Dispatcher.Post(SyncVisibilityFromSettings);
        if (section is "*" or "sidebarTree")
            _services.Dispatcher.Post(() => _ = RevealInTreeAsync());
        if (section is "*" or "filesAndFolders")
        {
            _services.Dispatcher.Post(RefreshTreeIfFilterChanged);
            _services.Dispatcher.Post(RefreshVolumesIfHidingChanged);
        }
    }

    private bool? _hidingEmptyDrives;

    /// <summary>"Hide empty drives" was switched: the drive roots are listed again.</summary>
    private void RefreshVolumesIfHidingChanged()
    {
        // Null until the drives were listed once; listing records the rule it used.
        if (_hidingEmptyDrives is not { } shown || shown == _services.Settings.Current.FilesAndFolders.HideEmptyDrives)
            return;
        if (!_disposed && _folderTree is not null)
            _ = LoadVolumesAsync();
    }

    /// <summary>Hidden/system/dot-file options changed: expanded tree folders are listed again with the new rules.</summary>
    private void RefreshTreeIfFilterChanged()
    {
        if (_disposed || _folderTree is not { } tree)
            return;
        var filter = CurrentTreeFilter();
        if (_treeFilter is null || _treeFilter == filter)
        {
            _treeFilter = filter;
            return;
        }

        _treeFilter = filter;
        _ = RefreshTreeAsync(tree);
    }

    private async Task RefreshTreeAsync(FolderTree tree)
    {
        try
        {
            await tree.RefreshAsync(TreeToken()).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer request.
        }
    }

    /// <summary>Visibility can also change from Settings (or reset/import); follow it without writing it back.</summary>
    private void SyncVisibilityFromSettings()
    {
        var visible = _services.Settings.Current.Sidebar.IsVisible;
        if (_isVisible == visible)
            return;
        _isVisible = visible;
        OnPropertyChanged(nameof(IsVisible));
    }

    private void OnTrashStatusChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TrashStatus.HasItems))
        {
            EmptyTrashCommand.NotifyCanExecuteChanged();
            return;
        }

        if (_trashItem is not null)
            _trashItem.SystemIconKey = _services.TrashStatus.SystemIconKey;
    }

    private async Task EmptyTrashAsync()
    {
        var localizer = _services.Localizer;
        var confirm = await _services.Dialogs.ConfirmAsync(new ConfirmRequest(localizer["Dialog.EmptyTrashTitle"], localizer["Dialog.EmptyTrashMessage"],
            localizer["Command.EmptyTrash"], IsDestructive: true)).ConfigureAwait(true);
        if (confirm.Result != DialogResult.Primary)
            return;
        try
        {
            await _services.Trash.EmptyAsync().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _services.LoggerFactory.CreateLogger<SidebarViewModel>().LogWarning(ex, "Emptying the trash failed");
            var kind = IoErrorClassifier.Classify(ex);
            await _services.Dialogs.ShowMessageAsync(localizer["Error.OperationTitle"], localizer["ErrorKind." + kind] + Environment.NewLine + ex.Message).ConfigureAwait(true);
        }
        finally
        {
            // Partially emptied or not, the icon, this command and any open trash view follow the new state.
            _services.TrashStatus.Invalidate(immediate: true);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _treeWatcher?.Dispose();
        _treeWatcher = null;
        _treeWork?.Cancel();
        _treeWork?.Dispose();
        _treeWork = null;
        foreach (var source in _subscribedSections)
            source.Changed -= OnPluginSectionChanged;
        _subscribedSections.Clear();
        _services.Plugins.Changed -= OnPluginsChanged;
        _services.TrashStatus.PropertyChanged -= OnTrashStatusChanged;
        _pins.Changed -= OnSourcesChanged;
        _services.Volumes.VolumesChanged -= OnVolumesChanged;
        _services.Settings.Changed -= OnSettingsChanged;
    }
}
