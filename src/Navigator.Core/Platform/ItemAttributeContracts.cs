using System.Globalization;

namespace Navigator.Core.Platform;

/// <summary>Attributes the Properties window can change for an item on this platform and volume.</summary>
[Flags]
public enum EditableAttributes
{
    None = 0,
    ReadOnly = 1,
    Hidden = 2,

    /// <summary>"File is ready for archiving" (Windows).</summary>
    Archive = 4,

    /// <summary>"Allow this file to have contents indexed" (Windows: the inverse of NotContentIndexed).</summary>
    Indexed = 8,

    /// <summary>NTFS compression ("Compress contents to save disk space").</summary>
    Compressed = 16,

    /// <summary>EFS encryption ("Encrypt contents to secure data").</summary>
    Encrypted = 32,
}

/// <summary>
/// "This file came from another computer": the mark a browser or mail client leaves on downloads (Windows: the
/// Zone.Identifier stream). <see cref="Source"/> is the URL it came from, when recorded.
/// </summary>
public sealed record DownloadMark(int? ZoneId, string? Source, string? Referrer);

/// <summary>Attribute editing, size on disk and download marks for the Properties window.</summary>
public interface IItemAttributeService
{
    /// <summary>What can be changed for <paramref name="path"/> (depends on the platform and the file system).</summary>
    EditableAttributes GetEditable(string path);

    /// <summary>Allocation unit (cluster) of the volume holding <paramref name="path"/>, in bytes; null when unknown.</summary>
    Task<long?> GetAllocationUnitAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Space the file takes on disk (compressed or sparse files take less); null when unknown.</summary>
    Task<long?> GetAllocatedSizeAsync(string file, CancellationToken cancellationToken = default);

    /// <summary>Turns NTFS compression of the item (not its contents) on or off.</summary>
    Task SetCompressedAsync(string path, bool compressed, CancellationToken cancellationToken = default);

    /// <summary>Encrypts or decrypts the item with EFS.</summary>
    Task SetEncryptedAsync(string path, bool encrypted, CancellationToken cancellationToken = default);

    /// <summary>The download mark of a file, or null when it has none (or the platform keeps none).</summary>
    Task<DownloadMark?> GetDownloadMarkAsync(string file, CancellationToken cancellationToken = default);

    /// <summary>"Unblock": removes the download mark. True when the file has no mark afterwards.</summary>
    Task<bool> RemoveDownloadMarkAsync(string file, CancellationToken cancellationToken = default);
}

/// <summary>A platform without any of it: read-only stays editable (portable), nothing else is offered.</summary>
public sealed class PortableItemAttributeService : IItemAttributeService
{
    public static PortableItemAttributeService Instance { get; } = new();

    public EditableAttributes GetEditable(string path) => EditableAttributes.ReadOnly;

    public Task<long?> GetAllocationUnitAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult<long?>(null);

    public Task<long?> GetAllocatedSizeAsync(string file, CancellationToken cancellationToken = default) => Task.FromResult<long?>(null);

    public Task SetCompressedAsync(string path, bool compressed, CancellationToken cancellationToken = default) => throw new PlatformNotSupportedException();

    public Task SetEncryptedAsync(string path, bool encrypted, CancellationToken cancellationToken = default) => throw new PlatformNotSupportedException();

    public Task<DownloadMark?> GetDownloadMarkAsync(string file, CancellationToken cancellationToken = default) => Task.FromResult<DownloadMark?>(null);

    public Task<bool> RemoveDownloadMarkAsync(string file, CancellationToken cancellationToken = default) => Task.FromResult(true);
}

/// <summary>Reads Windows' Zone.Identifier stream ("[ZoneTransfer]", ZoneId=3, HostUrl=…, ReferrerUrl=…).</summary>
public static class ZoneIdentifier
{
    /// <summary>The mark described by the stream's text; null when it names no zone of the Internet kind or worse.</summary>
    public static DownloadMark? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        int? zone = null;
        string? host = null, referrer = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            var equals = line.IndexOf('=', StringComparison.Ordinal);
            if (equals <= 0)
                continue;
            var key = line[..equals].Trim();
            var value = line[(equals + 1)..].Trim();
            if (key.Equals("ZoneId", StringComparison.OrdinalIgnoreCase) && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
                zone = id;
            else if (key.Equals("HostUrl", StringComparison.OrdinalIgnoreCase) && value.Length > 0)
                host = value;
            else if (key.Equals("ReferrerUrl", StringComparison.OrdinalIgnoreCase) && value.Length > 0)
                referrer = value;
        }

        // Zones: 0 local computer, 1 intranet, 2 trusted sites, 3 Internet, 4 restricted sites. Explorer blocks 3 and 4.
        return zone is >= 3 ? new DownloadMark(zone, host, referrer) : null;
    }
}
