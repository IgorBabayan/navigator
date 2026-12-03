using Navigator.Core.Platform;

namespace Navigator.Core.IO;

/// <summary>
/// Shares one volume enumeration between everything that asks at about the same time (Home, the sidebar's Drives
/// section, the Network plugin). Querying drives can block on slow or disconnected network shares, so concurrent
/// callers wait for the single in-flight query instead of starting their own, and a result is reused for
/// <see cref="MaxAge"/>. A volume change event drops the snapshot immediately. The inner provider is subscribed to
/// only while someone listens here, so its change polling stays as lazy as before. Volumes Navigator ejected whose
/// root is still listed without media (<see cref="MarkEjected"/>) are left out until the media is back or the root goes.
/// </summary>
public sealed class VolumeSnapshotCache : IVolumeProvider, IDisposable
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(2);

    private readonly IVolumeProvider _inner;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _query = new(1, 1);
    private readonly Func<long> _clock;
    private IReadOnlyList<VolumeInfo>? _snapshot;
    private long _takenAt;
    private long _generation;

    /// <summary>Roots ejected from here that may still be listed (drive letter kept, no media). Guarded by <see cref="_gate"/>.</summary>
    private readonly HashSet<string> _ejected = new(PathUtil.Comparer);

    public VolumeSnapshotCache(IVolumeProvider inner)
        : this(inner, () => Environment.TickCount64)
    {
    }

    internal VolumeSnapshotCache(IVolumeProvider inner, Func<long> clock)
    {
        _inner = inner;
        _clock = clock;
    }

    private EventHandler? _changed;

    public event EventHandler? VolumesChanged
    {
        add
        {
            bool first;
            lock (_gate)
            {
                first = _changed is null;
                _changed += value;
            }

            if (first)
                _inner.VolumesChanged += OnInnerChanged;
        }

        remove
        {
            bool last;
            lock (_gate)
            {
                var had = _changed is not null;
                _changed -= value;
                last = had && _changed is null;
            }

            if (last)
                _inner.VolumesChanged -= OnInnerChanged;
        }
    }

    public IReadOnlyList<VolumeInfo> GetVolumes()
    {
        if (TryGetFresh(out var cached))
            return cached;

        _query.Wait();
        try
        {
            // Another caller may have refreshed the snapshot while this one waited.
            if (TryGetFresh(out cached))
                return cached;
            long generation;
            lock (_gate)
                generation = _generation;
            var volumes = _inner.GetVolumes();
            lock (_gate)
            {
                volumes = WithoutEjected(volumes);
                // A change event during the query makes this result stale: return it, but do not keep it.
                if (generation == _generation)
                {
                    _snapshot = volumes;
                    _takenAt = _clock();
                }
            }

            return volumes;
        }
        finally
        {
            _query.Release();
        }
    }

    public void MarkEjected(string rootPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(rootPath);
        EventHandler? handlers;
        lock (_gate)
        {
            _ejected.Add(PathUtil.TrimTrailingSeparator(rootPath));
            _snapshot = null;
            _generation++;
            handlers = _changed;
        }

        handlers?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Leaves out ejected roots still listed without media. A root listed ready again (media re-inserted) or no longer
    /// listed (unplugged, letter released) is forgotten, so the next time it appears it shows as usual. Caller holds the gate.
    /// </summary>
    private IReadOnlyList<VolumeInfo> WithoutEjected(IReadOnlyList<VolumeInfo> volumes)
    {
        if (_ejected.Count == 0)
            return volumes;

        List<VolumeInfo>? kept = null;
        var stillHidden = 0;
        for (var i = 0; i < volumes.Count; i++)
        {
            var volume = volumes[i];
            if (_ejected.Contains(volume.RootPath))
            {
                if (!volume.IsReady)
                {
                    stillHidden++;
                    kept ??= [.. volumes.Take(i)];
                    continue;
                }

                _ejected.Remove(volume.RootPath);
            }

            kept?.Add(volume);
        }

        if (stillHidden < _ejected.Count)
            _ejected.RemoveWhere(root => !volumes.Any(v => PathUtil.Comparer.Equals(v.RootPath, root)));
        return kept ?? volumes;
    }

    private bool TryGetFresh(out IReadOnlyList<VolumeInfo> volumes)
    {
        lock (_gate)
        {
            if (_snapshot is not null && _clock() - _takenAt < (long)MaxAge.TotalMilliseconds)
            {
                volumes = _snapshot;
                return true;
            }
        }

        volumes = [];
        return false;
    }

    private void OnInnerChanged(object? sender, EventArgs e)
    {
        EventHandler? handlers;
        lock (_gate)
        {
            _snapshot = null;
            _generation++;
            handlers = _changed;
        }

        handlers?.Invoke(this, e);
    }

    public void Dispose()
    {
        _inner.VolumesChanged -= OnInnerChanged;
        _query.Dispose();
    }
}
