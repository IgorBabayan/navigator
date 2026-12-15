using System.Collections.Specialized;
using Navigator.Core.IO;
using Navigator.Core.Monitoring;
using Navigator.Core.Navigation;
using Navigator.Presentation.Services;

namespace Navigator.Presentation.Shell;

/// <summary>
/// Keeps the Drives tree current: every expanded folder (up to <see cref="MaxWatched"/>) is watched for subfolders
/// being created, deleted or renamed, and only that folder is listed again. Watchers follow the tree — added when a
/// folder is expanded, released when it is collapsed — and only directory events are asked for, so file activity
/// inside a watched folder costs nothing. Bursts (unzipping, a build) are coalesced per folder.
/// </summary>
public sealed class FolderTreeWatcher : IDisposable
{
    /// <summary>Watchers held at most; folders expanded beyond this are refreshed on re-expand, as before.</summary>
    public const int MaxWatched = 64;

    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(400);

    private readonly FolderTree _tree;
    private readonly IUiDispatcher _dispatcher;
    private readonly Func<string, bool> _canWatch;
    private readonly Dictionary<string, (FileSystemWatcher Watcher, IDisposable Tracking)> _watchers = new(PathUtil.Comparer);
    private readonly HashSet<string> _pending = new(PathUtil.Comparer);
    private readonly Lock _gate = new();
    private readonly Timer _flush;
    private bool _syncQueued;
    private bool _disposed;

    /// <param name="canWatch">False for folders not worth a watcher (network shares, devices); checked once per folder.</param>
    public FolderTreeWatcher(FolderTree tree, IUiDispatcher dispatcher, Func<string, bool>? canWatch = null)
    {
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(dispatcher);
        _tree = tree;
        _dispatcher = dispatcher;
        _canWatch = canWatch ?? (_ => true);
        _flush = new Timer(_ => _dispatcher.Post(Flush), null, Timeout.Infinite, Timeout.Infinite);
        _tree.Rows.CollectionChanged += OnRowsChanged;
        Sync();
    }

    /// <summary>The folders being watched now (for tests and diagnostics).</summary>
    public IReadOnlyCollection<string> Watched => _watchers.Keys;

    /// <summary>The listings started by the last flush (tests wait on it).</summary>
    internal Task LastFlush { get; private set; } = Task.CompletedTask;

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _tree.Rows.CollectionChanged -= OnRowsChanged;
        _flush.Dispose();
        foreach (var watch in _watchers.Values)
            Release(watch);
        _watchers.Clear();
    }

    /// <summary>A folder reported a change: it is listed again once things settle.</summary>
    internal void Notify(string folder)
    {
        lock (_gate)
            _pending.Add(folder);
        _flush.Change(Settle, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Lists the changed folders again (UI thread).</summary>
    internal void Flush()
    {
        if (_disposed)
            return;
        List<string> folders;
        lock (_gate)
        {
            folders = [.. _pending];
            _pending.Clear();
        }

        LastFlush = folders.Count == 0 ? Task.CompletedTask : Task.WhenAll(folders.Select(folder => _tree.RefreshFolderAsync(folder)));
    }

    private void OnRowsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // Expanding a folder inserts rows in one event; one sync after the UI settles covers a whole reveal.
        if (_syncQueued || _disposed)
            return;
        _syncQueued = true;
        _dispatcher.Post(() =>
        {
            _syncQueued = false;
            Sync();
        });
    }

    /// <summary>Watchers follow the expanded folders (UI thread).</summary>
    internal void Sync()
    {
        if (_disposed)
            return;
        var wanted = _tree.ExpandedPaths().Take(MaxWatched).ToHashSet(PathUtil.Comparer);
        foreach (var path in _watchers.Keys.Where(p => !wanted.Contains(p)).ToList())
        {
            Release(_watchers[path]);
            _watchers.Remove(path);
        }

        foreach (var path in wanted)
        {
            if (_watchers.ContainsKey(path) || !_canWatch(path))
                continue;
            if (Create(path) is { } watcher)
                _watchers[path] = (watcher, FolderWatches.Track(watcher, () => Notify(path)));
        }
    }

    private static void Release((FileSystemWatcher Watcher, IDisposable Tracking) watch)
    {
        watch.Tracking.Dispose();
        watch.Watcher.Dispose();
    }

    private FileSystemWatcher? Create(string folder)
    {
        try
        {
            var watcher = new FileSystemWatcher(folder)
            {
                NotifyFilter = NotifyFilters.DirectoryName,
                IncludeSubdirectories = false,
                InternalBufferSize = 8192,
            };
            watcher.Created += (_, _) => Notify(folder);
            watcher.Deleted += (_, _) => Notify(folder);
            watcher.Renamed += (_, _) => Notify(folder);
            // Overflow or a lost folder: listing it again brings the tree back in line.
            watcher.Error += (_, _) => Notify(folder);
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException)
        {
            return null;
        }
    }
}
