using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using Navigator.Core.IO;
using Navigator.Core.Platform;
using Navigator.Platform.Native;

namespace Navigator.Platform.FileLocks;

/// <summary>
/// Linux: open files never block a move there, but a running program ("text file busy") or a busy mount point does.
/// Reads the links /proc keeps per process; other users' processes are not readable and therefore not listed.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class LinuxFileLockInspector : ProcessFileLockInspector
{
    protected override void FindProcessIds(string path, HashSet<int> found, CancellationToken cancellationToken)
    {
        foreach (var process in Directory.EnumerateDirectories("/proc"))
        {
            if (cancellationToken.IsCancellationRequested)
                return;
            if (int.TryParse(Path.GetFileName(process.AsSpan()), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && Uses(process, path))
                found.Add(id);
        }
    }

    private static bool Uses(string process, string path)
    {
        try
        {
            if (PointsInto(process + "/cwd", path) || PointsInto(process + "/exe", path))
                return true;
            foreach (var descriptor in Directory.EnumerateFiles(process + "/fd"))
            {
                if (PointsInto(descriptor, path))
                    return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Exited, or owned by another user.
        }

        return false;
    }

    private static bool PointsInto(string link, string path)
        => new FileInfo(link).LinkTarget is { } target && target.StartsWith('/') && PathUtil.IsSameOrDescendant(path, target);

    protected override LockingProcessKind KindOf(Process process) => process.Id == 1 ? LockingProcessKind.System : LockingProcessKind.Application;

    protected override bool RequestClose(Process process) => UnixNative.Terminate(process.Id);
}
