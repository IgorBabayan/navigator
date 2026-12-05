using Navigator.Core.IO;

namespace Navigator.Core.Monitoring;

/// <summary>Turns a <see cref="DirectoryChangeBatch"/> into the names whose list rows must be re-read.</summary>
public static class DirectoryChangeNames
{
    /// <summary>
    /// Every name the batch touches, once per item. On case-insensitive volumes (Windows, macOS) a case-only rename
    /// arrives as "deleted logo.png" + "created Logo.png": both spell the same item, so they collapse into one name, spelled
    /// as the file system spells it now (<paramref name="nameOnDisk"/>, asked only for such names). Without this the old
    /// spelling was re-read as a second, ghost row of the same file until the folder was refreshed.
    /// </summary>
    /// <param name="comparer">The volume's name comparer (<see cref="PathUtil.Comparer"/>).</param>
    /// <param name="nameOnDisk">The current spelling of a name, or null when no such item exists any more.</param>
    public static IReadOnlyList<string> Distinct(DirectoryChangeBatch batch, StringComparer comparer, Func<string, string?> nameOnDisk)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(comparer);
        ArgumentNullException.ThrowIfNull(nameOnDisk);

        var count = batch.Deleted.Count + batch.Created.Count + batch.Changed.Count;
        var names = new List<string>(count);
        var index = new Dictionary<string, int>(count, comparer);
        List<int>? respelled = null;
        Add(batch.Deleted);
        Add(batch.Created);
        Add(batch.Changed);

        if (respelled is not null)
        {
            foreach (var at in respelled)
            {
                if (nameOnDisk(names[at]) is { } current)
                    names[at] = current;
            }
        }

        return names;

        void Add(IReadOnlyList<string> source)
        {
            foreach (var name in source)
            {
                if (index.TryAdd(name, names.Count))
                {
                    names.Add(name);
                    continue;
                }

                var at = index[name];
                if (string.Equals(names[at], name, StringComparison.Ordinal))
                    continue;

                // The same item under two spellings: keep the latest one seen (created after deleted) until the disk says.
                names[at] = name;
                respelled ??= [];
                if (!respelled.Contains(at))
                    respelled.Add(at);
            }
        }
    }
}
