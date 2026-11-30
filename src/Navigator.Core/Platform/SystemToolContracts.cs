namespace Navigator.Core.Platform;

/// <summary>The drive tools of Explorer's drive menu.</summary>
public enum DriveTool
{
    /// <summary>Format the drive (Windows' format dialog; GNOME Disks; Disk Utility).</summary>
    Format,

    /// <summary>Free up space (Windows Disk Cleanup; GNOME's Disk Usage Analyzer).</summary>
    CleanUp,

    /// <summary>Optimize and defragment (Windows).</summary>
    Optimize,

    /// <summary>Turn BitLocker on or manage it (Windows editions that have it).</summary>
    BitLocker,
}

/// <summary>Runs the system's own drive tools; the tools open their own windows.</summary>
public interface IDriveTools
{
    /// <summary>The tools this volume offers, in menu order. Cheap: no disk is touched.</summary>
    IReadOnlyList<DriveTool> GetTools(VolumeInfo volume);

    /// <summary>Opens a tool for the volume; false when it could not be started.</summary>
    /// <param name="ownerWindow">Native window handle that parents a system dialog (0 for none).</param>
    Task<bool> RunAsync(VolumeInfo volume, DriveTool tool, nint ownerWindow, CancellationToken cancellationToken = default);
}

/// <summary>Printing files and pinning items to the Start menu, the way the system does it.</summary>
public interface IItemVerbs
{
    /// <summary>The file can be sent to the default printer (Windows: its type has a "print" verb; elsewhere CUPS takes it).</summary>
    bool CanPrint(string path);

    Task<bool> PrintAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Programs, shortcuts and folders can be pinned to Start (Windows).</summary>
    bool CanPinToStart(string path, bool isDirectory);

    Task<bool> PinToStartAsync(string path, CancellationToken cancellationToken = default);
}

/// <summary>No drive tools, printing or pinning (unsupported platforms, tests).</summary>
public sealed class UnsupportedSystemTools : IDriveTools, IItemVerbs
{
    public static UnsupportedSystemTools Instance { get; } = new();

    public IReadOnlyList<DriveTool> GetTools(VolumeInfo volume) => [];

    public Task<bool> RunAsync(VolumeInfo volume, DriveTool tool, nint ownerWindow, CancellationToken cancellationToken = default) => Task.FromResult(false);

    public bool CanPrint(string path) => false;

    public Task<bool> PrintAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(false);

    public bool CanPinToStart(string path, bool isDirectory) => false;

    public Task<bool> PinToStartAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(false);
}

/// <summary>Which drives get which tools (decisions only, so they can be tested anywhere).</summary>
public static class DriveToolRules
{
    /// <summary>"D:\" → 'D'; null for anything that is not a drive letter root.</summary>
    public static char? DriveLetter(string root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var trimmed = root.TrimEnd('\\', '/');
        return trimmed.Length == 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':' ? char.ToUpperInvariant(trimmed[0]) : null;
    }

    /// <summary>
    /// Windows: lettered local disks get Disk Cleanup and Optimize (and BitLocker where installed); every one but the
    /// system drive can be formatted. Network, optical and RAM drives get none, nor does a drive that is not ready.
    /// </summary>
    public static IReadOnlyList<DriveTool> ForWindows(VolumeInfo volume, char systemDrive, bool hasCleanup, bool hasOptimize, bool hasBitLocker)
    {
        ArgumentNullException.ThrowIfNull(volume);
        if (volume.Kind is not (VolumeKind.Fixed or VolumeKind.Removable) || DriveLetter(volume.RootPath) is not { } letter)
            return [];
        var tools = new List<DriveTool>(4);
        if (letter != char.ToUpperInvariant(systemDrive))
            tools.Add(DriveTool.Format);
        if (!volume.IsReady)
            return tools;
        if (hasCleanup)
            tools.Add(DriveTool.CleanUp);
        if (hasOptimize)
            tools.Add(DriveTool.Optimize);
        if (hasBitLocker)
            tools.Add(DriveTool.BitLocker);
        return tools;
    }

    /// <summary>
    /// Linux: block devices other than the root file system can be formatted in GNOME Disks; any ready local volume
    /// can be examined in the Disk Usage Analyzer.
    /// </summary>
    public static IReadOnlyList<DriveTool> ForLinux(VolumeInfo volume, bool hasDisks, bool hasUsageAnalyzer, bool isBlockDevice)
    {
        ArgumentNullException.ThrowIfNull(volume);
        if (volume.Kind is not (VolumeKind.Fixed or VolumeKind.Removable))
            return [];
        var tools = new List<DriveTool>(2);
        if (hasDisks && isBlockDevice && volume.RootPath != "/")
            tools.Add(DriveTool.Format);
        if (hasUsageAnalyzer && volume.IsReady)
            tools.Add(DriveTool.CleanUp);
        return tools;
    }

    /// <summary>Types CUPS (Linux, macOS) prints out of the box: documents, text and pictures.</summary>
    public static bool IsPrintableByCups(string path)
        => Path.GetExtension(path).ToLowerInvariant() is ".pdf" or ".ps" or ".txt" or ".text" or ".log" or ".md" or ".csv"
            or ".jpg" or ".jpeg" or ".png" or ".gif" or ".tif" or ".tiff" or ".bmp";

    /// <summary>Program, shortcut or folder: what Windows lets the user pin to Start.</summary>
    public static bool IsPinnableToStart(string path, bool isDirectory)
        => isDirectory || Path.GetExtension(path).ToLowerInvariant() is ".exe" or ".lnk" or ".url" or ".appref-ms";
}
