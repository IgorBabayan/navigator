using System.IO.Compression;
using System.Text;
using Navigator.Core.Caching;
using Navigator.Core.IO;
using Navigator.Core.Navigation;

namespace Navigator.Core.Archives;

/// <summary>
/// Addresses of folders inside ZIP archives, browsed like server folders: <c>zip://&lt;archive&gt;/inner/path</c>. The
/// archive's full path travels as lower-case hex in the host part (addresses are case-folded there), so an address
/// survives history and session restore without any lookup table.
/// </summary>
public static class ArchiveAddress
{
    public const string Scheme = "zip";

    /// <summary>Archives opened as folders by a double-click. Office documents, JARs and the like are ZIPs too but open as files.</summary>
    public static bool CanBrowse(string? path) => path is not null && Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase);

    /// <summary>The address of <paramref name="innerPath"/> ("/" = the archive's root) inside <paramref name="archivePath"/>.</summary>
    public static string For(string archivePath, string innerPath = "/")
    {
        ArgumentException.ThrowIfNullOrEmpty(archivePath);
        var host = Convert.ToHexStringLower(Encoding.UTF8.GetBytes(Path.GetFullPath(archivePath)));
        return new RemoteAddress(Scheme, null, host, null, RemoteUri.NormalizePath(innerPath)).ToString();
    }

    /// <summary>Splits an address into the archive's path and the path inside it.</summary>
    public static bool TryParse(string? address, out string archivePath, out string innerPath)
    {
        archivePath = string.Empty;
        innerPath = "/";
        return RemoteUri.TryParse(address, out var parsed) && TryParse(parsed, out archivePath, out innerPath);
    }

    public static bool TryParse(RemoteAddress address, out string archivePath, out string innerPath)
    {
        ArgumentNullException.ThrowIfNull(address);
        archivePath = string.Empty;
        innerPath = address.Path;
        if (!address.Scheme.Equals(Scheme, StringComparison.OrdinalIgnoreCase) || address.Host.Length == 0 || address.Host.Length % 2 != 0)
            return false;
        try
        {
            archivePath = Encoding.UTF8.GetString(Convert.FromHexString(address.Host));
        }
        catch (FormatException)
        {
            return false;
        }

        return Path.IsPathFullyQualified(archivePath);
    }
}

/// <summary>One file or folder inside an archive.</summary>
/// <param name="EntryName">The archive entry holding the file's data; null for folders and implied folders.</param>
public sealed record ZipItem(string Name, bool IsDirectory, long Length, DateTime LastWriteTimeUtc, string? EntryName);

/// <summary>
/// The folder tree of a ZIP archive, built once from its central directory (no data is decompressed). Folders the
/// archive only implies ("a/b/c.txt" without an "a/" entry) exist too. Entries that would leave the archive ("../x",
/// absolute names) are left out. Indexes are cached by path, size and modification time, so browsing folder after
/// folder reads the directory once.
/// </summary>
public sealed class ZipFolderIndex
{
    private static readonly LruCache<string, ZipFolderIndex> Cache = new(8);
    private readonly Dictionary<string, Dictionary<string, ZipItem>> _folders = new(StringComparer.OrdinalIgnoreCase);

    private ZipFolderIndex()
    {
        _folders["/"] = new Dictionary<string, ZipItem>(StringComparer.OrdinalIgnoreCase);
    }

    public int Count { get; private set; }

    /// <summary>The (cached) index of an archive on disk.</summary>
    public static ZipFolderIndex Load(string archivePath)
    {
        var info = new FileInfo(archivePath);
        if (!info.Exists)
            throw new FileNotFoundException("The archive no longer exists.", archivePath);
        var key = string.Concat(info.FullName, "|", info.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), "|",
            info.LastWriteTimeUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (Cache.TryGet(key, out var cached))
            return cached;
        using var archive = ZipFile.OpenRead(archivePath);
        var index = Build(archive);
        Cache.Set(key, index);
        return index;
    }

    public static ZipFolderIndex Build(ZipArchive archive)
    {
        ArgumentNullException.ThrowIfNull(archive);
        var index = new ZipFolderIndex();
        foreach (var entry in archive.Entries)
        {
            if (SafePath(entry.FullName) is not { } path)
                continue;
            var isDirectory = entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\');
            var time = entry.LastWriteTime.UtcDateTime;
            if (isDirectory)
                index.AddFolder(path, time);
            else
                index.Add(path, new ZipItem(Name(path), false, entry.Length, time, entry.FullName));
        }

        return index;
    }

    /// <summary>The items of a folder, or null when the archive has no such folder.</summary>
    public IReadOnlyList<ZipItem>? List(string folder)
        => _folders.TryGetValue(RemoteUri.NormalizePath(folder), out var items) ? [.. items.Values] : null;

    /// <summary>One item (the root is a folder), or null.</summary>
    public ZipItem? Get(string path)
    {
        var normalized = RemoteUri.NormalizePath(path);
        if (normalized == "/")
            return new ZipItem(string.Empty, true, 0, default, null);
        return _folders.TryGetValue(Parent(normalized), out var items) && items.TryGetValue(Name(normalized), out var item) ? item : null;
    }

    private void Add(string path, ZipItem item)
    {
        var parent = Parent(path);
        AddFolder(parent, default);
        if (_folders[parent].TryAdd(item.Name, item))
            Count++;
    }

    private void AddFolder(string path, DateTime time)
    {
        if (path == "/")
            return;
        if (_folders.ContainsKey(path))
        {
            // An explicit folder entry may come after files inside it: it brings the folder's own date.
            if (time != default && _folders[Parent(path)].TryGetValue(Name(path), out var known) && known.LastWriteTimeUtc == default)
                _folders[Parent(path)][Name(path)] = known with { LastWriteTimeUtc = time };
            return;
        }

        _folders[path] = new Dictionary<string, ZipItem>(StringComparer.OrdinalIgnoreCase);
        var parent = Parent(path);
        AddFolder(parent, default);
        if (_folders[parent].TryAdd(Name(path), new ZipItem(Name(path), true, 0, time, null)))
            Count++;
    }

    /// <summary>"/a/b" for "a\b" or "a/b/", or null for names that would escape the archive.</summary>
    internal static string? SafePath(string entryName)
    {
        if (string.IsNullOrWhiteSpace(entryName))
            return null;
        var name = entryName.Replace('\\', '/');
        if (name.StartsWith('/') || (name.Length > 1 && name[1] == ':'))
            return null;
        var segments = name.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(s => s is "." or ".."))
            return null;
        return "/" + string.Join('/', segments);
    }

    private static string Parent(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash <= 0 ? "/" : path[..slash];
    }

    private static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];
}
