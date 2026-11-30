using Navigator.Core.IO;
using Navigator.Core.Platform;
using Navigator.Presentation.Localization;
using Navigator.Presentation.Settings;
using Navigator.Presentation.Shell;

namespace Navigator.Presentation.Services;

/// <summary>
/// Keeps the taskbar jump list in step with the pinned and frequent folders. Changes are coalesced (one update a
/// second at most) and written on a worker thread, so pinning or browsing never waits on the shell. The entries are
/// read where the change is announced (the UI thread), so settings are never read while they change. Folders the user
/// removed from the jump list are dropped from Frequent folders and are not offered again during this session.
/// </summary>
public sealed class JumpListUpdater : IDisposable
{
    private static readonly TimeSpan Delay = TimeSpan.FromSeconds(1);
    private readonly IJumpList _jumpList;
    private readonly PinnedFolders _pins;
    private readonly FrequentFolders _frequent;
    private readonly SettingsService _settings;
    private readonly Localizer _localizer;
    private readonly HashSet<string> _removed = new(PathUtil.Comparer);
    private readonly Lock _gate = new();
    private readonly Timer _timer;
    private List<JumpListCategory>? _pending;
    private bool _started;
    private int _running;

    public JumpListUpdater(IJumpList jumpList, PinnedFolders pins, FrequentFolders frequent, SettingsService settings, Localizer localizer)
    {
        _jumpList = jumpList;
        _pins = pins;
        _frequent = frequent;
        _settings = settings;
        _localizer = localizer;
        _timer = new Timer(_ => Run(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>Writes the list once (after the first frame) and follows changes from then on.</summary>
    public void Start()
    {
        if (!_jumpList.IsSupported || _started)
            return;
        _started = true;
        _pins.Changed += OnChanged;
        _frequent.Changed += OnChanged;
        _settings.Changed += OnSettingsChanged;
        Schedule();
    }

    public void Dispose()
    {
        if (_started)
        {
            _pins.Changed -= OnChanged;
            _frequent.Changed -= OnChanged;
            _settings.Changed -= OnSettingsChanged;
        }

        _timer.Dispose();
    }

    /// <summary>The categories to show: "Pinned", then "Frequent" (without pinned or removed folders).</summary>
    internal List<JumpListCategory> BuildCategories()
    {
        var pinned = _pins.Paths;
        List<string> removed;
        lock (_gate)
            removed = [.. _removed];

        var pinnedFolders = pinned.Where(p => !removed.Contains(p, PathUtil.Comparer)).Select(p => new JumpListFolder(p, Name(p))).ToList();
        var frequentFolders = _settings.Current.General.ShowFrequentFolders
            ? _frequent.Top.Where(p => !pinned.Contains(p, PathUtil.Comparer) && !removed.Contains(p, PathUtil.Comparer)).Select(p => new JumpListFolder(p, Name(p))).ToList()
            : [];

        var categories = new List<JumpListCategory>(2);
        if (pinnedFolders.Count > 0)
            categories.Add(new JumpListCategory(_localizer["JumpList.Pinned"], pinnedFolders));
        if (frequentFolders.Count > 0)
            categories.Add(new JumpListCategory(_localizer["JumpList.Frequent"], frequentFolders));
        return categories;
    }

    /// <summary>
    /// Takes the result of an update: removed folders are forgotten. Frequent folders raise their change on this
    /// (worker) thread, which schedules no new list; the next change on the UI thread leaves them out.
    /// </summary>
    internal void Forget(IReadOnlyList<string> removed)
    {
        if (removed.Count == 0)
            return;
        lock (_gate)
            _removed.UnionWith(removed);
        _frequent.Changed -= OnChanged;
        try
        {
            foreach (var path in removed)
                _frequent.Remove(path);
        }
        finally
        {
            if (_started)
                _frequent.Changed += OnChanged;
        }
    }

    private string Name(string path)
    {
        if (_pins.KnownFolderFor(path) is { } known && known != KnownFolder.Home)
            return _localizer["KnownFolder." + known];
        var name = Path.GetFileName(PathUtil.TrimTrailingSeparator(path));
        return string.IsNullOrEmpty(name) ? path : name;
    }

    private void OnChanged(object? sender, EventArgs e) => Schedule();

    private void OnSettingsChanged(object? sender, string section)
    {
        if (section is "home" or "sidebar" or "*")
            Schedule();
    }

    private void Schedule()
    {
        var categories = BuildCategories();
        lock (_gate)
            _pending = categories;
        _timer.Change(Delay, Timeout.InfiniteTimeSpan);
    }

    private void Run()
    {
        // One update at a time; a change during it is picked up by a later tick.
        if (Interlocked.Exchange(ref _running, 1) == 1)
        {
            _timer.Change(Delay, Timeout.InfiniteTimeSpan);
            return;
        }

        try
        {
            List<JumpListCategory>? categories;
            lock (_gate)
            {
                categories = _pending;
                _pending = null;
            }

            if (categories is not null)
                Forget(_jumpList.Update(categories));
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // The jump list is a convenience: a failed update is retried on the next change.
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }
}
