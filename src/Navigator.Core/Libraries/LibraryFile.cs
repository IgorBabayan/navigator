using System.Xml;
using Navigator.Core.Platform;

namespace Navigator.Core.Libraries;

/// <summary>A folder of a library and whether new items go there (Explorer's "default save location").</summary>
public sealed record LibraryFolder(string Path, bool IsDefaultSaveLocation);

/// <summary>A Windows library (.library-ms): a name and the folders whose contents it shows together.</summary>
public sealed record LibraryDescription(string Name, IReadOnlyList<LibraryFolder> Folders)
{
    /// <summary>Where new items go: the marked folder, else the first one.</summary>
    public string? SaveFolder => (Folders.FirstOrDefault(f => f.IsDefaultSaveLocation) ?? (Folders.Count > 0 ? Folders[0] : null))?.Path;
}

/// <summary>
/// Reads .library-ms files (the XML Windows keeps in %APPDATA%\Microsoft\Windows\Libraries). Each location is a path
/// or "knownfolder:{GUID}"; known folders resolve through the caller. The display name of built-in libraries is a
/// resource reference ("@shell32.dll,-34575"), so the file name names them instead.
/// </summary>
public static class LibraryFile
{
    public const string Extension = ".library-ms";

    private const string Namespace = "http://schemas.microsoft.com/windows/2009/library";

    /// <summary>Known-folder GUIDs that appear in the built-in libraries, with where to find each.</summary>
    private static readonly Dictionary<Guid, Func<IKnownFolderProvider, string?>> KnownFolders = new()
    {
        [new Guid("FDD39AD0-238F-46AF-ADB4-6C85480369C7")] = k => k.GetPath(KnownFolder.Documents),
        [new Guid("33E28130-4E1E-4676-835A-98395C3BC3BB")] = k => k.GetPath(KnownFolder.Pictures),
        [new Guid("4BD8D571-6D19-48D3-BE97-422220080E43")] = k => k.GetPath(KnownFolder.Music),
        [new Guid("18989B1D-99B5-455B-841C-AB7C74E4DDFC")] = k => k.GetPath(KnownFolder.Videos),
        [new Guid("374DE290-123F-4565-9164-39C4925E467B")] = k => k.GetPath(KnownFolder.Downloads),
        [new Guid("B4BFCC3A-DB2C-424C-B029-7FE99A87C641")] = k => k.GetPath(KnownFolder.Desktop),
        [new Guid("ED4824AF-DCE4-45A8-81E2-FC7965083634")] = _ => Common(Environment.SpecialFolder.CommonDocuments),
        [new Guid("B6EBFB86-6907-413C-9AF7-4FC2ABF07CC5")] = _ => Common(Environment.SpecialFolder.CommonPictures),
        [new Guid("3214FAB5-9757-4298-BB61-92A9DEAA44FF")] = _ => Common(Environment.SpecialFolder.CommonMusic),
        [new Guid("2400183A-6185-49FB-A2D8-4A392A602BA3")] = _ => Common(Environment.SpecialFolder.CommonVideos),
        [new Guid("AB5FB87B-7CE2-4F83-915D-550846C9537B")] = k => k.GetPath(KnownFolder.Pictures) is { } pictures ? System.IO.Path.Combine(pictures, "Camera Roll") : null,
    };

    /// <summary>The folder holding the user's libraries, or null outside Windows.</summary>
    public static string? LibrariesFolder()
        => OperatingSystem.IsWindows()
            ? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft", "Windows", "Libraries")
            : null;

    public static bool IsLibrary(string? path) => path is not null && path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase);

    /// <summary>The library files in <paramref name="folder"/>, by name. Missing folder → none.</summary>
    public static IReadOnlyList<string> Enumerate(string? folder)
    {
        if (folder is null || !Directory.Exists(folder))
            return [];
        try
        {
            return [.. Directory.EnumerateFiles(folder, "*" + Extension).Order(StringComparer.CurrentCultureIgnoreCase)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Reads a library file; null when it cannot be read or is not a library.</summary>
    public static LibraryDescription? Load(string path, IKnownFolderProvider knownFolders)
    {
        ArgumentNullException.ThrowIfNull(knownFolders);
        try
        {
            using var stream = File.OpenRead(path);
            return Parse(stream, NameFromFile(path), id => KnownFolders.TryGetValue(id, out var resolve) ? resolve(knownFolders) : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether a library shows something the sidebar does not already list: a library whose folders are all pinned
    /// (Windows' Documents library is just the pinned Documents folder) would only repeat those entries.
    /// </summary>
    public static bool AddsTo(LibraryDescription library, IReadOnlyCollection<string> shownFolders)
    {
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(shownFolders);
        return library.Folders.Any(folder => !shownFolders.Any(shown => IO.PathUtil.AreEqual(shown, folder.Path)));
    }

    /// <summary>"Documents" for "…\Documents.library-ms".</summary>
    public static string NameFromFile(string path)
    {
        var name = System.IO.Path.GetFileName(path);
        return name.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) ? name[..^Extension.Length] : name;
    }

    /// <summary>Parses library XML. Locations that resolve to nothing are left out; duplicates are kept once.</summary>
    public static LibraryDescription? Parse(Stream xml, string fallbackName, Func<Guid, string?> resolveKnownFolder)
    {
        ArgumentNullException.ThrowIfNull(resolveKnownFolder);
        var document = new XmlDocument { XmlResolver = null };
        try
        {
            using var reader = XmlReader.Create(xml, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            document.Load(reader);
        }
        catch (XmlException)
        {
            return null;
        }

        var root = document.DocumentElement;
        if (root is null || root.LocalName != "libraryDescription")
            return null;
        var names = new XmlNamespaceManager(document.NameTable);
        names.AddNamespace("l", root.NamespaceURI.Length > 0 ? root.NamespaceURI : Namespace);
        var prefix = root.NamespaceURI.Length > 0 ? "l:" : string.Empty;

        var name = root.SelectSingleNode(prefix + "name", names)?.InnerText.Trim();
        if (string.IsNullOrEmpty(name) || name.StartsWith('@'))
            name = fallbackName;

        var folders = new List<LibraryFolder>();
        var seen = new HashSet<string>(IO.PathUtil.Comparer);
        var connectors = root.SelectNodes($"{prefix}searchConnectorDescriptionList/{prefix}searchConnectorDescription", names);
        if (connectors is not null)
        {
            foreach (XmlNode connector in connectors)
            {
                var url = connector.SelectSingleNode($"{prefix}simpleLocation/{prefix}url", names)?.InnerText.Trim();
                if (Resolve(url, resolveKnownFolder) is not { } folder || !seen.Add(folder))
                    continue;
                var isDefault = string.Equals(connector.SelectSingleNode(prefix + "isDefaultSaveLocation", names)?.InnerText.Trim(), "true", StringComparison.OrdinalIgnoreCase);
                folders.Add(new LibraryFolder(folder, isDefault));
            }
        }

        return new LibraryDescription(name, folders);
    }

    private static string? Resolve(string? url, Func<Guid, string?> resolveKnownFolder)
    {
        if (string.IsNullOrEmpty(url))
            return null;
        const string KnownFolderPrefix = "knownfolder:";
        if (url.StartsWith(KnownFolderPrefix, StringComparison.OrdinalIgnoreCase))
            return Guid.TryParse(url.AsSpan(KnownFolderPrefix.Length), out var id) ? resolveKnownFolder(id) : null;
        if (url.StartsWith("file:", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return uri.LocalPath;
        return System.IO.Path.IsPathFullyQualified(url) ? IO.PathUtil.TrimTrailingSeparator(url) : null;
    }

    private static string? Common(Environment.SpecialFolder folder)
        => Environment.GetFolderPath(folder) is { Length: > 0 } path ? path : null;
}
