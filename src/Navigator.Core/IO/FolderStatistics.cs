using System.IO.Enumeration;

namespace Navigator.Core.IO;

/// <param name="AllocatedBytes">"Size on disk": each file rounded up to the allocation unit given to the calculator (the total when none was).</param>
public readonly record struct FolderStatistics(long TotalBytes, int FileCount, int FolderCount, bool IsPartial, long AllocatedBytes = 0);

/// <summary>Recursive folder size (Properties, "View size", optional size column). Never follows links.</summary>
public static class FolderStatisticsCalculator
{
    private static readonly EnumerationOptions Options = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = true,
        AttributesToSkip = 0,
        ReturnSpecialDirectories = false,
    };

    public static FolderStatistics Calculate(string path, IProgress<FolderStatistics>? progress = null, CancellationToken cancellationToken = default)
        => Calculate(path, allocationUnit: 0, progress, cancellationToken);

    /// <param name="path">Folder to measure.</param>
    /// <param name="allocationUnit">Cluster size of the volume, for <see cref="FolderStatistics.AllocatedBytes"/>; 0 when unknown.</param>
    /// <param name="progress">Partial results while counting.</param>
    /// <param name="cancellationToken">Stops the walk.</param>
    public static FolderStatistics Calculate(string path, long allocationUnit, IProgress<FolderStatistics>? progress = null, CancellationToken cancellationToken = default)
    {
        long bytes = 0, allocated = 0;
        int files = 0, folders = 0;
        var partial = false;
        var lastReport = Environment.TickCount64;

        try
        {
            var enumerable = new FileSystemEnumerable<(bool IsDirectory, long Length)>(
                path,
                static (ref FileSystemEntry e) => (e.IsDirectory, e.IsDirectory || (e.Attributes & FileAttributes.ReparsePoint) != 0 ? 0 : e.Length),
                Options)
            {
                ShouldRecursePredicate = static (ref FileSystemEntry e) => (e.Attributes & FileAttributes.ReparsePoint) == 0,
            };

            foreach (var (isDirectory, length) in enumerable)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (isDirectory)
                {
                    folders++;
                }
                else
                {
                    files++;
                    bytes += length;
                    allocated += ItemAttributes.RoundUp(length, allocationUnit);
                }

                if (progress is not null && Environment.TickCount64 - lastReport > 150)
                {
                    progress.Report(new FolderStatistics(bytes, files, folders, IsPartial: true, allocated));
                    lastReport = Environment.TickCount64;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            partial = true;
        }

        return new FolderStatistics(bytes, files, folders, partial, allocated);
    }
}
