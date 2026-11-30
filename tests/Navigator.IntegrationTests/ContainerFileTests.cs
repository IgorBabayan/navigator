using System.IO.Compression;
using Navigator.Core.Archives;
using Navigator.Core.Libraries;
using Navigator.Core.Platform;
using Navigator.Tests;

namespace Navigator.IntegrationTests;

/// <summary>Archive indexes and library files read from real files.</summary>
[TestClass]
public sealed class ContainerFileTests
{
    private sealed class FixedKnownFolders(Dictionary<KnownFolder, string> folders) : IKnownFolderProvider
    {
        public string? GetPath(KnownFolder folder) => folders.GetValueOrDefault(folder);
    }

    private static void WriteZip(string path, params string[] entries)
    {
        if (File.Exists(path))
            File.Delete(path);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var entry in entries)
        {
            using var writer = new StreamWriter(archive.CreateEntry(entry).Open());
            writer.Write(entry);
        }
    }

    [TestMethod]
    public void ArchiveIndex_IsCachedUntilTheArchiveChanges()
    {
        using var temp = new TempDirectory();
        var zip = temp.Combine("data.zip");
        WriteZip(zip, "a.txt");

        var first = ZipFolderIndex.Load(zip);
        Assert.AreSame(first, ZipFolderIndex.Load(zip), "browsing folder after folder reads the directory once");

        WriteZip(zip, "a.txt", "b/c.txt");
        File.SetLastWriteTimeUtc(zip, DateTime.UtcNow.AddMinutes(1));
        var second = ZipFolderIndex.Load(zip);
        Assert.AreNotEqual(first, second);
        CollectionAssert.AreEquivalent(new[] { "a.txt", "b" }, second.List("/")!.Select(i => i.Name).ToArray());
    }

    [TestMethod]
    public void ArchiveIndex_MissingArchiveIsReported()
    {
        using var temp = new TempDirectory();
        Assert.ThrowsExactly<FileNotFoundException>(() => ZipFolderIndex.Load(temp.Combine("none.zip")));
    }

    [TestMethod]
    public void Libraries_AreReadFromTheirFolder()
    {
        using var temp = new TempDirectory();
        var documents = temp.CreateDirectory("Documents");
        var projects = temp.CreateDirectory("Projects");
        var libraries = temp.CreateDirectory("Libraries");
        File.WriteAllText(Path.Combine(libraries, "Documents.library-ms"), $"""
            <libraryDescription xmlns="http://schemas.microsoft.com/windows/2009/library">
              <name>@shell32.dll,-34575</name>
              <searchConnectorDescriptionList>
                <searchConnectorDescription><simpleLocation><url>knownfolder:{"{"}FDD39AD0-238F-46AF-ADB4-6C85480369C7{"}"}</url></simpleLocation></searchConnectorDescription>
                <searchConnectorDescription><isDefaultSaveLocation>true</isDefaultSaveLocation><simpleLocation><url>{projects}</url></simpleLocation></searchConnectorDescription>
              </searchConnectorDescriptionList>
            </libraryDescription>
            """);
        File.WriteAllText(Path.Combine(libraries, "notes.txt"), "not a library");
        var known = new FixedKnownFolders(new() { [KnownFolder.Documents] = documents });

        var files = LibraryFile.Enumerate(libraries);
        Assert.AreEqual(1, files.Count);
        var library = LibraryFile.Load(files[0], known);
        Assert.IsNotNull(library);
        Assert.AreEqual("Documents", library.Name);
        CollectionAssert.AreEqual(new[] { documents, projects }, library.Folders.Select(f => f.Path).ToArray());
        Assert.AreEqual(projects, library.SaveFolder);
        Assert.IsNull(LibraryFile.Load(Path.Combine(libraries, "missing.library-ms"), known));
    }

    [TestMethod]
    public void Gallery_UsesPicturesAndThePicturesLibrary()
    {
        using var temp = new TempDirectory();
        var pictures = temp.CreateDirectory("Pictures");
        var shared = temp.CreateDirectory("Shared photos");
        var libraries = temp.CreateDirectory("Libraries");
        File.WriteAllText(Path.Combine(libraries, "Pictures.library-ms"), $"""
            <libraryDescription xmlns="http://schemas.microsoft.com/windows/2009/library">
              <searchConnectorDescriptionList>
                <searchConnectorDescription><simpleLocation><url>knownfolder:{"{"}33E28130-4E1E-4676-835A-98395C3BC3BB{"}"}</url></simpleLocation></searchConnectorDescription>
                <searchConnectorDescription><simpleLocation><url>{shared}</url></simpleLocation></searchConnectorDescription>
              </searchConnectorDescriptionList>
            </libraryDescription>
            """);
        var known = new FixedKnownFolders(new() { [KnownFolder.Pictures] = pictures });

        CollectionAssert.AreEquivalent(new[] { pictures, shared }, GalleryFolders.Resolve(known, libraries).ToArray());
        CollectionAssert.AreEqual(new[] { pictures }, GalleryFolders.Resolve(known, null).ToArray(), "no libraries outside Windows");
        Assert.AreEqual(0, GalleryFolders.Resolve(new FixedKnownFolders([]), null).Count);
    }
}
