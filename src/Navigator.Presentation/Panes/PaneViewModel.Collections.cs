using Navigator.Core.IO;
using Navigator.Core.Libraries;
using Navigator.Core.Search;
using Navigator.Presentation.Items;

namespace Navigator.Presentation.Panes;

/// <summary>Libraries (the merged contents of several folders) and Gallery (every picture and video, newest first).</summary>
public sealed partial class PaneViewModel
{
    /// <summary>Gallery's cap, as search's: enough for a photo collection, bounded so a huge drive cannot exhaust memory.</summary>
    internal const int GalleryMaxItems = 50_000;

    private LibraryDescription? _library;

    /// <summary>The library's own name ("Documents", or one the user gave it); the file name until it is read.</summary>
    private string LibraryTitle
    {
        get
        {
            if (_library is { } library)
                return LibraryDisplayName(library.Name);
            return _location.Path is { } path ? LibraryDisplayName(LibraryFile.NameFromFile(path)) : string.Empty;
        }
    }

    /// <summary>Built-in libraries show the localized name of their known folder.</summary>
    private string LibraryDisplayName(string name)
        => name is "Documents" or "Music" or "Pictures" or "Videos" ? _services.Localizer["KnownFolder." + name] : name;

    /// <summary>
    /// The library's folders listed one after another into one view (items keep their real paths, so every command
    /// works on them). A folder that is missing or unreachable is skipped, as Explorer does.
    /// </summary>
    private async Task LoadLibraryAsync(string libraryFile, CancellationToken token)
    {
        _displayContext = CreateDisplayContext();
        _library = await Task.Run(() => LibraryFile.Load(libraryFile, _services.KnownFolders), token).ConfigureAwait(true);
        OnPropertyChanged(nameof(Title));
        UpdateBreadcrumbs();
        if (_library is null)
            throw new DirectoryEnumerationException(libraryFile, EnumerationErrorKind.NotFound, new FileNotFoundException(null, libraryFile));

        var filter = CurrentFilter();
        var lastPublish = 0L;
        foreach (var folder in _library.Folders)
        {
            try
            {
                await foreach (var batch in DirectoryEnumerator.EnumerateBatchesAsync(folder.Path, filter, token).ConfigureAwait(true))
                {
                    foreach (var entry in batch)
                        _entries[entry.FullPath] = entry;
                    if (Environment.TickCount64 - lastPublish >= PublishIntervalMilliseconds)
                    {
                        await PublishAsync(token).ConfigureAwait(true);
                        lastPublish = Environment.TickCount64;
                    }
                }
            }
            catch (DirectoryEnumerationException)
            {
                // A library folder on an unplugged drive: the others still show.
            }
        }

        await PublishAsync(token).ConfigureAwait(true);
    }

    /// <summary>
    /// Every picture and video under the Gallery folders, streamed in batches as the folders are walked (the first
    /// screen appears long before a large collection is fully listed).
    /// </summary>
    private async Task LoadGalleryAsync(CancellationToken token)
    {
        _displayContext = CreateDisplayContext();
        var roots = await Task.Run(() => GalleryFolders.Resolve(_services.KnownFolders, LibraryFile.LibrariesFolder()), token).ConfigureAwait(true);
        var extensions = GalleryExtensions();
        var includeHidden = _services.Settings.Current.FilesAndFolders.ShowHiddenItems;

        var lastPublish = 0L;
        var produced = 0;
        foreach (var root in roots)
        {
            if (produced >= GalleryMaxItems)
                break;
            var query = new SearchQuery
            {
                Root = root,
                Kind = SearchItemKind.Files,
                Extensions = extensions,
                IncludeHidden = includeHidden,
                MaxResults = GalleryMaxItems - produced,
            };
            await foreach (var batch in FileSearchEngine.SearchAsync(query, token).ConfigureAwait(true))
            {
                foreach (var entry in batch)
                    _entries[entry.FullPath] = entry;
                produced += batch.Count;
                if (Environment.TickCount64 - lastPublish >= PublishIntervalMilliseconds)
                {
                    await PublishAsync(token).ConfigureAwait(true);
                    lastPublish = Environment.TickCount64;
                }
            }
        }

        await PublishAsync(token).ConfigureAwait(true);
    }

    /// <summary>Pictures and videos, as <c>kind:picture</c> and <c>kind:video</c> understand them.</summary>
    internal static HashSet<string> GalleryExtensions()
    {
        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kind in (string[])["picture", "video"])
        {
            if (ItemCategories.ExtensionsForSearchKind(kind) is { } known)
                extensions.UnionWith(known);
        }

        return extensions;
    }
}
