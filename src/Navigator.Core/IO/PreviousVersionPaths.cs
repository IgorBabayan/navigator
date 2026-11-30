using System.Globalization;
using Navigator.Core.Platform;

namespace Navigator.Core.IO;

/// <summary>Platform-neutral parts of the Previous Versions tab: snapshot device names, path mapping, de-duplication.</summary>
public static class PreviousVersionPaths
{
    private const string ShadowCopyPrefix = "HarddiskVolumeShadowCopy";

    /// <summary>"HarddiskVolumeShadowCopy12" (an entry of the NT object directory \Device).</summary>
    public static bool IsShadowCopyDevice(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.Length <= ShadowCopyPrefix.Length || !name.StartsWith(ShadowCopyPrefix, StringComparison.Ordinal))
            return false;
        foreach (var c in name.AsSpan(ShadowCopyPrefix.Length))
        {
            if (!char.IsAsciiDigit(c))
                return false;
        }

        return true;
    }

    /// <summary>
    /// The item's path inside a snapshot of its volume: <paramref name="volumeRoot"/> ("C:\", or a folder a volume is
    /// mounted on) is replaced by <paramref name="snapshotRoot"/>. Null when the item is not on that volume.
    /// </summary>
    public static string? MapIntoSnapshot(string snapshotRoot, string volumeRoot, string path)
    {
        ArgumentNullException.ThrowIfNull(snapshotRoot);
        ArgumentNullException.ThrowIfNull(volumeRoot);
        ArgumentNullException.ThrowIfNull(path);
        var root = volumeRoot.TrimEnd('\\', '/');
        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase) || (path.Length > root.Length && path[root.Length] is not ('\\' or '/')))
            return null;
        var relative = path[root.Length..].Trim('\\', '/');
        var snapshot = snapshotRoot.TrimEnd('\\', '/');
        return relative.Length == 0 ? snapshot + "\\" : snapshot + "\\" + relative;
    }

    /// <summary>
    /// Versions as Explorer lists them: newest first, one per distinct modification time, without those identical to
    /// the current item.
    /// </summary>
    public static IReadOnlyList<PreviousVersion> Distinct(IEnumerable<PreviousVersion> versions, DateTime? currentModifiedUtc)
    {
        ArgumentNullException.ThrowIfNull(versions);
        var result = new List<PreviousVersion>();
        var seen = new HashSet<DateTime>();
        if (currentModifiedUtc is { } current)
            seen.Add(current);
        foreach (var version in versions.OrderByDescending(v => v.ModifiedUtc))
        {
            if (seen.Add(version.ModifiedUtc))
                result.Add(version);
        }

        return result;
    }

    /// <summary>
    /// Where "Restore a copy" puts a version: next to the item, "report (2026-11-30 11-17).docx", with " (2)", " (3)"…
    /// when that name is taken.
    /// </summary>
    public static string RestoredCopyPath(string path, DateTime modifiedLocal, bool isDirectory, Func<string, bool> exists)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(exists);
        path = PathUtil.TrimTrailingSeparator(path);
        var folder = Path.GetDirectoryName(path) ?? string.Empty;
        var name = Path.GetFileName(path);
        var extension = isDirectory ? string.Empty : Path.GetExtension(name);
        var stem = name[..^extension.Length];
        var stamp = modifiedLocal.ToString("yyyy-MM-dd HH-mm", CultureInfo.InvariantCulture);
        var candidate = Path.Combine(folder, $"{stem} ({stamp}){extension}");
        for (var counter = 2; exists(candidate); counter++)
            candidate = Path.Combine(folder, $"{stem} ({stamp}) ({counter}){extension}");
        return candidate;
    }
}
