using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Navigator.Core.Formatting;
using Navigator.Core.IO;
using Navigator.Core.Navigation;
using Navigator.Core.Platform;
using Navigator.Presentation.Items;
using Navigator.Presentation.Services;
using Navigator.Presentation.Shell;

namespace Navigator.Presentation.Panes;

public sealed class QuickAccessCardViewModel(string name, string path, string iconKey, string? systemIconKey = null, bool isFrequent = false)
{
    /// <summary>Listed because it is opened often (not pinned): offers "Pin" and "Remove from Quick access" instead of "Unpin".</summary>
    public bool IsFrequent { get; } = isFrequent;

    public bool IsPinned => !IsFrequent;

    public string Name { get; } = name;

    public string Path { get; } = path;

    public string IconKey { get; } = iconKey;

    /// <summary>OS-drawn folder icon (<see cref="SystemIconKey"/>); <see cref="IconKey"/> is the fallback.</summary>
    public string? SystemIconKey { get; } = systemIconKey;
}

public sealed class VolumeItemViewModel(VolumeInfo volume, string name, string detail)
{
    public VolumeInfo Volume { get; } = volume;

    public string Name { get; } = name;

    public string Detail { get; } = detail;

    public double UsedPercent => Volume.UsedFraction * 100;

    public bool IsAlmostFull => Volume.UsedFraction > 0.9;

    /// <summary>Removable media, optical discs and mounted images offer "Eject" in the drive's context menu.</summary>
    public bool CanEject { get; init; }

    /// <summary>Mapped network drives / mounted shares offer "Disconnect".</summary>
    public bool CanDisconnect { get; init; }

    /// <summary>Format, Disk Cleanup, Optimize, BitLocker (whichever the system has for this drive).</summary>
    public IReadOnlyList<SidebarCommandViewModel> Tools { get; init; } = [];

    public bool HasDriveActions => CanEject || CanDisconnect;

    public string IconKey => Volume.Kind switch
    {
        VolumeKind.Removable => "DriveRemovable",
        VolumeKind.Network => "DriveNetwork",
        VolumeKind.Optical => "DriveOptical",
        VolumeKind.Device => PortableDevices.IconKey(Volume.RootPath),
        _ => "Drive",
    };

    /// <summary>Stock OS drive icon by kind: no disk is touched to draw it (a sleeping or disconnected drive never stalls).</summary>
    public string SystemIconKey => Core.Platform.SystemIconKey.Stock(Volume.Kind switch
    {
        VolumeKind.Removable or VolumeKind.Device => SystemIconKind.DriveRemovable,
        VolumeKind.Network => SystemIconKind.DriveNetwork,
        VolumeKind.Optical => SystemIconKind.DriveOptical,
        VolumeKind.Ram => SystemIconKind.DriveRam,
        _ => SystemIconKind.DriveFixed,
    });
}

public sealed class RecentFileViewModel(string path, ItemCategory category)
{
    public string Path { get; } = path;

    public string Name { get; } = System.IO.Path.GetFileName(path);

    public string Folder { get; } = System.IO.Path.GetDirectoryName(path) ?? string.Empty;

    public string IconKey { get; } = category.ToString();
}

/// <summary>The Home dashboard: quick access, drives, tags and recent files.</summary>
public sealed class HomeViewModel : ObservableObject
{
    private readonly PaneServices _services;
    private readonly PinnedFolders _pins;
    private readonly Action<Location, bool> _open;

    public HomeViewModel(PaneServices services, PinnedFolders pins, Action<Location, bool> open)
    {
        _services = services;
        _pins = pins;
        _open = open;
        OpenCommand = new RelayCommand<string>(path => { if (path is not null) _open(Location.Folder(path), false); });
        OpenInNewTabCommand = new RelayCommand<string>(path => { if (path is not null) _open(Location.Folder(path), true); });
        OpenRecentCommand = new AsyncRelayCommand<RecentFileViewModel>(OpenRecentAsync);
        OpenTagCommand = new RelayCommand<TagChip>(tag => { if (tag is not null) _open(Location.Tag(tag.Id), false); });
        UnpinCommand = new RelayCommand<string>(path => { if (path is not null) _pins.Unpin(path); });
        PinCommand = new AsyncRelayCommand<string>(async path =>
        {
            if (path is null)
                return;
            _pins.Pin(path);
            await LoadQuickAccessAsync(CancellationToken.None).ConfigureAwait(true);
        });
        RemoveFrequentCommand = new RelayCommand<QuickAccessCardViewModel>(card =>
        {
            if (card is not { IsFrequent: true })
                return;
            _services.Frequent.Remove(card.Path);
            QuickAccess.Remove(card);
        });
        RemoveRecentCommand = new RelayCommand<RecentFileViewModel>(item => { if (item is not null) _services.Recent.Remove(item.Path); });
        ClearRecentCommand = new RelayCommand(_services.Recent.Clear);
        _drives = new DriveActions(services);
        EjectCommand = new AsyncRelayCommand<VolumeItemViewModel>(async item =>
        {
            if (item is not null && await _drives.EjectAsync(item.Volume).ConfigureAwait(true))
                Drives.Remove(item);
        });
        DisconnectCommand = new AsyncRelayCommand<VolumeItemViewModel>(async item =>
        {
            if (item is not null && await _drives.DisconnectAsync(item.Volume).ConfigureAwait(true))
                Drives.Remove(item);
        });
        ConnectNetworkDriveCommand = new AsyncRelayCommand(_drives.ConnectNetworkDriveAsync, () => _drives.CanConnectNetworkDrive);
    }

    private readonly DriveActions _drives;

    public IAsyncRelayCommand<VolumeItemViewModel> EjectCommand { get; }

    public IAsyncRelayCommand<VolumeItemViewModel> DisconnectCommand { get; }

    /// <summary>"Map network drive" (Windows) / "Connect to server"; offered in a drive's context menu.</summary>
    public IAsyncRelayCommand ConnectNetworkDriveCommand { get; }

    public bool CanConnectNetworkDrive => _drives.CanConnectNetworkDrive;

    public string ConnectNetworkDriveTitle => _drives.ConnectTitle;

    public ObservableCollection<QuickAccessCardViewModel> QuickAccess { get; } = [];

    public ObservableCollection<VolumeItemViewModel> Drives { get; } = [];

    public ObservableCollection<TagChip> Tags { get; } = [];

    public ObservableCollection<RecentFileViewModel> RecentFiles { get; } = [];

    public bool ShowQuickAccess => _services.Settings.Current.General.ShowHomeQuickAccess;

    public bool ShowDrives => _services.Settings.Current.General.ShowHomeDrives;

    public bool ShowTags => _services.Settings.Current.General.ShowHomeTags && Tags.Count > 0;

    public bool ShowRecentFiles => _services.Settings.Current.General.ShowHomeRecentFiles;

    public bool HasRecentFiles => RecentFiles.Count > 0;

    public IRelayCommand<string> OpenCommand { get; }

    public IRelayCommand<string> OpenInNewTabCommand { get; }

    public IAsyncRelayCommand<RecentFileViewModel> OpenRecentCommand { get; }

    public IRelayCommand<TagChip> OpenTagCommand { get; }

    public IRelayCommand<string> UnpinCommand { get; }

    /// <summary>Pins a frequent folder (it moves up to the pinned ones).</summary>
    public IAsyncRelayCommand<string> PinCommand { get; }

    /// <summary>Takes a frequent folder off Quick access until it is used often again.</summary>
    public IRelayCommand<QuickAccessCardViewModel> RemoveFrequentCommand { get; }

    public IRelayCommand<RecentFileViewModel> RemoveRecentCommand { get; }

    public IRelayCommand ClearRecentCommand { get; }

    /// <summary>Pinned folders, then the folders opened most often (Explorer's "Frequent folders") that still exist.</summary>
    private async Task LoadQuickAccessAsync(CancellationToken cancellationToken)
    {
        var localizer = _services.Localizer;
        var pinned = _pins.Paths;
        var frequent = _services.Settings.Current.General.ShowFrequentFolders
            ? _services.Frequent.Top.Where(p => !pinned.Any(pin => PathUtil.AreEqual(pin, p))).ToList()
            : [];

        // Existence checks can wait on a sleeping or disconnected drive: never on the UI thread.
        if (frequent.Count > 0)
            frequent = await Task.Run(() => frequent.Where(Directory.Exists).ToList(), cancellationToken).ConfigureAwait(true);

        QuickAccess.Clear();
        foreach (var path in pinned)
        {
            var known = _pins.KnownFolderFor(path);
            var name = known is { } folder && folder != KnownFolder.Home ? localizer["KnownFolder." + folder] : System.IO.Path.GetFileName(path);
            QuickAccess.Add(new QuickAccessCardViewModel(string.IsNullOrEmpty(name) ? path : name, path, known?.ToString() ?? "Folder", PinnedFolders.SystemIconKeyFor(path, known)));
        }

        foreach (var path in frequent)
        {
            var name = System.IO.Path.GetFileName(path);
            QuickAccess.Add(new QuickAccessCardViewModel(string.IsNullOrEmpty(name) ? path : name, path, "Folder", PinnedFolders.SystemIconKeyFor(path, null), isFrequent: true));
        }
    }

    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        var localizer = _services.Localizer;
        await LoadQuickAccessAsync(cancellationToken).ConfigureAwait(true);

        Tags.Clear();
        foreach (var tag in _services.Settings.Current.Tags)
            Tags.Add(new TagChip(tag.Id, tag.Name, tag.Color));

        RecentFiles.Clear();
        foreach (var path in _services.Recent.Items.Take(12))
            RecentFiles.Add(new RecentFileViewModel(path, ItemCategories.FromExtension(System.IO.Path.GetExtension(path).ToLowerInvariant())));

        // Drive queries can block on disconnected network drives: never on the UI thread.
        var volumes = await Task.Run(_services.Volumes.GetVolumes, cancellationToken).ConfigureAwait(true);
        Drives.Clear();
        var hideEmpty = _services.Settings.Current.FilesAndFolders.HideEmptyDrives;
        foreach (var volume in volumes)
        {
            if (VolumeFilter.IsShown(volume, hideEmpty))
                Drives.Add(CreateVolumeItem(volume, localizer, _drives));
        }

        OnPropertyChanged(string.Empty);
    }

    internal static VolumeItemViewModel CreateVolumeItem(VolumeInfo volume, Localization.Localizer localizer, DriveActions? drives = null)
    {
        var name = volume.Kind == VolumeKind.Device
            ? (string.IsNullOrWhiteSpace(volume.Label) ? localizer[PortableDevices.IsCamera(volume.RootPath) ? "Drive.Camera" : "Drive.Phone"] : volume.Label)
            : OperatingSystem.IsWindows()
            ? WindowsVolumeName(volume, localizer)
            : string.IsNullOrEmpty(volume.Label) ? (volume.RootPath is "/" ? localizer["Drive.FileSystem"] : volume.RootPath) : volume.Label;
        var detail = volume.IsReady && volume.TotalBytes > 0
            ? localizer.Format("Drive.FreeOf", ByteSize.Format(volume.FreeBytes, localizer.Culture), ByteSize.Format(volume.TotalBytes, localizer.Culture))
            : volume.Kind == VolumeKind.Device ? localizer["Drive.PortableDevice"] : localizer["Drive.NotReady"];
        return new VolumeItemViewModel(volume, name, detail)
        {
            CanEject = drives?.CanEject(volume) == true,
            CanDisconnect = drives?.CanDisconnect(volume) == true,
            Tools = drives?.ToolCommandsFor(volume) ?? [],
        };
    }

    /// <summary>File Explorer style: "Games (D:)", or the drive type for unlabeled drives — "Local Disk (C:)".</summary>
    internal static string WindowsVolumeName(VolumeInfo volume, Localization.Localizer localizer)
    {
        var letter = volume.RootPath.TrimEnd('\\', '/');
        var label = string.IsNullOrWhiteSpace(volume.Label)
            ? localizer[volume.Kind switch
            {
                VolumeKind.Removable => "Drive.Removable",
                VolumeKind.Network => "Drive.Network",
                VolumeKind.Optical => "Drive.Optical",
                VolumeKind.Ram => "Drive.Ram",
                _ => "Drive.LocalDisk",
            }]
            : volume.Label;
        return letter.Length == 0 ? label : $"{label} ({letter})";
    }

    private async Task OpenRecentAsync(RecentFileViewModel? item)
    {
        if (item is null)
            return;
        if (!File.Exists(item.Path))
        {
            _services.Recent.Remove(item.Path);
            RecentFiles.Remove(item);
            return;
        }

        await _services.Launcher.OpenAsync(item.Path).ConfigureAwait(true);
    }
}
