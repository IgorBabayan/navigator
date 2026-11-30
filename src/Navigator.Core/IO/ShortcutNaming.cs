namespace Navigator.Core.IO;

/// <summary>A shortcut to create: <see cref="Target"/> is what it opens, <see cref="ShortcutPath"/> where it is written.</summary>
public readonly record struct PlannedShortcut(string Target, string ShortcutPath);

/// <summary>
/// Names for "Paste shortcut" and "Create shortcuts here": "<c>name - Shortcut.lnk</c>" (the label comes from the
/// localizer), made unique against the folder and against the other shortcuts of the same batch.
/// </summary>
public static class ShortcutNaming
{
    /// <param name="targets">Items to link to.</param>
    /// <param name="destination">Folder that receives the shortcuts.</param>
    /// <param name="label">Display label for an item name ("{0} - Shortcut").</param>
    /// <param name="extension">".lnk" on Windows; empty where shortcuts are symbolic links.</param>
    /// <param name="exists">Whether a path is taken on disk.</param>
    public static IReadOnlyList<PlannedShortcut> Plan(IReadOnlyList<string> targets, string destination, Func<string, string> label, string extension, Func<string, bool> exists)
    {
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentException.ThrowIfNullOrEmpty(destination);
        ArgumentNullException.ThrowIfNull(label);
        ArgumentNullException.ThrowIfNull(exists);
        extension ??= string.Empty;

        var planned = new List<PlannedShortcut>(targets.Count);
        var taken = new HashSet<string>(PathUtil.Comparer);
        foreach (var target in targets)
        {
            if (string.IsNullOrEmpty(target))
                continue;
            var name = DisplayName(target);
            var file = PathUtil.GetUniqueName(destination, label(name) + extension, isDirectory: extension.Length == 0,
                p => taken.Contains(p) || exists(p));
            var path = Path.Combine(destination, file);
            taken.Add(path);
            planned.Add(new PlannedShortcut(target, path));
        }

        return planned;
    }

    /// <summary>The item's own name; a drive root is named after its letter ("C:\" → "C"), the Unix root "root".</summary>
    public static string DisplayName(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var name = Path.GetFileName(PathUtil.TrimTrailingSeparator(path));
        if (!string.IsNullOrEmpty(name))
            return name;
        var root = path.TrimEnd('\\', '/', ':');
        return root.Length > 0 ? root : "root";
    }
}
