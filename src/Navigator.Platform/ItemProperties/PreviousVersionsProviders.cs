using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Navigator.Core.IO;
using Navigator.Core.Platform;

namespace Navigator.Platform.ItemProperties;

/// <summary>Linux and macOS: no Previous Versions tab (Explorer-only).</summary>
public sealed class UnsupportedPreviousVersionsProvider : IPreviousVersionsProvider
{
    public bool IsSupported(string path) => false;

    public Task<IReadOnlyList<PreviousVersion>> GetAsync(string path, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<PreviousVersion>>([]);

    public bool HasSystemPage => false;

    public bool OpenSystemPage(string path) => false;
}

/// <summary>
/// Windows: versions kept in volume shadow copies (restore points, scheduled shadow copies) — what Explorer's
/// "Previous Versions" page lists for local NTFS/ReFS volumes. The snapshots are found by listing the NT object
/// directory \Device (no administrator rights or VSS service calls are needed), matched to the item's volume by its
/// serial number (a snapshot is a block copy of its volume), and the item is looked up in each by its relative path.
/// Nothing is read until the tab is opened; listing costs one directory query plus one metadata lookup per snapshot.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class WindowsPreviousVersionsProvider : IPreviousVersionsProvider
{
    private const string DeviceDirectory = @"\Device";
    private const string GlobalRoot = @"\\?\GLOBALROOT\Device\";
    private const uint DirectoryQuery = 0x0001;
    private const int StatusMoreEntries = 0x00000105;
    private const int BufferSize = 64 * 1024;
    private const uint ShopFilePath = 0x2;

    public bool IsSupported(string path) => WindowsVolumes.Of(path) is { CanHaveSnapshots: true };

    public Task<IReadOnlyList<PreviousVersion>> GetAsync(string path, CancellationToken cancellationToken = default)
        => Task.Run(() => Get(path, cancellationToken), cancellationToken);

    public bool HasSystemPage => true;

    public bool OpenSystemPage(string path) => SHObjectProperties(0, ShopFilePath, path, "Previous Versions");

    private static IReadOnlyList<PreviousVersion> Get(string path, CancellationToken cancellationToken)
    {
        if (WindowsVolumes.Of(path) is not { } volume)
            return [];
        var isDirectory = Directory.Exists(path);
        var versions = new List<PreviousVersion>();
        foreach (var device in ShadowCopyDevices())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshotRoot = GlobalRoot + device + "\\";
            // Snapshots of other volumes are skipped; one whose serial cannot be read is still looked into.
            if (WindowsVolumes.Query(snapshotRoot) is { } snapshot && snapshot.SerialNumber != volume.SerialNumber)
                continue;
            if (PreviousVersionPaths.MapIntoSnapshot(snapshotRoot, volume.Root, path) is not { } candidate)
                continue;
            try
            {
                FileSystemInfo info = isDirectory ? new DirectoryInfo(candidate) : new FileInfo(candidate);
                if (info.Exists)
                    versions.Add(new PreviousVersion(candidate, info.LastWriteTimeUtc, isDirectory));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // A snapshot being deleted or not readable by this user.
            }
        }

        DateTime? current = null;
        try
        {
            current = isDirectory ? Directory.GetLastWriteTimeUtc(path) : File.GetLastWriteTimeUtc(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return PreviousVersionPaths.Distinct(versions, current);
    }

    /// <summary>"HarddiskVolumeShadowCopy1", "…2"… from the object directory \Device.</summary>
    private static List<string> ShadowCopyDevices()
    {
        var names = new List<string>();
        fixed (char* name = DeviceDirectory)
        {
            var unicode = new UnicodeString { Length = (ushort)(DeviceDirectory.Length * 2), MaximumLength = (ushort)(DeviceDirectory.Length * 2), Buffer = name };
            var attributes = new ObjectAttributes { Length = (uint)sizeof(ObjectAttributes), ObjectName = &unicode };
            if (NtOpenDirectoryObject(out var handle, DirectoryQuery, &attributes) < 0)
                return names;
            var buffer = NativeMemory.Alloc(BufferSize);
            try
            {
                uint context = 0;
                for (var restart = true; ; restart = false)
                {
                    var status = NtQueryDirectoryObject(handle, buffer, BufferSize, 0, restart ? (byte)1 : (byte)0, &context, null);
                    if (status < 0)
                        break;
                    for (var entry = (DirectoryInformation*)buffer; entry->Name.Buffer != null; entry++)
                    {
                        var entryName = new string(entry->Name.Buffer, 0, entry->Name.Length / 2);
                        if (PreviousVersionPaths.IsShadowCopyDevice(entryName))
                            names.Add(entryName);
                    }

                    if (status != StatusMoreEntries)
                        break;
                }
            }
            finally
            {
                NativeMemory.Free(buffer);
                _ = NtClose(handle);
            }
        }

        return names;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public char* Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public uint Length;
        public nint RootDirectory;
        public UnicodeString* ObjectName;
        public uint Attributes;
        public nint SecurityDescriptor;
        public nint SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DirectoryInformation
    {
        public UnicodeString Name;
        public UnicodeString TypeName;
    }

    [LibraryImport("ntdll.dll")]
    private static partial int NtOpenDirectoryObject(out nint handle, uint desiredAccess, ObjectAttributes* attributes);

    [LibraryImport("ntdll.dll")]
    private static partial int NtQueryDirectoryObject(nint handle, void* buffer, uint length, byte returnSingleEntry, byte restartScan, uint* context, uint* returnLength);

    [LibraryImport("ntdll.dll")]
    private static partial int NtClose(nint handle);

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SHObjectProperties(nint window, uint type, string objectName, string? page);
}
