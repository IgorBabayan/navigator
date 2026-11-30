using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Navigator.Core.IO;
using Navigator.Core.Platform;

namespace Navigator.Platform.ItemProperties;

/// <summary>
/// Windows: read-only (files), hidden, archive and indexing through the attributes; compression and encryption where the
/// volume supports them (compact.exe and EFS); size on disk from GetCompressedFileSizeW rounded to the cluster; the
/// download mark is the file's Zone.Identifier stream.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed partial class WindowsItemAttributeService : IItemAttributeService
{
    private const uint FileFileCompression = 0x10;
    private const uint FileSupportsEncryption = 0x20000;
    private const string ZoneStream = ":Zone.Identifier";
    private static readonly TimeSpan CompactTimeout = TimeSpan.FromMinutes(2);

    public EditableAttributes GetEditable(string path)
    {
        // A folder's read-only flag means something else to Explorer (customized folder), so it is not offered there.
        var editable = EditableAttributes.Hidden | EditableAttributes.Archive | EditableAttributes.Indexed;
        if (!Directory.Exists(path))
            editable |= EditableAttributes.ReadOnly;
        if (WindowsVolumes.Of(path) is { } volume)
        {
            if ((volume.Flags & FileFileCompression) != 0)
                editable |= EditableAttributes.Compressed;
            if ((volume.Flags & FileSupportsEncryption) != 0)
                editable |= EditableAttributes.Encrypted;
        }

        return editable;
    }

    public Task<long?> GetAllocationUnitAsync(string path, CancellationToken cancellationToken = default)
        => Task.Run(() => ClusterSize(path), cancellationToken);

    public Task<long?> GetAllocatedSizeAsync(string file, CancellationToken cancellationToken = default)
        => Task.Run(() => AllocatedSize(file), cancellationToken);

    private static unsafe long? AllocatedSize(string file)
    {
        uint high;
        var low = GetCompressedFileSizeW(file, &high);
        if (low == uint.MaxValue && Marshal.GetLastPInvokeError() != 0)
            return null;
        var size = ((long)high << 32) | low;
        return ItemAttributes.RoundUp(size, ClusterSize(file) ?? 0);
    }

    public async Task SetCompressedAsync(string path, bool compressed, CancellationToken cancellationToken = default)
    {
        // compact.exe sets the item's own compression (a folder's: what new files in it get), never its contents here.
        var result = await ProcessRunner.RunCapturingAsync("compact.exe", [compressed ? "/c" : "/u", "/i", "/q", path], CompactTimeout, cancellationToken).ConfigureAwait(false)
            ?? throw new IOException("compact.exe could not be started.");
        if (result.ExitCode != 0)
            throw new IOException(string.IsNullOrWhiteSpace(result.Error) ? result.Output.Trim() : result.Error.Trim());
    }

    public Task SetEncryptedAsync(string path, bool encrypted, CancellationToken cancellationToken = default)
        => Task.Run(() =>
        {
            if (encrypted)
                File.Encrypt(path);
            else
                File.Decrypt(path);
        }, cancellationToken);

    public Task<DownloadMark?> GetDownloadMarkAsync(string file, CancellationToken cancellationToken = default)
        => Task.Run(() =>
        {
            try
            {
                return ZoneIdentifier.Parse(File.ReadAllText(file + ZoneStream));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return null; // no stream (the usual case), or a file system without streams (FAT)
            }
        }, cancellationToken);

    public Task<bool> RemoveDownloadMarkAsync(string file, CancellationToken cancellationToken = default)
        => Task.Run(() =>
        {
            try
            {
                File.Delete(file + ZoneStream);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return false;
            }
        }, cancellationToken);

    private static unsafe long? ClusterSize(string path)
    {
        if (WindowsVolumes.Of(path) is not { } volume)
            return null;
        uint sectorsPerCluster, bytesPerSector, freeClusters, totalClusters;
        return GetDiskFreeSpaceW(volume.Root, &sectorsPerCluster, &bytesPerSector, &freeClusters, &totalClusters)
            ? (long)sectorsPerCluster * bytesPerSector
            : null;
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial uint GetCompressedFileSizeW(string fileName, uint* fileSizeHigh);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetDiskFreeSpaceW(string rootPath, uint* sectorsPerCluster, uint* bytesPerSector, uint* freeClusters, uint* totalClusters);
}

/// <summary>
/// macOS: read-only and hidden (the Finder's hidden flag); size on disk from <c>stat</c>; the download mark is the
/// com.apple.quarantine attribute, which "Unblock" removes with <c>xattr</c>.
/// </summary>
[SupportedOSPlatform("macos")]
internal sealed class MacItemAttributeService : IItemAttributeService
{
    private const string Quarantine = "com.apple.quarantine";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public EditableAttributes GetEditable(string path)
        => EditableAttributes.Hidden | (Directory.Exists(path) ? EditableAttributes.None : EditableAttributes.ReadOnly);

    /// <summary>APFS and HFS+ allocate in 4 KB blocks.</summary>
    public Task<long?> GetAllocationUnitAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult<long?>(4096);

    public async Task<long?> GetAllocatedSizeAsync(string file, CancellationToken cancellationToken = default)
    {
        var output = await ProcessRunner.RunForOutputAsync("/usr/bin/stat", ["-f", "%b", file], Timeout, cancellationToken).ConfigureAwait(false);
        return UnixStat.ParseBlocks(output, blockSize: 512);
    }

    public Task SetCompressedAsync(string path, bool compressed, CancellationToken cancellationToken = default) => throw new PlatformNotSupportedException();

    public Task SetEncryptedAsync(string path, bool encrypted, CancellationToken cancellationToken = default) => throw new PlatformNotSupportedException();

    public async Task<DownloadMark?> GetDownloadMarkAsync(string file, CancellationToken cancellationToken = default)
    {
        var result = await ProcessRunner.RunCapturingAsync("/usr/bin/xattr", ["-p", Quarantine, file], Timeout, cancellationToken).ConfigureAwait(false);
        return result is { ExitCode: 0 } found ? ZoneIdentifier.ParseQuarantine(found.Output) : null;
    }

    public async Task<bool> RemoveDownloadMarkAsync(string file, CancellationToken cancellationToken = default)
    {
        await ProcessRunner.RunCapturingAsync("/usr/bin/xattr", ["-d", Quarantine, file], Timeout, cancellationToken).ConfigureAwait(false);
        return await GetDownloadMarkAsync(file, cancellationToken).ConfigureAwait(false) is null;
    }
}

/// <summary>Linux: read-only (the write permission bits); size on disk and block size from GNU <c>stat</c>. No download marks.</summary>
[SupportedOSPlatform("linux")]
internal sealed class LinuxItemAttributeService : IItemAttributeService
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public EditableAttributes GetEditable(string path) => Directory.Exists(path) ? EditableAttributes.None : EditableAttributes.ReadOnly;

    public async Task<long?> GetAllocationUnitAsync(string path, CancellationToken cancellationToken = default)
    {
        var output = await ProcessRunner.RunForOutputAsync("stat", ["-f", "-c", "%S", path], Timeout, cancellationToken).ConfigureAwait(false);
        return long.TryParse(output?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var unit) && unit > 0 ? unit : null;
    }

    public async Task<long?> GetAllocatedSizeAsync(string file, CancellationToken cancellationToken = default)
    {
        var output = await ProcessRunner.RunForOutputAsync("stat", ["-c", "%b %B", file], Timeout, cancellationToken).ConfigureAwait(false);
        return UnixStat.ParseBlocks(output, blockSize: null);
    }

    public Task SetCompressedAsync(string path, bool compressed, CancellationToken cancellationToken = default) => throw new PlatformNotSupportedException();

    public Task SetEncryptedAsync(string path, bool encrypted, CancellationToken cancellationToken = default) => throw new PlatformNotSupportedException();

    public Task<DownloadMark?> GetDownloadMarkAsync(string file, CancellationToken cancellationToken = default) => Task.FromResult<DownloadMark?>(null);

    public Task<bool> RemoveDownloadMarkAsync(string file, CancellationToken cancellationToken = default) => Task.FromResult(true);
}

/// <summary>Parses <c>stat</c> block counts.</summary>
internal static class UnixStat
{
    /// <summary>"8" (with a known block size) or "8 512" (blocks and block size) → bytes; null when unreadable.</summary>
    public static long? ParseBlocks(string? output, long? blockSize)
    {
        var parts = output?.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts is not { Length: > 0 } || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var blocks))
            return null;
        var size = blockSize;
        if (size is null && parts.Length > 1 && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var stated))
            size = stated;
        return size is > 0 ? blocks * size : null;
    }
}
