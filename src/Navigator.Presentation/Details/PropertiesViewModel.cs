using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Navigator.Core.Formatting;
using Navigator.Core.Hashing;
using Navigator.Core.IO;
using Navigator.Core.Platform;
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
public sealed record PropertiesServices(
    Localizer Localizer,
    IFileOwnershipProvider Ownership,
    ISecurityInfoProvider Security,
    ISignatureVerifier Signatures,
    IAppCompatibilityStore Compatibility,
    IFolderIconService FolderIcons,
    IPreviousVersionsProvider PreviousVersions);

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
    private IReadOnlyList<PropertyRow> _general = [];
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
        Title = paths.Count == 1 ? Path.GetFileName(PathUtil.TrimTrailingSeparator(paths[0])) : localizer.Format("Status.Selected", paths.Count);
        IsSingleFile = paths.Count == 1 && File.Exists(paths[0]);
        if (IsSingleFile)
        {
            foreach (var kind in new[] { HashKind.Md5, HashKind.Sha1, HashKind.Sha256, HashKind.Sha512 })
                Hashes.Add(new HashRowViewModel(kind, paths[0]));
        }

        ComputeHashCommand = new AsyncRelayCommand<HashRowViewModel>(row => row?.ComputeAsync(_lifetime.Token) ?? Task.CompletedTask);
        var isFolder = paths.Count == 1 && Directory.Exists(paths[0]);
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
                Details = new DetailsTabViewModel(path, localizer, _lifetime.Token);
                if (ShortcutFileReader.IsSupported(path))
                    Shortcut = new ShortcutTabViewModel(path, localizer, _lifetime.Token);
                if (services.Compatibility.IsSupported(path))
                    Compatibility = new CompatibilityTabViewModel(path, services.Compatibility, localizer);
            }

            if (isFolder && services.FolderIcons.IsSupported)
                FolderIcon = new FolderIconTabViewModel(path, services.FolderIcons, localizer, pickFile, _lifetime.Token);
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

    /// <summary>Reads the General tab and, at the same time, decides which conditional tabs apply.</summary>
    public async Task LoadAsync()
    {
        var probe = ProbeTabsAsync();
        IsCalculating = true;
        try
        {
            General = await Task.Run(Build, _lifetime.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            IsCalculating = false;
        }

        await probe.ConfigureAwait(true);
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

    private List<PropertyRow> Build()
    {
        var culture = _localizer.Culture;
        var rows = new List<PropertyRow>();
        if (Paths.Count > 1)
        {
            long total = 0;
            int files = 0, folders = 0;
            foreach (var path in Paths)
            {
                _lifetime.Token.ThrowIfCancellationRequested();
                if (Directory.Exists(path))
                {
                    var statistics = FolderStatisticsCalculator.Calculate(path, cancellationToken: _lifetime.Token);
                    total += statistics.TotalBytes;
                    files += statistics.FileCount;
                    folders += statistics.FolderCount + 1;
                }
                else if (File.Exists(path))
                {
                    total += new FileInfo(path).Length;
                    files++;
                }
            }

            rows.Add(new PropertyRow(_localizer["Property.Size"], ByteSize.Format(total, culture)));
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
            var statistics = FolderStatisticsCalculator.Calculate(single, cancellationToken: _lifetime.Token);
            rows.Add(new PropertyRow(_localizer["Property.Size"], ByteSize.Format(statistics.TotalBytes, culture) + (statistics.IsPartial ? " *" : string.Empty)));
            rows.Add(new PropertyRow(_localizer["Property.Contains"], _localizer.Format("Property.ContainsValue", statistics.FileCount, statistics.FolderCount)));
        }
        else
        {
            var length = ((FileInfo)info).Length;
            rows.Add(new PropertyRow(_localizer["Property.Size"], $"{ByteSize.Format(length, culture)} ({length.ToString("N0", culture)} {_localizer["Units.Bytes"]})"));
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
