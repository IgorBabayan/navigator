using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Navigator.Platform.ItemProperties;

/// <summary>The volume an item lives on (Windows): its mount point, serial number, file system and capabilities.</summary>
internal readonly record struct WindowsVolumeInfo(string Root, uint SerialNumber, uint Flags, string FileSystem)
{
    /// <summary>FILE_PERSISTENT_ACLS: the file system stores ACLs (NTFS, ReFS; not FAT or exFAT).</summary>
    public bool HasPermissions => (Flags & 0x8) != 0;

    /// <summary>File systems Volume Shadow Copy can snapshot.</summary>
    public bool CanHaveSnapshots
        => FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase) || FileSystem.Equals("ReFS", StringComparison.OrdinalIgnoreCase);
}

[SupportedOSPlatform("windows")]
internal static unsafe partial class WindowsVolumes
{
    /// <summary>The volume of <paramref name="path"/> (a mounted folder's own volume, not the drive's); null when it cannot be read.</summary>
    public static WindowsVolumeInfo? Of(string path)
    {
        var buffer = stackalloc char[1024];
        return GetVolumePathNameW(path, buffer, 1024) ? Query(new string(buffer)) : null;
    }

    /// <summary>GetVolumeInformationW for a root with its trailing backslash ("C:\", "\\server\share\", "\\?\GLOBALROOT\Device\…\").</summary>
    public static WindowsVolumeInfo? Query(string root)
    {
        var fileSystem = stackalloc char[64];
        uint serial, maxComponent, flags;
        if (!GetVolumeInformationW(root, null, 0, &serial, &maxComponent, &flags, fileSystem, 64))
            return null;
        return new WindowsVolumeInfo(root, serial, flags, new string(fileSystem));
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumePathNameW(string fileName, char* volumePath, uint length);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumeInformationW(string rootPath, char* volumeName, uint volumeNameSize, uint* serialNumber, uint* maxComponentLength, uint* flags, char* fileSystemName, uint fileSystemNameSize);
}
