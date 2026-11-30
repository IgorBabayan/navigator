namespace Navigator.Core.IO;

/// <summary>Reading and changing the attribute flags of items (portable: <see cref="File.SetAttributes(string, FileAttributes)"/>).</summary>
public static class ItemAttributes
{
    /// <summary>
    /// The shared state of <paramref name="flag"/> across items: true when every item has it, false when none has it,
    /// null when they differ (the Properties window shows a mixed check box, as Explorer does for several items).
    /// </summary>
    public static bool? Common(IEnumerable<FileAttributes> attributes, FileAttributes flag)
    {
        ArgumentNullException.ThrowIfNull(attributes);
        bool? state = null;
        foreach (var value in attributes)
        {
            var has = (value & flag) != 0;
            if (state is null)
                state = has;
            else if (state != has)
                return null;
        }

        return state ?? false;
    }

    /// <summary>Sets and clears flags on one item, writing only when something changes. Returns the new attributes.</summary>
    public static FileAttributes Change(string path, FileAttributes set, FileAttributes clear)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var current = File.GetAttributes(path);
        var next = (current | set) & ~clear;
        if (next != current)
            File.SetAttributes(path, next);
        return next;
    }

    /// <summary>Space a file of <paramref name="length"/> bytes occupies with allocation unit <paramref name="unit"/> (0 = unknown: the length).</summary>
    public static long RoundUp(long length, long unit)
    {
        if (length <= 0)
            return 0;
        if (unit <= 0)
            return length;
        var units = (length + unit - 1) / unit;
        return units > long.MaxValue / unit ? long.MaxValue : units * unit;
    }
}
