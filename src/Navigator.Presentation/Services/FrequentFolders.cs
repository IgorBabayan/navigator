using System.Text.Json;
using Navigator.Core.IO;
using Navigator.Core.Navigation;
using Navigator.Core.Settings;

namespace Navigator.Presentation.Services;

/// <summary>
/// Folders opened most often (Home → Quick access, the taskbar jump list), ranked by <see cref="FrequentFolderRanking"/>.
/// Recording a visit is in memory only; the file is written a few seconds later on a worker thread, once for a burst
/// of navigation, so browsing never waits on the disk. <see cref="Changed"/> is raised only when the top folders change.
/// </summary>
public sealed class FrequentFolders : IDisposable
{
    /// <summary>How many folders Home and the jump list show at most.</summary>
    public const int ShownCount = 10;

    private static readonly TimeSpan SaveDelay = TimeSpan.FromSeconds(3);
    private readonly Lock _gate = new();
    private readonly string? _filePath;
    private readonly FrequentFolderRanking _ranking;
    private readonly Func<DateTime> _clock;
    private readonly Timer _saveTimer;
    private IReadOnlyList<string> _top;
    private bool _dirty;

    public FrequentFolders(string? filePath, Func<DateTime>? clock = null)
    {
        _filePath = filePath;
        _clock = clock ?? (() => DateTime.UtcNow);
        _ranking = new FrequentFolderRanking(Load(filePath));
        _top = _ranking.Top(ShownCount, _clock());
        _saveTimer = new Timer(_ => Save(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>Raised (on the recording thread) when <see cref="Top"/> changes.</summary>
    public event EventHandler? Changed;

    /// <summary>The most frequent folders, best first (at most <see cref="ShownCount"/>).</summary>
    public IReadOnlyList<string> Top
    {
        get
        {
            lock (_gate)
                return _top;
        }
    }

    /// <summary>Counts a visit to a local folder. Remote and virtual locations are not recorded.</summary>
    public void Record(string path)
    {
        if (string.IsNullOrEmpty(path) || RemoteUri.IsRemote(path))
            return;
        lock (_gate)
            _ranking.Record(path, _clock());
        Touch();
    }

    public void Remove(string path)
    {
        lock (_gate)
        {
            if (!_ranking.Remove(path))
                return;
        }

        Touch();
    }

    public void Clear()
    {
        lock (_gate)
            _ranking.Clear();
        Touch();
    }

    /// <summary>Writes pending changes now (on exit).</summary>
    public void Flush() => Save();

    public void Dispose()
    {
        _saveTimer.Dispose();
        Save();
    }

    private void Touch()
    {
        bool changed;
        lock (_gate)
        {
            _dirty = true;
            var top = _ranking.Top(ShownCount, _clock());
            changed = !top.SequenceEqual(_top, PathUtil.Comparer);
            if (changed)
                _top = top;
        }

        if (_filePath is not null)
            _saveTimer.Change(SaveDelay, Timeout.InfiniteTimeSpan);
        if (changed)
            Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Save()
    {
        string json;
        lock (_gate)
        {
            if (!_dirty || _filePath is null)
                return;
            _dirty = false;
            json = JsonSerializer.Serialize([.. _ranking.Entries], PresentationJsonContext.Default.ListFrequentFolderEntry);
        }

        try
        {
            AtomicFile.WriteAllText(_filePath, json, keepBackup: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A convenience list: losing an update is not worth an error.
        }
    }

    private static List<FrequentFolderEntry>? Load(string? filePath)
    {
        try
        {
            if (filePath is not null && File.Exists(filePath))
                return JsonSerializer.Deserialize(File.ReadAllText(filePath), PresentationJsonContext.Default.ListFrequentFolderEntry);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }

        return null;
    }
}
