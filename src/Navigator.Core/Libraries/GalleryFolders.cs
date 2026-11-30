using Navigator.Core.IO;
using Navigator.Core.Platform;

namespace Navigator.Core.Libraries;

/// <summary>
/// The folders Gallery shows, as Explorer's Gallery does: Pictures, plus the folders of the Pictures library on
/// Windows. A folder inside another one is dropped, so nothing is listed twice.
/// </summary>
public static class GalleryFolders
{
    public static IReadOnlyList<string> Resolve(IKnownFolderProvider knownFolders, string? librariesFolder)
    {
        ArgumentNullException.ThrowIfNull(knownFolders);
        var candidates = new List<string>();
        if (knownFolders.GetPath(KnownFolder.Pictures) is { } pictures)
            candidates.Add(pictures);
        if (librariesFolder is not null
            && LibraryFile.Load(Path.Combine(librariesFolder, "Pictures" + LibraryFile.Extension), knownFolders) is { } library)
            candidates.AddRange(library.Folders.Select(f => f.Path));
        return Outermost(candidates);
    }

    /// <summary>Distinct folders with nested ones removed, in their first order.</summary>
    public static IReadOnlyList<string> Outermost(IEnumerable<string> folders)
    {
        ArgumentNullException.ThrowIfNull(folders);
        var result = new List<string>();
        foreach (var folder in folders.Select(PathUtil.TrimTrailingSeparator))
        {
            if (result.Any(kept => PathUtil.IsSameOrDescendant(kept, folder)))
                continue;
            result.RemoveAll(kept => PathUtil.IsSameOrDescendant(folder, kept));
            result.Add(folder);
        }

        return result;
    }
}
