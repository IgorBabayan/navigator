using Navigator.Core.IO;

namespace Navigator.Core.Settings;

/// <summary>Explorer's "Optimize this folder for": the kind of items a folder holds, which decides its default view.</summary>
public enum FolderTemplate
{
    General,
    Documents,
    Pictures,
    Music,
    Videos,
}

/// <summary>A folder's template; with <see cref="IncludeSubfolders"/> every folder below it gets the same one.</summary>
public sealed class FolderTemplateSetting
{
    public FolderTemplate Template { get; set; }

    public bool IncludeSubfolders { get; set; }
}

/// <summary>Which template applies to a folder, and the view it starts with.</summary>
public static class FolderTemplates
{
    /// <summary>Folders with a template, at most; the oldest entries are not dropped, so this only guards against a broken file.</summary>
    public const int MaxEntries = 2000;

    /// <summary>
    /// The folder's own template, else the nearest parent's that includes its subfolders, else General. Walks up the
    /// path with one dictionary lookup per level (no disk access).
    /// </summary>
    public static FolderTemplate Resolve(string folder, IReadOnlyDictionary<string, FolderTemplateSetting> templates)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(templates);
        if (templates.Count == 0)
            return FolderTemplate.General;
        var current = PathUtil.TrimTrailingSeparator(folder);
        if (templates.TryGetValue(current, out var own))
            return own.Template;
        for (var parent = Path.GetDirectoryName(current); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
        {
            if (templates.TryGetValue(PathUtil.TrimTrailingSeparator(parent), out var inherited) && inherited.IncludeSubfolders)
                return inherited.Template;
        }

        return FolderTemplate.General;
    }

    /// <summary>The layout a template opens with, as in Explorer; null for General (the user's default view).</summary>
    public static FolderLayout? Layout(FolderTemplate template) => template switch
    {
        FolderTemplate.Documents or FolderTemplate.Music => FolderLayout.Details,
        FolderTemplate.Pictures or FolderTemplate.Videos => FolderLayout.LargeIcons,
        _ => null,
    };
}

/// <summary>Where folder templates are kept (Navigator's settings).</summary>
public interface IFolderTemplateStore
{
    /// <summary>The folder's own setting, or null (General, or inherited from a parent).</summary>
    FolderTemplateSetting? Get(string folder);

    /// <summary>Stores a template; General without subfolders removes the entry.</summary>
    void Set(string folder, FolderTemplate template, bool includeSubfolders);
}
