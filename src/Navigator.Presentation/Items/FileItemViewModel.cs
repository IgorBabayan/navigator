using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Navigator.Core.Formatting;
using Navigator.Core.IO;
using Navigator.Core.Platform;
using Navigator.Presentation.Localization;

namespace Navigator.Presentation.Items;

/// <summary>Per-listing formatting choices shared by all rows (one instance per refresh, not per item).</summary>
/// <param name="localizer">Texts and culture.</param>
/// <param name="showExtensions">Settings → Files and folders → show file extensions.</param>
/// <param name="systemIcons">The OS icon source; null (or unsupported) keeps Navigator's own icons for every row.</param>
public sealed class ItemDisplayContext(Localizer localizer, bool showExtensions, ISystemIconProvider? systemIcons = null)
{
    /// <summary>Folder Options → names of encrypted files in green and of compressed files in blue.</summary>
    public bool ColorEncryptedAndCompressed { get; init; }

    private static readonly string FolderIcon = SystemIconKey.Stock(SystemIconKind.Folder);

    private readonly ISystemIconProvider? _systemIcons = systemIcons is { IsSupported: true } ? systemIcons : null;

    // One key string per file type for the whole listing, however many rows share it.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _typeKeys = new(StringComparer.OrdinalIgnoreCase);

    public Localizer Localizer { get; } = localizer;

    public bool ShowExtensions { get; } = showExtensions;

    public CultureInfo Culture => Localizer.Culture;

    /// <summary>
    /// The OS icon for an item: the shared folder icon, the shared icon of its file type, or — for types whose files
    /// carry their own picture (programs, shortcuts) — the item's own icon. Null when system icons are off.
    /// </summary>
    public string? SystemIconFor(FileEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (_systemIcons is null)
            return null;
        if (entry.IsDirectory)
        {
            // Windows reads a folder's desktop.ini (custom icon) only when the folder is marked read-only or system;
            // those few folders get their own icon, every other folder shares one. Costs no I/O: the flags come with the listing.
            return OperatingSystem.IsWindows() && !entry.IsRemote && (entry.Attributes & (FileAttributes.ReadOnly | FileAttributes.System)) != 0
                ? SystemIconKey.ForPath(entry.FullPath)
                : FolderIcon;
        }

        var extension = entry.Extension;
        if (!entry.IsRemote && _systemIcons.HasOwnIcon(extension))
            return SystemIconKey.ForPath(entry.FullPath);
        return _typeKeys.GetOrAdd(extension, SystemIconKey.ForFileType);
    }
}

public sealed record TagChip(string Id, string Name, string Color);

/// <summary>
/// One row/tile. Text columns are formatted lazily on first access (only realized, visible rows pay for it).
/// </summary>
public sealed class FileItemViewModel : ObservableObject
{
    private readonly ItemDisplayContext _context;
    private string? _typeText;
    private string? _sizeText;
    private string? _modifiedText;
    private string? _createdText;
    private string? _accessedText;
    private string? _attributesText;
    private ItemPropertyValues? _properties;
    private ItemPropertyKinds _propertiesLoaded;
    private CancellationTokenSource? _propertiesRequest;
    private bool _isSelected;
    private bool _isCut;
    private object? _thumbnail;
    private IReadOnlyList<TagChip> _tags = [];
    private long? _folderSize;
    private CancellationTokenSource? _thumbnailRequest;
    private int _thumbnailPixelSize;
    private int _requestedPixelSize;
    private PluginItemDecoration? _decoration;

    public FileItemViewModel(FileEntry entry, ItemDisplayContext context, TrashItem? trashItem = null)
    {
        Entry = entry;
        _context = context;
        TrashItem = trashItem;
        Category = entry.IsDirectory ? ItemCategory.Folder : entry.IsSymbolicLink && entry.Extension.Length == 0 ? ItemCategory.Link : ItemCategories.FromExtension(entry.Extension);
    }

    public FileEntry Entry { get; }

    /// <summary>Set when the row represents an item in the Trash.</summary>
    public TrashItem? TrashItem { get; }

    public string Name => Entry.Name;

    public string FullPath => Entry.FullPath;

    public bool IsDirectory => Entry.IsDirectory;

    public bool IsHiddenItem => Entry.IsHidden;

    /// <summary>The name is drawn in the "encrypted" color (EFS), when Folder Options ask for it.</summary>
    public bool IsEncryptedTint => _context.ColorEncryptedAndCompressed && (Entry.Attributes & FileAttributes.Encrypted) != 0;

    /// <summary>The name is drawn in the "compressed" color (NTFS compression); encryption wins when both are set.</summary>
    public bool IsCompressedTint => _context.ColorEncryptedAndCompressed && (Entry.Attributes & (FileAttributes.Compressed | FileAttributes.Encrypted)) == FileAttributes.Compressed;

    public bool IsSymbolicLink => Entry.IsSymbolicLink;

    public ItemCategory Category { get; }

    public string IconKey => Category.ToString();

    /// <summary>The icon the operating system shows for this item (see <see cref="ItemDisplayContext.SystemIconFor"/>); null keeps <see cref="IconKey"/>.</summary>
    public string? SystemIconKey => _context.SystemIconFor(Entry);

    public string DisplayName
    {
        get
        {
            if (TrashItem is not null || _context.ShowExtensions || Entry.IsDirectory || Entry.Extension.Length == 0 || Entry.IsDotFile)
                return TrashItem?.Name ?? Entry.Name;
            return Entry.Name[..^Entry.Extension.Length];
        }
    }

    public string TypeText => _typeText ??= Entry.IsDirectory
        ? _context.Localizer["Item.FolderType"]
        : Entry.Extension.Length == 0
            ? _context.Localizer["Item.FileType"]
            : _context.Localizer.Format("Item.ExtensionFileType", Entry.Extension[1..].ToUpperInvariant());

    public string SizeText => _sizeText ??= Entry.IsDirectory
        ? (_folderSize is { } size ? ByteSize.Format(size, _context.Culture, _context.Localizer["Units.Bytes"], _context.Localizer["Units.Byte"]) : string.Empty)
        : ByteSize.Format(Entry.Length, _context.Culture, _context.Localizer["Units.Bytes"], _context.Localizer["Units.Byte"]);

    public string ModifiedText => _modifiedText ??= FormatDate(Entry.LastWriteTimeUtc);

    public string CreatedText => _createdText ??= FormatDate(Entry.CreationTimeUtc);

    public string AccessedText => _accessedText ??= FormatDate(Entry.LastAccessTimeUtc);

    /// <summary>Explorer's attribute letters ("RHSA"…), from the listing itself.</summary>
    public string AttributesText => _attributesText ??= Entry.IsRemote ? string.Empty : ItemPropertyReader.FormatAttributes(Entry.Attributes);

    /// <summary>"1920 x 1080" for pictures and videos; empty until read (see <see cref="RequestProperties"/>) or when there is none.</summary>
    public string DimensionsText => _properties is { Width: { } width, Height: { } height } ? ItemPropertyReader.FormatDimensions(width, height) : string.Empty;

    /// <summary>"00:03:45" for audio and video; empty until read or when there is none.</summary>
    public string LengthText => _properties?.Length is { } length ? ItemPropertyReader.FormatLength(length) : string.Empty;

    /// <summary>Document authors, or the artist of a song; empty until read or when there is none.</summary>
    public string AuthorsText => _properties?.Authors ?? string.Empty;

    /// <summary>Second line of the Content layout: the type, then whatever in-file details are known ("JPG File · 4000 x 3000").</summary>
    public string ContentDetailText
    {
        get
        {
            if (_properties is null)
                return TypeText;
            var parts = new List<string>(4) { TypeText };
            foreach (var part in (string[])[DimensionsText, LengthText, AuthorsText])
            {
                if (part.Length > 0)
                    parts.Add(part);
            }

            return string.Join(" · ", parts);
        }
    }

    public string DeletedText => TrashItem?.DeletedAt is { } deleted ? deleted.LocalDateTime.ToString("g", _context.Culture) : string.Empty;

    public string OriginalLocationText => TrashItem is null ? string.Empty : Path.GetDirectoryName(TrashItem.OriginalPath) ?? string.Empty;

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    /// <summary>On the clipboard as "cut": drawn semi-transparent until pasted.</summary>
    public bool IsCut
    {
        get => _isCut;
        set
        {
            if (SetProperty(ref _isCut, value))
                OnPropertyChanged(nameof(ContentOpacity));
        }
    }

    public double ContentOpacity => _isCut ? 0.5 : Entry.IsHidden ? 0.65 : 1.0;

    public object? Thumbnail
    {
        get => _thumbnail;
        private set
        {
            if (SetProperty(ref _thumbnail, value))
                OnPropertyChanged(nameof(HasThumbnail));
        }
    }

    public bool HasThumbnail => _thumbnail is not null;

    public IReadOnlyList<TagChip> Tags
    {
        get => _tags;
        set
        {
            if (SetProperty(ref _tags, value))
                OnPropertyChanged(nameof(HasTags));
        }
    }

    public bool HasTags => _tags.Count > 0;

    /// <summary>Plugin columns and icon badge (folder decorators); null when no plugin says anything about the item.</summary>
    public PluginItemDecoration? Decoration
    {
        get => _decoration;
        set
        {
            if (Equals(_decoration, value))
                return;
            var badgeChanged = !Equals(_decoration?.Badge, value?.Badge);
            var nameIconChanged = !Equals(_decoration?.NameIcon, value?.NameIcon);
            _decoration = value;
            OnPropertyChanged(nameof(Decoration));
            if (badgeChanged)
            {
                OnPropertyChanged(nameof(BadgeIcon));
                OnPropertyChanged(nameof(BadgeTint));
            }

            if (nameIconChanged)
                OnPropertyChanged(nameof(NameIcon));
        }
    }

    /// <summary>Icon in front of the name (a cloud sync state); null for none.</summary>
    public Navigator.Plugins.PluginNameIcon? NameIcon => _decoration?.NameIcon;

    /// <summary>Icon catalog key of the badge drawn on the item's icon; null for none.</summary>
    public string? BadgeIcon => _decoration?.Badge?.IconKey;

    /// <summary>Color of the badge as "#RRGGBB"; null for the text color.</summary>
    public string? BadgeTint => _decoration?.Badge?.Tint;

    public void SetFolderSize(long bytes)
    {
        _folderSize = bytes;
        _sizeText = null;
        OnPropertyChanged(nameof(SizeText));
    }

    /// <summary>Pixel size the current <see cref="Thumbnail"/> was decoded at; 0 when there is none.</summary>
    public int ThumbnailPixelSize => _thumbnailPixelSize;

    /// <summary>
    /// Called when the row becomes visible. Loading is cancelled if the row scrolls away first,
    /// so fast scrolling through thousands of images never queues thousands of decodes.
    /// A thumbnail decoded for a smaller layout (Details → Large icons) is replaced by a sharper one; the smaller one
    /// stays on screen until it arrives. A larger one is kept for smaller layouts: scaling down stays sharp and costs no decode.
    /// </summary>
    public async void RequestThumbnail(Services.IThumbnailProvider provider, int pixelSize)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (_thumbnail is not null && _thumbnailPixelSize >= pixelSize)
            return;
        if (_thumbnailRequest is not null)
        {
            if (_requestedPixelSize >= pixelSize)
                return;
            CancelThumbnail(); // a smaller decode is under way: the bigger one supersedes it
        }

        // Remote entries would have to be downloaded first: they keep their type icon.
        if (Entry.IsRemote || !provider.CanCreateThumbnail(Entry))
            return;

        var request = new CancellationTokenSource();
        _thumbnailRequest = request;
        _requestedPixelSize = pixelSize;
        try
        {
            var result = await provider.GetThumbnailAsync(Entry, pixelSize, request.Token).ConfigureAwait(true);
            if (!request.IsCancellationRequested && result is not null)
            {
                _thumbnailPixelSize = pixelSize;
                Thumbnail = result;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            // Unreadable or undecodable image: keep the type icon (or the smaller thumbnail).
        }
        finally
        {
            if (ReferenceEquals(_thumbnailRequest, request))
            {
                _thumbnailRequest = null;
                _requestedPixelSize = 0;
            }
            request.Dispose();
        }
    }

    /// <summary>
    /// Called when a details row becomes visible while one of the in-file columns (dimensions, length, authors) is shown:
    /// reads the missing values on a background worker at "visible" priority. Rows that scroll away first cancel their
    /// read (<see cref="CancelProperties"/>), and values already read are never read again for this item.
    /// </summary>
    public async void RequestProperties(Core.Scheduling.BackgroundWorkScheduler scheduler, ItemPropertyKinds wanted)
    {
        ArgumentNullException.ThrowIfNull(scheduler);
        var missing = wanted & ~_propertiesLoaded;
        if (missing == ItemPropertyKinds.None || _propertiesRequest is not null || Entry.IsRemote || Entry.IsDirectory
            || !ItemPropertyReader.CanRead(Entry.Extension, missing))
            return;

        var request = new CancellationTokenSource();
        _propertiesRequest = request;
        var path = Entry.FullPath;
        try
        {
            var values = await scheduler.ScheduleAsync(Core.Scheduling.WorkPriority.Visible,
                token => ValueTask.FromResult(ItemPropertyReader.Read(path, missing, token)), request.Token).ConfigureAwait(true);
            if (request.IsCancellationRequested)
                return;
            _propertiesLoaded |= missing;
            var merged = _properties is { } known
                ? new ItemPropertyValues(values.Width ?? known.Width, values.Height ?? known.Height, values.Length ?? known.Length, values.Authors ?? known.Authors)
                : values;
            if (merged == _properties)
                return;
            _properties = merged;
            OnPropertyChanged(nameof(DimensionsText));
            OnPropertyChanged(nameof(LengthText));
            OnPropertyChanged(nameof(AuthorsText));
            OnPropertyChanged(nameof(ContentDetailText));
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_propertiesRequest, request))
                _propertiesRequest = null;
            request.Dispose();
        }
    }

    /// <summary>Row scrolled out of view: drop its pending in-file read.</summary>
    public void CancelProperties()
    {
        var request = _propertiesRequest;
        _propertiesRequest = null;
        try
        {
            request?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>Row scrolled out of view: cancel any pending thumbnail work.</summary>
    public void CancelThumbnail()
    {
        var request = _thumbnailRequest;
        _thumbnailRequest = null;
        _requestedPixelSize = 0;
        try
        {
            request?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private string FormatDate(DateTime utc)
        => utc <= DateTime.MinValue.AddDays(1) || utc.Year < 1980 ? string.Empty : utc.ToLocalTime().ToString("g", _context.Culture);

    public override string ToString() => Name;
}

/// <summary>
/// What the folder decorators of plugins say about one item: the badge on its icon, the icon before its name and the texts of the plugin columns,
/// keyed "{decorator id}.{column id}". Immutable; equal decorations compare equal, so re-applying unchanged results
/// raises no property changes and redraws nothing.
/// </summary>
public sealed class PluginItemDecoration : IEquatable<PluginItemDecoration>
{
    public static readonly IReadOnlyDictionary<string, string> NoCells = new Dictionary<string, string>(0);

    public PluginItemDecoration(Navigator.Plugins.PluginBadge? badge, IReadOnlyDictionary<string, string>? cells, Navigator.Plugins.PluginNameIcon? nameIcon = null)
    {
        Badge = badge;
        NameIcon = nameIcon;
        Cells = cells is { Count: > 0 } ? cells : NoCells;
    }

    public Navigator.Plugins.PluginBadge? Badge { get; }

    public Navigator.Plugins.PluginNameIcon? NameIcon { get; }

    public IReadOnlyDictionary<string, string> Cells { get; }

    public string CellText(string columnKey) => Cells.TryGetValue(columnKey, out var text) ? text : string.Empty;

    public bool Equals(PluginItemDecoration? other)
    {
        if (ReferenceEquals(this, other))
            return true;
        if (other is null || !Equals(Badge, other.Badge) || !Equals(NameIcon, other.NameIcon) || Cells.Count != other.Cells.Count)
            return false;
        foreach (var (key, text) in Cells)
        {
            if (!other.Cells.TryGetValue(key, out var theirs) || !string.Equals(text, theirs, StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    public override bool Equals(object? obj) => Equals(obj as PluginItemDecoration);

    public override int GetHashCode() => HashCode.Combine(Badge, NameIcon, Cells.Count);
}

/// <summary>Header row inserted in front of each group when grouping is on.</summary>
public sealed class GroupHeaderViewModel(string title, int count)
{
    public string Title { get; } = title;

    public int Count { get; } = count;
}

/// <summary>One row of tiles for the icon/grid layouts (rows are virtualized; tiles inside a row are few).</summary>
public sealed class TileRowViewModel(IReadOnlyList<FileItemViewModel> items)
{
    public IReadOnlyList<FileItemViewModel> Items { get; } = items;
}
