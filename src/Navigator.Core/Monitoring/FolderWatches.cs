using Navigator.Core.IO;

namespace Navigator.Core.Monitoring;

/// <summary>
/// The folder watches Navigator itself holds (open tabs, the folder tree). On Windows a watch is an open folder handle,
/// and a folder cannot be renamed or moved while any folder below it is open: the file operations release the watches
/// below an item that refuses to move, and start them again afterwards. Costs nothing until a step has failed.
/// </summary>
public static class FolderWatches
{
    private static readonly Lock Gate = new();
    private static readonly HashSet<Watch> Active = [];

    /// <summary>Registers a running watcher. Dispose the result before the watcher.</summary>
    /// <param name="resumed">Called after a suspension, whether or not the folder still exists: changes were missed.</param>
    public static IDisposable Track(FileSystemWatcher watcher, Action resumed)
    {
        ArgumentNullException.ThrowIfNull(watcher);
        ArgumentNullException.ThrowIfNull(resumed);
        var watch = new Watch(watcher, resumed);
        lock (Gate)
            Active.Add(watch);
        return watch;
    }

    /// <summary>Releases the watches on <paramref name="path"/> and below until the result is disposed; null when there are none.</summary>
    public static IDisposable? Suspend(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        List<Watch>? affected = null;
        lock (Gate)
        {
            foreach (var watch in Active)
            {
                if (PathUtil.IsSameOrDescendant(path, watch.Folder))
                    (affected ??= []).Add(watch);
            }
        }

        if (affected is null)
            return null;
        foreach (var watch in affected)
            watch.Suspend();
        return new Suspension(affected);
    }

    private sealed class Suspension(List<Watch> watches) : IDisposable
    {
        private List<Watch>? _watches = watches;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _watches, null) is not { } suspended)
                return;
            foreach (var watch in suspended)
                watch.Resume();
        }
    }

    private sealed class Watch(FileSystemWatcher watcher, Action resumed) : IDisposable
    {
        private readonly Lock _gate = new();
        private int _suspensions;
        private bool _disposed;

        public string Folder { get; } = watcher.Path;

        public void Suspend()
        {
            lock (_gate)
            {
                if (!_disposed && _suspensions++ == 0)
                    watcher.EnableRaisingEvents = false;
            }
        }

        public void Resume()
        {
            lock (_gate)
            {
                if (_disposed || --_suspensions > 0)
                    return;
                try
                {
                    watcher.EnableRaisingEvents = true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException)
                {
                    // The folder was moved away: its owner finds out from the callback.
                }
            }

            resumed();
        }

        public void Dispose()
        {
            lock (_gate)
                _disposed = true;
            lock (Gate)
                Active.Remove(this);
        }
    }
}
