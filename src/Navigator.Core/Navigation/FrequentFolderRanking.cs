using Navigator.Core.IO;

namespace Navigator.Core.Navigation;

/// <summary>A visited folder and its decayed visit score as of <paramref name="LastVisitUtc"/>.</summary>
public sealed record FrequentFolderEntry(string Path, double Score, DateTime LastVisitUtc);

/// <summary>
/// "Frequent folders" as in Explorer's Quick access: folders ranked by how often they are opened, with older visits
/// counting less (a visit's weight halves every <see cref="HalfLife"/>), so a folder used daily this week outranks
/// one opened often last year. Each folder keeps one number and one date, so recording a visit is O(n) on a list
/// capped at <see cref="Capacity"/>; nothing is stored per visit. Not thread-safe: the owner serializes calls.
/// </summary>
public sealed class FrequentFolderRanking
{
    public const int Capacity = 200;

    public static readonly TimeSpan HalfLife = TimeSpan.FromDays(14);

    private readonly List<FrequentFolderEntry> _entries;

    public FrequentFolderRanking(IEnumerable<FrequentFolderEntry>? entries = null)
    {
        _entries = entries is null
            ? []
            : [.. entries.Where(e => !string.IsNullOrEmpty(e.Path) && double.IsFinite(e.Score) && e.Score > 0)
                .DistinctBy(e => e.Path, PathUtil.Comparer).Take(Capacity)];
    }

    public int Count => _entries.Count;

    /// <summary>The stored state, for saving.</summary>
    public IReadOnlyList<FrequentFolderEntry> Entries => _entries;

    /// <summary>Counts one visit of <paramref name="path"/> at <paramref name="nowUtc"/>.</summary>
    public void Record(string path, DateTime nowUtc)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        path = PathUtil.TrimTrailingSeparator(path);
        var index = _entries.FindIndex(e => PathUtil.AreEqual(e.Path, path));
        if (index >= 0)
        {
            var known = _entries[index];
            _entries[index] = new FrequentFolderEntry(known.Path, ScoreAt(known, nowUtc) + 1, nowUtc);
            return;
        }

        if (_entries.Count >= Capacity)
        {
            // The weakest folder makes room; a new folder starts at one visit.
            var weakest = 0;
            for (var i = 1; i < _entries.Count; i++)
            {
                if (ScoreAt(_entries[i], nowUtc) < ScoreAt(_entries[weakest], nowUtc))
                    weakest = i;
            }

            _entries.RemoveAt(weakest);
        }

        _entries.Add(new FrequentFolderEntry(path, 1, nowUtc));
    }

    public bool Remove(string path) => _entries.RemoveAll(e => PathUtil.AreEqual(e.Path, path)) > 0;

    public void Clear() => _entries.Clear();

    /// <summary>
    /// The most frequent folders, best first. A folder needs <paramref name="minimumScore"/> (decayed visits) to show:
    /// with the default one visit never does, as Explorer waits for a folder to be opened repeatedly, and two recent
    /// visits do for about a week.
    /// </summary>
    public IReadOnlyList<string> Top(int count, DateTime nowUtc, double minimumScore = 1.5, Func<string, bool>? include = null)
    {
        if (count <= 0)
            return [];
        return [.. _entries
            .Select(e => (e.Path, Score: ScoreAt(e, nowUtc)))
            .Where(e => e.Score >= minimumScore)
            .Where(e => include is null || include(e.Path))
            .OrderByDescending(e => e.Score)
            .ThenBy(e => e.Path, PathUtil.Comparer)
            .Take(count)
            .Select(e => e.Path)];
    }

    /// <summary>The entry's score decayed to <paramref name="nowUtc"/>.</summary>
    public static double ScoreAt(FrequentFolderEntry entry, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var age = nowUtc - entry.LastVisitUtc;
        return entry.Score * Decay(age < TimeSpan.Zero ? TimeSpan.Zero : age);
    }

    private static double Decay(TimeSpan age) => Math.Pow(0.5, age / HalfLife);
}
