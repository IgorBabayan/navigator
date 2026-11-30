using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Navigator.Core.Formatting;
using Navigator.Core.Hashing;
using Navigator.Core.IO;
using Navigator.Core.Platform;
using Navigator.Core.Settings;
using Navigator.Presentation.Items;
using Navigator.Presentation.Localization;

namespace Navigator.Presentation.Details;

public sealed class HashRowViewModel(HashKind kind, string path) : ObservableObject
{
    private string _value = string.Empty;
    private bool _isComputing;

    public HashKind Kind { get; } = kind;

    public string Name => Kind switch
    {
        HashKind.Md5 => "MD5",
        HashKind.Sha1 => "SHA-1",
        HashKind.Sha384 => "SHA-384",
        HashKind.Sha512 => "SHA-512",
        _ => "SHA-256",
    };

    public string Value
    {
        get => _value;
        private set => SetProperty(ref _value, value);
    }

    public bool IsComputing
    {
        get => _isComputing;
        private set => SetProperty(ref _isComputing, value);
    }

    public async Task ComputeAsync(CancellationToken token)
    {
        IsComputing = true;
        try
        {
            Value = await FileHasher.ComputeAsync(path, Kind, cancellationToken: token).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Value = ex.Message;
        }
        finally
        {
            IsComputing = false;
        }
    }
}

/// <summary>Platform services behind the Properties window's tabs.</summary>
/// <param name="Attributes">Attribute editing, size on disk and "Unblock"; null keeps read-only editable only.</param>
/// <param name="Confirm">Asks before something irreversible (removing a file's properties); null leaves such actions out.</param>
public sealed record PropertiesServices(
    Localizer Localizer,
    IFileOwnershipProvider Ownership,
    ISecurityInfoProvider Security,
    ISignatureVerifier Signatures,
    IAppCompatibilityStore Compatibility,
    IFolderIconService FolderIcons,
    IPreviousVersionsProvider PreviousVersions,
    IItemAttributeService? Attributes = null,
    Func<Services.ConfirmRequest, Task<Services.ConfirmResponse>>? Confirm = null,
    IFolderTemplateStore? FolderTemplates = null);

/// <summary>
/// Properties window with the tabs Explorer shows for the item:
/// <list type="bullet">
/// <item>files: General, Shortcut / Web document (.lnk / .url), Compatibility (programs), Digital signatures (signed
/// files, whatever their type), Security, Details, Previous versions;</item>
/// <item>folders: General, Security, Previous versions, Customize.</item>
/// </list>
/// Security is shown only where the file system keeps permissions (not FAT/exFAT), Previous versions only on volumes
/// that can have shadow copies (Windows NTFS/ReFS), Digital signatures only when the file carries a signature. Those
/// three are decided by one background probe started with the General tab; every tab other than General reads its
/// data the first time it is selected, so opening Properties costs no more than before.
/// </summary>
public sealed class PropertiesViewModel : ObservableObject, IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Localizer _localizer;
    private readonly IFileOwnershipProvider _ownership;
    private readonly PropertiesServices _services;
    private readonly string? _probePath;
    private readonly IItemAttributeService _attributeService;
    private IReadOnlyList<PropertyRow> _general = [];
    private DownloadMark? _downloadMark;
    private string? _unblockMessage;
    private bool _isCalculating;
    private bool _hasSecurity;
    private bool _hasSignatures;
    private bool _hasPreviousVersions;

    public PropertiesViewModel(IReadOnlyList<string> paths, Localizer localizer, IFileOwnershipProvider ownership)
        : this(paths, new PropertiesServices(localizer, ownership, NoSecurity.Instance, NoSignatures.Instance, NoCompatibility.Instance, NoFolderIcons.Instance, NoPreviousVersions.Instance), static (_, _) => Task.FromResult<string?>(null))
    {
    }

    /// <param name="pickFile">Shows a file picker (title, accepted extensions); used by the folder icon tab.</param>
    public PropertiesViewModel(IReadOnlyList<string> paths, PropertiesServices services, Func<string, IReadOnlyList<string>, Task<string?>> pickFile)
    {
        ArgumentNullException.ThrowIfNull(services);
        var localizer = services.Localizer;
        Paths = paths;
        _localizer = localizer;
        _ownership = services.Ownership;
        _services = services;
        _attributeService = services.Attributes ?? PortableItemAttributeService.Instance;
        UnblockCommand = new AsyncRelayCommand(UnblockAsync, () => _downloadMark is not null);
        Title = paths.Count == 1 ? Path.GetFileName(PathUtil.TrimTrailingSeparator(paths[0])) : localizer.Format("Status.Selected", paths.Count);
        IsSingleFile = paths.Count == 1 && File.Exists(paths[0]);
        if (IsSingleFile)
        {
            foreach (var kind in new[] { HashKind.Md5, HashKind.Sha1, HashKind.Sha256, HashKind.Sha512 })
                Hashes.Add(new HashRowViewModel(kind, paths[0]));
        }

        ComputeHashCommand = new AsyncRelayCommand<HashRowViewModel>(row => row?.ComputeAsync(_lifetime.Token) ?? Task.CompletedTask);
        var isFolder = paths.Count == 1 && Directory.Exists(paths[0]);
        if (paths.Count > 0 && paths.All(p => File.Exists(p) || Directory.Exists(p)))
            Attributes = new AttributesViewModel(paths, _attributeService, localizer, _lifetime.Token);
        IconKey = paths.Count > 1 ? "Multiple" : isFolder ? "Folder" : ItemCategories.FromExtension(Path.GetExtension(paths[0]).ToLowerInvariant()).ToString();

        if (paths.Count == 1 && (IsSingleFile || isFolder))
        {
            // Created here (cheap, nothing is read); Security, Signatures and Previous versions become visible once
            // the probe started by LoadAsync confirms they apply.
            var path = paths[0];
            _probePath = path;
            Security = new SecurityTabViewModel(path, isFolder, services.Security, localizer, _lifetime.Token);
            PreviousVersions = new PreviousVersionsTabViewModel(path, isFolder, services.PreviousVersions, localizer, _lifetime.Token);
            if (IsSingleFile)
            {
                Signatures = new SignaturesTabViewModel(path, services.Signatures, localizer, _lifetime.Token);
                Details = new DetailsTabViewModel(path, localizer, _lifetime.Token, services.Confirm);
                if (ShortcutFileReader.IsSupported(path))
                    Shortcut = new ShortcutTabViewModel(path, localizer, _lifetime.Token);
                if (services.Compatibility.IsSupported(path))
                    Compatibility = new CompatibilityTabViewModel(path, services.Compatibility, localizer);
            }

            if (isFolder && services.FolderIcons.IsSupported)
                FolderIcon = new FolderIconTabViewModel(path, services.FolderIcons, localizer, pickFile, _lifetime.Token);
            if (isFolder && services.FolderTemplates is { } templates)
                FolderTemplate = new FolderTemplateViewModel(path, templates, localizer);
        }
    }

    public ShortcutTabViewModel? Shortcut { get; }

    public CompatibilityTabViewModel? Compatibility { get; }

    public SignaturesTabViewModel? Signatures { get; }

    public SecurityTabViewModel? Security { get; }

    public DetailsTabViewModel? Details { get; }

    public PreviousVersionsTabViewModel? PreviousVersions { get; }

    public FolderIconTabViewModel? FolderIcon { get; }

    public bool HasShortcut => Shortcut is not null;

    /// <summary>"Shortcut", or "Web document" for Internet shortcuts.</summary>
    public string ShortcutHeader => Shortcut?.Header ?? string.Empty;

    public bool HasCompatibility => Compatibility is not null;

    /// <summary>The file carries a signature (decided by the probe).</summary>
    public bool HasSignatures
    {
        get => _hasSignatures;
        private set => SetProperty(ref _hasSignatures, value);
    }

    /// <summary>The item's file system keeps permissions (decided by the probe).</summary>
    public bool HasSecurity
    {
        get => _hasSecurity;
        private set => SetProperty(ref _hasSecurity, value);
    }

    public bool HasDetails => Details is not null;

    /// <summary>The item's volume can keep previous versions (decided by the probe).</summary>
    public bool HasPreviousVersions
    {
        get => _hasPreviousVersions;
        private set => SetProperty(ref _hasPreviousVersions, value);
    }

    public bool HasFolderIcon => FolderIcon is not null;

    /// <summary>"Optimize this folder for" (folders).</summary>
    public FolderTemplateViewModel? FolderTemplate { get; }

    public bool HasFolderTemplate => FolderTemplate is not null;

    /// <summary>The Customize tab: a folder's template and/or icon.</summary>
    public bool HasCustomize => HasFolderIcon || HasFolderTemplate;

    /// <summary>Attribute check boxes of the General tab (null for items that are gone).</summary>
    public AttributesViewModel? Attributes { get; }

    /// <summary>"This file came from another computer and might be blocked": the download mark, or null.</summary>
    public DownloadMark? DownloadMark
    {
        get => _downloadMark;
        private set
        {
            if (SetProperty(ref _downloadMark, value))
            {
                OnPropertyChanged(nameof(IsBlocked));
                OnPropertyChanged(nameof(DownloadSource));
                OnPropertyChanged(nameof(HasDownloadSource));
                UnblockCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool IsBlocked => _downloadMark is not null;

    /// <summary>Where the file was downloaded from, when recorded.</summary>
    public string DownloadSource => _downloadMark?.Source ?? _downloadMark?.Referrer ?? string.Empty;

    public bool HasDownloadSource => DownloadSource.Length > 0;

    /// <summary>The result of the last "Unblock" (shown under the General tab's security note).</summary>
    public string? UnblockMessage
    {
        get => _unblockMessage;
        private set
        {
            if (SetProperty(ref _unblockMessage, value))
                OnPropertyChanged(nameof(HasUnblockMessage));
        }
    }

    public bool HasUnblockMessage => !string.IsNullOrEmpty(_unblockMessage);

    /// <summary>Removes the download mark, so the file opens without the "downloaded from the Internet" warnings.</summary>
    public IAsyncRelayCommand UnblockCommand { get; }

    /// <summary>
    /// A tab became visible ("shortcut", "compatibility", "signatures", "security", "details", "versions",
    /// "customize"): its data is loaded once.
    /// </summary>
    public void OnTabSelected(string id)
    {
        _ = id switch
        {
            "shortcut" => Shortcut?.EnsureLoadedAsync() ?? Task.CompletedTask,
            "compatibility" => Compatibility?.EnsureLoadedAsync() ?? Task.CompletedTask,
            "signatures" => Signatures?.EnsureLoadedAsync() ?? Task.CompletedTask,
            "security" => Security?.EnsureLoadedAsync() ?? Task.CompletedTask,
            "details" => Details?.EnsureLoadedAsync() ?? Task.CompletedTask,
            "versions" => PreviousVersions?.EnsureLoadedAsync() ?? Task.CompletedTask,
            "customize" => FolderIcon?.EnsureLoadedAsync() ?? Task.CompletedTask,
            _ => Task.CompletedTask,
        };
    }

    public IReadOnlyList<string> Paths { get; }

    public string Title { get; }

    public string IconKey { get; }

    public bool IsSingleFile { get; }

    public ObservableCollection<HashRowViewModel> Hashes { get; } = [];

    public IAsyncRelayCommand<HashRowViewModel> ComputeHashCommand { get; }

    public IReadOnlyList<PropertyRow> General
    {
        get => _general;
        private set => SetProperty(ref _general, value);
    }

    public bool IsCalculating
    {
        get => _isCalculating;
        private set => SetProperty(ref _isCalculating, value);
    }

    /// <summary>
    /// Reads the General tab and, at the same time, decides which conditional tabs apply, reads the attribute check
    /// boxes and looks for a download mark.
    /// </summary>
    public async Task LoadAsync()
    {
        var probe = ProbeTabsAsync();
        var attributes = LoadAttributesAsync();
        var mark = LoadDownloadMarkAsync();
        IsCalculating = true;
        try
        {
            var token = _lifetime.Token;
            var unit = Paths.Count > 0 ? await QuietlyAsync(_attributeService.GetAllocationUnitAsync(Paths[0], token)).ConfigureAwait(true) : null;
            var allocated = IsSingleFile ? await QuietlyAsync(_attributeService.GetAllocatedSizeAsync(Paths[0], token)).ConfigureAwait(true) : null;
            General = await Task.Run(() => Build(unit ?? 0, allocated), token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            IsCalculating = false;
        }

        await Task.WhenAll(probe, attributes, mark).ConfigureAwait(true);
    }

    /// <summary>A platform query that may fail (a tool missing, a volume gone): its answer, or null.</summary>
    private static async Task<long?> QuietlyAsync(Task<long?> query)
    {
        try
        {
            return await query.ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private async Task LoadAttributesAsync()
    {
        if (Attributes is null)
            return;
        try
        {
            await Attributes.LoadAsync().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
        }
    }

    private async Task LoadDownloadMarkAsync()
    {
        if (!IsSingleFile)
            return;
        try
        {
            DownloadMark = await _attributeService.GetDownloadMarkAsync(Paths[0], _lifetime.Token).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or InvalidOperationException)
        {
        }
    }

    private async Task UnblockAsync()
    {
        if (!IsSingleFile)
            return;
        try
        {
            if (await _attributeService.RemoveDownloadMarkAsync(Paths[0], _lifetime.Token).ConfigureAwait(true))
            {
                DownloadMark = null;
                UnblockMessage = _localizer["Properties.Unblocked"];
            }
            else
            {
                UnblockMessage = _localizer["Properties.UnblockFailed"];
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            UnblockMessage = _localizer["Properties.UnblockFailed"] + " " + ex.Message;
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// One background pass over the item's volume and header: whether it keeps permissions and previous versions, and
    /// whether the file is signed. Independent of the folder size calculation, so the tabs appear at once.
    /// </summary>
    private async Task ProbeTabsAsync()
    {
        if (_probePath is not { } path)
            return;
        var token = _lifetime.Token;
        try
        {
            var signed = Signatures is not null ? _services.Signatures.HasSignatureAsync(path, token) : Task.FromResult(false);
            var (security, versions) = await Task.Run(() => (_services.Security.IsSupported(path), _services.PreviousVersions.IsSupported(path)), token).ConfigureAwait(true);
            HasSecurity = security;
            HasPreviousVersions = versions;
            HasSignatures = await signed.ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <param name="allocationUnit">Cluster size, for "Size on disk" of folders and several items (0: not shown).</param>
    /// <param name="allocatedFile">Size on disk of a single file, as the platform reports it (null: not shown).</param>
    private List<PropertyRow> Build(long allocationUnit, long? allocatedFile)
    {
        var culture = _localizer.Culture;
        var rows = new List<PropertyRow>();
        if (Paths.Count > 1)
        {
            long total = 0, allocatedTotal = 0;
            int files = 0, folders = 0;
            foreach (var path in Paths)
            {
                _lifetime.Token.ThrowIfCancellationRequested();
                if (Directory.Exists(path))
                {
                    var statistics = FolderStatisticsCalculator.Calculate(path, allocationUnit, cancellationToken: _lifetime.Token);
                    total += statistics.TotalBytes;
                    allocatedTotal += statistics.AllocatedBytes;
                    files += statistics.FileCount;
                    folders += statistics.FolderCount + 1;
                }
                else if (File.Exists(path))
                {
                    var length = new FileInfo(path).Length;
                    total += length;
                    allocatedTotal += ItemAttributes.RoundUp(length, allocationUnit);
                    files++;
                }
            }

            rows.Add(new PropertyRow(_localizer["Property.Size"], ByteSize.Format(total, culture)));
            if (allocationUnit > 0)
                rows.Add(new PropertyRow(_localizer["Property.SizeOnDisk"], ByteSize.Format(allocatedTotal, culture)));
            rows.Add(new PropertyRow(_localizer["Property.Contains"], _localizer.Format("Property.ContainsValue", files, folders)));
            rows.Add(new PropertyRow(_localizer["Property.Location"], Path.GetDirectoryName(Paths[0]) ?? string.Empty));
            return rows;
        }

        var single = Paths[0];
        FileSystemInfo info = Directory.Exists(single) ? new DirectoryInfo(single) : new FileInfo(single);
        var isDirectory = info is DirectoryInfo;
        rows.Add(new PropertyRow(_localizer["Property.Name"], info.Name));
        rows.Add(new PropertyRow(_localizer["Property.Location"], Path.GetDirectoryName(info.FullName) ?? info.FullName));

        if (isDirectory)
        {
            var statistics = FolderStatisticsCalculator.Calculate(single, allocationUnit, cancellationToken: _lifetime.Token);
            rows.Add(new PropertyRow(_localizer["Property.Size"], ByteSize.Format(statistics.TotalBytes, culture) + (statistics.IsPartial ? " *" : string.Empty)));
            if (allocationUnit > 0)
                rows.Add(new PropertyRow(_localizer["Property.SizeOnDisk"], ByteSize.Format(statistics.AllocatedBytes, culture)));
            rows.Add(new PropertyRow(_localizer["Property.Contains"], _localizer.Format("Property.ContainsValue", statistics.FileCount, statistics.FolderCount)));
        }
        else
        {
            var length = ((FileInfo)info).Length;
            rows.Add(new PropertyRow(_localizer["Property.Size"], $"{ByteSize.Format(length, culture)} ({length.ToString("N0", culture)} {_localizer["Units.Bytes"]})"));
            if (allocatedFile is { } onDisk)
                rows.Add(new PropertyRow(_localizer["Property.SizeOnDisk"], $"{ByteSize.Format(onDisk, culture)} ({onDisk.ToString("N0", culture)} {_localizer["Units.Bytes"]})"));
        }

        rows.Add(new PropertyRow(_localizer["Property.Created"], info.CreationTime.ToString("F", culture)));
        rows.Add(new PropertyRow(_localizer["Property.Modified"], info.LastWriteTime.ToString("F", culture)));
        rows.Add(new PropertyRow(_localizer["Property.Accessed"], info.LastAccessTime.ToString("F", culture)));
        if (info.LinkTarget is { } target)
            rows.Add(new PropertyRow(_localizer["Property.LinkTarget"], target));

        if (OperatingSystem.IsWindows())
        {
            var attributes = new List<string>();
            if ((info.Attributes & FileAttributes.ReadOnly) != 0)
                attributes.Add(_localizer["Attribute.ReadOnly"]);
            if ((info.Attributes & FileAttributes.Hidden) != 0)
                attributes.Add(_localizer["Attribute.Hidden"]);
            if ((info.Attributes & FileAttributes.System) != 0)
                attributes.Add(_localizer["Attribute.System"]);
            if ((info.Attributes & FileAttributes.Archive) != 0)
                attributes.Add(_localizer["Attribute.Archive"]);
            if ((info.Attributes & FileAttributes.Compressed) != 0)
                attributes.Add(_localizer["Attribute.Compressed"]);
            if ((info.Attributes & FileAttributes.Encrypted) != 0)
                attributes.Add(_localizer["Attribute.Encrypted"]);
            rows.Add(new PropertyRow(_localizer["Property.Attributes"], attributes.Count == 0 ? "—" : string.Join(", ", attributes)));
        }
        else
        {
            rows.Add(new PropertyRow(_localizer["Property.Permissions"], PermissionText.Format(info.UnixFileMode, isDirectory)));
        }

        var (owner, group) = _ownership.GetOwnership(single);
        if (owner is not null)
            rows.Add(new PropertyRow(_localizer["Property.Owner"], owner));
        if (group is not null)
            rows.Add(new PropertyRow(_localizer["Property.Group"], group));
        return rows;
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
