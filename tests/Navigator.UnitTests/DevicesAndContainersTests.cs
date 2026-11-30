using System.IO.Compression;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Navigator.Core.Archives;
using Navigator.Core.Libraries;
using Navigator.Core.Navigation;
using Navigator.Core.Platform;
using Navigator.Core.Settings;
using Navigator.Plugins;
using Navigator.Presentation.Localization;
using Navigator.Presentation.Panes;
using Navigator.Presentation.Services;
using Navigator.Presentation.Settings;
using Navigator.Presentation.Shell;
using Navigator.Tests;

namespace Navigator.UnitTests;

/// <summary>ZIP archives as folders, phones and cameras, libraries, Gallery, frequent folders and the jump list.</summary>
[TestClass]
public sealed class DevicesAndContainersTests
{
    private static string Root(string name) => OperatingSystem.IsWindows() ? @"C:\data\" + name : "/data/" + name;

    private static ZipFolderIndex Index(params (string Name, string? Content)[] entries)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(name);
                entry.LastWriteTime = new DateTimeOffset(2024, 5, 6, 7, 8, 10, TimeSpan.Zero);
                if (content is not null)
                {
                    using var writer = new StreamWriter(entry.Open());
                    writer.Write(content);
                }
            }
        }

        buffer.Position = 0;
        using var read = new ZipArchive(buffer, ZipArchiveMode.Read);
        return ZipFolderIndex.Build(read);
    }

    private static string CreateZip(TempDirectory temp, string name, params (string Name, string Content)[] entries)
    {
        var path = temp.Combine(name);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (entryName, content) in entries)
        {
            using var writer = new StreamWriter(archive.CreateEntry(entryName).Open());
            writer.Write(content);
        }

        return path;
    }

    // ── Archive addresses ─────────────────────────────────────

    [TestMethod]
    public void ArchiveAddress_RoundTripsThePathThroughCaseFolding()
    {
        var archive = Root("Фото Літо 2024.zip");
        var address = ArchiveAddress.For(archive, "/Album/Day 1");

        // Locations normalize addresses (lower-case host): the archive's path must survive that.
        var normalized = Location.Remote(address).Path;
        Assert.IsTrue(ArchiveAddress.TryParse(normalized, out var parsedArchive, out var inner));
        Assert.AreEqual(Path.GetFullPath(archive), parsedArchive);
        Assert.AreEqual("/Album/Day 1", inner);
        Assert.IsTrue(normalized!.StartsWith("zip://", StringComparison.Ordinal));
    }

    [TestMethod]
    public void ArchiveAddress_RejectsOtherSchemesAndBrokenHosts()
    {
        Assert.IsFalse(ArchiveAddress.TryParse("sftp://host/dir", out _, out _));
        Assert.IsFalse(ArchiveAddress.TryParse("zip://zz/dir", out _, out _), "not hex");
        Assert.IsFalse(ArchiveAddress.TryParse("zip://" + Convert.ToHexStringLower(Encoding.UTF8.GetBytes("relative.zip")) + "/", out _, out _));
        Assert.IsFalse(ArchiveAddress.TryParse((string?)null, out _, out _));
    }

    [TestMethod]
    [DataRow("photos.zip", true)]
    [DataRow("PHOTOS.ZIP", true)]
    [DataRow("report.docx", false)]
    [DataRow("archive.7z", false)]
    [DataRow(null, false)]
    public void ArchiveAddress_OnlyZipFilesOpenAsFolders(string? name, bool expected)
        => Assert.AreEqual(expected, ArchiveAddress.CanBrowse(name));

    // ── Folder index ──────────────────────────────────────────

    [TestMethod]
    public void Index_CreatesImpliedFoldersAndListsEachLevel()
    {
        var index = Index(("docs/2024/a.txt", "a"), ("docs/b.txt", "bb"), ("readme.md", "r"));

        CollectionAssert.AreEquivalent(new[] { "docs", "readme.md" }, index.List("/")!.Select(i => i.Name).ToArray());
        CollectionAssert.AreEquivalent(new[] { "2024", "b.txt" }, index.List("/docs")!.Select(i => i.Name).ToArray());
        Assert.IsTrue(index.Get("/docs/2024")!.IsDirectory);
        Assert.AreEqual(2, index.Get("/docs/b.txt")!.Length);
        Assert.AreEqual("docs/b.txt", index.Get("/docs/b.txt")!.EntryName);
        Assert.IsNull(index.List("/missing"));
        Assert.IsNull(index.Get("/docs/none.txt"));
        Assert.IsTrue(index.Get("/")!.IsDirectory);
        Assert.AreEqual(5, index.Count);
    }

    [TestMethod]
    public void Index_FolderEntryAfterItsFilesGivesTheFolderItsDate()
    {
        var index = Index(("photos/a.jpg", "x"), ("photos/", null));
        // ZIP keeps local clock times: the year is what survives every time zone.
        Assert.AreEqual(2024, index.Get("/photos")!.LastWriteTimeUtc.Year);
        Assert.AreEqual(default, Index(("implied/a.jpg", "x")).Get("/implied")!.LastWriteTimeUtc);
        Assert.AreEqual(1, index.List("/photos")!.Count);
    }

    [TestMethod]
    public void Index_SkipsEntriesThatWouldLeaveTheArchive()
    {
        var index = Index(("../evil.txt", "x"), ("/abs.txt", "x"), ("a/../../up.txt", "x"), ("ok.txt", "x"));
        CollectionAssert.AreEqual(new[] { "ok.txt" }, index.List("/")!.Select(i => i.Name).ToArray());
    }

    [TestMethod]
    [DataRow(@"dir\file.txt", "/dir/file.txt")]
    [DataRow("dir//file.txt", "/dir/file.txt")]
    [DataRow("dir/", "/dir")]
    [DataRow("C:/x.txt", null)]
    [DataRow("./x.txt", null)]
    [DataRow("", null)]
    public void SafePath_NormalizesOrRefuses(string entry, string? expected) => Assert.AreEqual(expected, ZipFolderIndex.SafePath(entry));

    // ── The archive file system ──────────────────────────────

    [TestMethod]
    public async Task ArchiveFileSystem_ListsAndReadsAndRefusesChanges()
    {
        using var temp = new TempDirectory();
        var zip = CreateZip(temp, "pack.zip", ("notes/today.txt", "hello"), ("top.txt", "t"));
        var fileSystem = ArchiveFileSystem.Instance;
        var root = RemoteUri.Parse(ArchiveAddress.For(zip));

        var top = await fileSystem.ListAsync(root, CancellationToken.None);
        CollectionAssert.AreEquivalent(new[] { "notes", "top.txt" }, top.Select(e => e.Name).ToArray());
        Assert.IsTrue(top.Single(e => e.Name == "notes").IsDirectory);

        var file = root.WithPath("/notes/today.txt");
        Assert.AreEqual(5, (await fileSystem.GetEntryAsync(file, CancellationToken.None))!.Length);
        await using (var stream = await fileSystem.OpenReadAsync(file, CancellationToken.None))
        {
            Assert.AreEqual(5L, stream.Length, "copies can show progress");
            using var reader = new StreamReader(stream);
            Assert.AreEqual("hello", await reader.ReadToEndAsync());
        }

        // The archive is closed with the entry's stream: the file can be replaced right away.
        File.Delete(zip);

        var refused = await Assert.ThrowsAsync<RemoteFileSystemException>(() => fileSystem.CreateFolderAsync(root.WithPath("/new"), CancellationToken.None));
        Assert.AreEqual(RemoteErrorKind.AccessDenied, refused.Kind);
        var missing = await Assert.ThrowsAsync<RemoteFileSystemException>(() => fileSystem.ListAsync(root, CancellationToken.None));
        Assert.AreEqual(RemoteErrorKind.NotFound, missing.Kind);
    }

    [TestMethod]
    public async Task ArchiveFileSystem_ReportsMissingFoldersAndUnreadableArchives()
    {
        using var temp = new TempDirectory();
        var zip = CreateZip(temp, "a.zip", ("x.txt", "x"));
        var broken = temp.CreateFile("broken.zip", "not a zip at all");
        var fileSystem = ArchiveFileSystem.Instance;

        var missing = await Assert.ThrowsAsync<RemoteFileSystemException>(() => fileSystem.ListAsync(RemoteUri.Parse(ArchiveAddress.For(zip, "/nope")), CancellationToken.None));
        Assert.AreEqual(RemoteErrorKind.NotFound, missing.Kind);
        Assert.IsNull(await fileSystem.GetEntryAsync(RemoteUri.Parse(ArchiveAddress.For(zip, "/nope.txt")), CancellationToken.None));
        var invalid = await Assert.ThrowsAsync<RemoteFileSystemException>(() => fileSystem.ListAsync(RemoteUri.Parse(ArchiveAddress.For(broken)), CancellationToken.None));
        Assert.AreEqual(RemoteErrorKind.Other, invalid.Kind);
    }

    [TestMethod]
    public void ArchiveRoot_IsNamedAfterTheArchiveAndGoesUpToItsFolder()
    {
        using var temp = new TempDirectory();
        var zip = temp.Combine("Holiday.zip");
        var root = ArchiveAddress.For(zip);

        Assert.AreEqual("Holiday.zip", ArchiveFileSystem.DisplayName(RemoteUri.Parse(root)));
        Assert.IsNull(ArchiveFileSystem.DisplayName(RemoteUri.Parse(ArchiveAddress.For(zip, "/inner"))));
        Assert.AreEqual(Path.GetFullPath(temp.Path), RemoteFileService.TryGetLocalParent(root));
        Assert.IsNull(RemoteFileService.TryGetLocalParent(ArchiveAddress.For(zip, "/inner")), "below the root, Up stays in the archive");
        Assert.IsNull(RemoteFileService.TryGetLocalParent("sftp://host/"));
    }

    // ── Phones and cameras ───────────────────────────────────

    [TestMethod]
    [DataRow("mtp:host=SAMSUNG_SAMSUNG_Android_R5CW12345XYZ", true, "SAMSUNG SAMSUNG Android")]
    [DataRow("mtp:host=Google_Pixel_8_3A281FDJH000AB", true, "Google Pixel 8")]
    [DataRow("gphoto2:host=Canon_Inc._Canon_Digital_Camera", true, "Canon Inc. Canon Digital Camera")]
    [DataRow("mtp:host=%5Busb%3A002%2C007%5D", true, "")]
    [DataRow("smb-share:server=nas,share=media", false, "")]
    [DataRow("sftp:host=example.com", false, "")]
    [DataRow("", false, "")]
    public void GvfsNames_BecomeReadableDeviceNames(string folder, bool isDevice, string label)
    {
        Assert.AreEqual(isDevice, PortableDevices.TryParseGvfsName(folder, out var parsed));
        Assert.AreEqual(label, parsed);
    }

    [TestMethod]
    public void DeviceIcons_FollowTheKind()
    {
        Assert.AreEqual("DeviceCamera", PortableDevices.IconKey("/run/user/1000/gvfs/gphoto2:host=Nikon"));
        Assert.AreEqual("DevicePhone", PortableDevices.IconKey("/run/user/1000/gvfs/mtp:host=Pixel"));
        Assert.AreEqual(Path.Combine("/run/user/1000", "gvfs"), PortableDevices.GvfsRoot("/run/user/1000"));
        Assert.IsNull(PortableDevices.GvfsRoot(null));
    }

    [TestMethod]
    public void VolumeProvider_ListsGvfsDevicesOnly()
    {
        using var temp = new TempDirectory();
        temp.CreateDirectory("mtp:host=Google_Pixel_8_3A281FDJH000AB");
        temp.CreateDirectory("gphoto2:host=Nikon_DSC_D7500");
        temp.CreateDirectory("smb-share:server=nas,share=media");

        var volumes = new List<VolumeInfo>();
        Navigator.Platform.VolumeProvider.AddPortableDevices(volumes, temp.Path);
        CollectionAssert.AreEquivalent(new[] { "Google Pixel 8", "Nikon DSC D7500" }, volumes.Select(v => v.Label).ToArray());
        Assert.IsTrue(volumes.All(v => v is { Kind: VolumeKind.Device, IsReady: true }));

        Navigator.Platform.VolumeProvider.AddPortableDevices(volumes, temp.Combine("missing"));
        Navigator.Platform.VolumeProvider.AddPortableDevices(volumes, null);
        Assert.AreEqual(2, volumes.Count);
    }

    [TestMethod]
    public void DeviceVolumes_AreNamedAndDescribedAsDevices()
    {
        var localizer = new Localizer();
        var unnamed = HomeViewModel.CreateVolumeItem(new VolumeInfo("/run/user/1000/gvfs/gphoto2:host=%5Busb%3A001%5D", string.Empty, VolumeKind.Device, "mtp", 0, 0, true), localizer);
        Assert.AreEqual(localizer["Drive.Camera"], unnamed.Name);
        Assert.AreEqual(localizer["Drive.PortableDevice"], unnamed.Detail);
        Assert.AreEqual("DeviceCamera", unnamed.IconKey);

        var phone = HomeViewModel.CreateVolumeItem(new VolumeInfo("/run/user/1000/gvfs/mtp:host=Pixel", "Pixel", VolumeKind.Device, "mtp", 0, 0, true), localizer);
        Assert.AreEqual("Pixel", phone.Name);
        Assert.AreEqual("DevicePhone", phone.IconKey);
    }

    // ── Libraries and Gallery ────────────────────────────────

    private const string DocumentsLibrary = """
        <?xml version="1.0" encoding="UTF-8"?>
        <libraryDescription xmlns="http://schemas.microsoft.com/windows/2009/library">
          <name>@shell32.dll,-34575</name>
          <searchConnectorDescriptionList>
            <searchConnectorDescription>
              <isDefaultSaveLocation>true</isDefaultSaveLocation>
              <simpleLocation><url>knownfolder:{FDD39AD0-238F-46AF-ADB4-6C85480369C7}</url></simpleLocation>
            </searchConnectorDescription>
            <searchConnectorDescription>
              <simpleLocation><url>knownfolder:{ED4824AF-DCE4-45A8-81E2-FC7965083634}</url></simpleLocation>
            </searchConnectorDescription>
            <searchConnectorDescription>
              <simpleLocation><url>knownfolder:{00000000-0000-0000-0000-000000000001}</url></simpleLocation>
            </searchConnectorDescription>
            <searchConnectorDescription>
              <simpleLocation><url>{EXTRA}</url></simpleLocation>
            </searchConnectorDescription>
            <searchConnectorDescription>
              <simpleLocation><url>knownfolder:{FDD39AD0-238F-46AF-ADB4-6C85480369C7}</url></simpleLocation>
            </searchConnectorDescription>
          </searchConnectorDescriptionList>
        </libraryDescription>
        """;

    private static LibraryDescription? ParseLibrary(string xml, string fallbackName = "Documents")
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        var known = new Dictionary<Guid, string>
        {
            [new Guid("FDD39AD0-238F-46AF-ADB4-6C85480369C7")] = Root("Documents"),
            [new Guid("ED4824AF-DCE4-45A8-81E2-FC7965083634")] = Root("Public Documents"),
        };
        return LibraryFile.Parse(stream, fallbackName, id => known.GetValueOrDefault(id));
    }

    [TestMethod]
    public void Library_ResolvesKnownFoldersAndPathsOnce()
    {
        var library = ParseLibrary(DocumentsLibrary.Replace("{EXTRA}", Root("Projects"), StringComparison.Ordinal));

        Assert.IsNotNull(library);
        Assert.AreEqual("Documents", library.Name, "resource names fall back to the file name");
        CollectionAssert.AreEqual(new[] { Root("Documents"), Root("Public Documents"), Root("Projects") }, library.Folders.Select(f => f.Path).ToArray());
        Assert.AreEqual(Root("Documents"), library.SaveFolder);
    }

    [TestMethod]
    public void Library_KeepsItsOwnNameAndSkipsRelativeOrUnknownLocations()
    {
        const string Xml = """
            <libraryDescription xmlns="http://schemas.microsoft.com/windows/2009/library">
              <name>Work</name>
              <searchConnectorDescriptionList>
                <searchConnectorDescription><simpleLocation><url>relative\folder</url></simpleLocation></searchConnectorDescription>
                <searchConnectorDescription><simpleLocation><url>knownfolder:not-a-guid</url></simpleLocation></searchConnectorDescription>
              </searchConnectorDescriptionList>
            </libraryDescription>
            """;
        var library = ParseLibrary(Xml, "ignored");
        Assert.AreEqual("Work", library!.Name);
        Assert.AreEqual(0, library.Folders.Count);
        Assert.IsNull(library.SaveFolder);
    }

    [TestMethod]
    public void Library_RejectsOtherXml()
    {
        Assert.IsNull(ParseLibrary("<notALibrary />"));
        Assert.IsNull(ParseLibrary("<broken"));
        Assert.IsNull(ParseLibrary("<?xml version=\"1.0\"?><!DOCTYPE x [<!ENTITY e \"x\">]><libraryDescription>&e;</libraryDescription>"), "DTDs are refused");
    }

    [TestMethod]
    public void LibraryFiles_AreNamedAfterTheFile()
    {
        Assert.AreEqual("Documents", LibraryFile.NameFromFile(Root("Documents.library-ms")));
        Assert.IsTrue(LibraryFile.IsLibrary("Music.LIBRARY-MS"));
        Assert.IsFalse(LibraryFile.IsLibrary("music.lnk"));
        Assert.AreEqual(0, LibraryFile.Enumerate(null).Count);
    }

    [TestMethod]
    public void GalleryFolders_DropNestedAndRepeatedFolders()
    {
        var folders = GalleryFolders.Outermost([Root("Pictures"), Path.Combine(Root("Pictures"), "Camera Roll"), Root("Photos"), Root("Pictures")]);
        CollectionAssert.AreEquivalent(new[] { Root("Pictures"), Root("Photos") }, folders.ToArray());

        var widened = GalleryFolders.Outermost([Path.Combine(Root("Pictures"), "Screenshots"), Root("Pictures")]);
        CollectionAssert.AreEqual(new[] { Root("Pictures") }, widened.ToArray());
    }

    [TestMethod]
    public void GalleryExtensions_ArePicturesAndVideos()
    {
        var extensions = PaneViewModel.GalleryExtensions();
        Assert.IsTrue(extensions.Contains(".jpg"));
        Assert.IsTrue(extensions.Contains(".PNG"));
        Assert.IsTrue(extensions.Contains(".mp4"));
        Assert.IsFalse(extensions.Contains(".pdf"));
    }

    [TestMethod]
    public void LibraryAndGalleryLocations_SurviveSessions()
    {
        var library = Location.Library(Root("Documents.library-ms"));
        Assert.AreEqual(library, Location.TryParse(library.Serialize()));
        Assert.AreEqual(Location.Gallery, Location.TryParse(Location.Gallery.Serialize()));
        Assert.IsNull(Location.TryParse("library:"));

        Assert.IsTrue(library.IsCollection);
        Assert.IsTrue(Location.Gallery.IsCollection);
        Assert.IsTrue(Location.Tag("t").IsCollection);
        Assert.IsFalse(Location.Folder(Root("x")).IsCollection);
        Assert.IsFalse(Location.Remote("zip://00/").IsCollection);
    }

    // ── Frequent folders ─────────────────────────────────────

    private static readonly DateTime Now = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

    [TestMethod]
    public void Ranking_NeedsRepeatedVisitsAndFavorsRecentUse()
    {
        var ranking = new FrequentFolderRanking();
        ranking.Record(Root("once"), Now);
        for (var i = 0; i < 3; i++)
            ranking.Record(Root("old"), Now - TimeSpan.FromDays(30));
        for (var i = 0; i < 2; i++)
            ranking.Record(Root("recent"), Now - TimeSpan.FromHours(1));

        // "old" had 3 visits a month (≈2 half-lives) ago: worth ≈0.68 now; "recent" ≈2.
        CollectionAssert.AreEqual(new[] { Root("recent") }, ranking.Top(10, Now).ToArray());
        CollectionAssert.AreEqual(new[] { Root("recent"), Root("once"), Root("old") }, ranking.Top(10, Now, minimumScore: 0).ToArray());
        Assert.AreEqual(1.5, FrequentFolderRanking.ScoreAt(new FrequentFolderEntry("x", 3, Now - FrequentFolderRanking.HalfLife), Now), 1e-9);
    }

    [TestMethod]
    public void Ranking_IsBoundedAndForgets()
    {
        var ranking = new FrequentFolderRanking();
        ranking.Record(Root("keep"), Now);
        ranking.Record(Root("keep"), Now);
        for (var i = 0; i < FrequentFolderRanking.Capacity + 20; i++)
            ranking.Record(Root("f" + i), Now);

        Assert.AreEqual(FrequentFolderRanking.Capacity, ranking.Count);
        Assert.IsTrue(ranking.Entries.Any(e => e.Path == Root("keep")), "the weakest folders make room, not the strong ones");
        Assert.IsTrue(ranking.Remove(Root("keep")));
        Assert.IsFalse(ranking.Remove(Root("keep")));
        ranking.Clear();
        Assert.AreEqual(0, ranking.Count);
    }

    [TestMethod]
    public void Ranking_IgnoresBrokenSavedEntries()
    {
        var ranking = new FrequentFolderRanking([
            new FrequentFolderEntry(Root("a"), 2, Now),
            new FrequentFolderEntry(Root("a"), 5, Now),
            new FrequentFolderEntry(string.Empty, 2, Now),
            new FrequentFolderEntry(Root("b"), double.NaN, Now),
            new FrequentFolderEntry(Root("c"), -1, Now),
        ]);
        Assert.AreEqual(1, ranking.Count);
    }

    [TestMethod]
    public void FrequentFolders_AnnounceOnlyChangesOfTheTopAndPersist()
    {
        using var temp = new TempDirectory();
        var file = temp.Combine("frequent.json");
        var changes = 0;
        using (var frequent = new FrequentFolders(file, () => Now))
        {
            frequent.Changed += (_, _) => changes++;
            frequent.Record(Root("a"));
            Assert.AreEqual(0, changes, "one visit does not make a folder frequent");
            frequent.Record(Root("a"));
            Assert.AreEqual(1, changes);
            frequent.Record(Root("a"));
            Assert.AreEqual(1, changes, "the top did not change");
            frequent.Record("sftp://host/dir");
            frequent.Record("sftp://host/dir");
            CollectionAssert.AreEqual(new[] { Root("a") }, frequent.Top.ToArray(), "server folders are not recorded");
            frequent.Flush();
        }

        using (var reloaded = new FrequentFolders(file, () => Now))
        {
            CollectionAssert.AreEqual(new[] { Root("a") }, reloaded.Top.ToArray());
            reloaded.Remove(Root("a"));
            Assert.AreEqual(0, reloaded.Top.Count);
        }

        using var cleared = new FrequentFolders(file, () => Now);
        Assert.AreEqual(0, cleared.Top.Count, "removal was saved on dispose");
    }

    // ── Jump list ────────────────────────────────────────────

    [TestMethod]
    [DataRow(@"C:\Users\me\Documents")]
    [DataRow(@"C:\")]
    [DataRow(@"\\server\share\")]
    [DataRow(@"D:\with space\")]
    public void JumpListArguments_RoundTrip(string path)
        => Assert.AreEqual(path, JumpListArguments.Unquote(JumpListArguments.Quote(path)));

    [TestMethod]
    public void JumpListArguments_RejectForeignCommandLines()
    {
        Assert.IsNull(JumpListArguments.Unquote(null));
        Assert.IsNull(JumpListArguments.Unquote("\"a\" \"b\""));
        Assert.AreEqual(@"C:\plain", JumpListArguments.Unquote(@"C:\plain"));
    }

    private sealed class RecordingJumpList : IJumpList
    {
        public List<IReadOnlyList<JumpListCategory>> Updates { get; } = [];

        public List<string> RemovedByUser { get; } = [];

        public bool IsSupported => true;

        public IReadOnlyList<string> Update(IReadOnlyList<JumpListCategory> categories)
        {
            Updates.Add(categories);
            return [.. RemovedByUser];
        }
    }

    private sealed class NoKnownFolders : IKnownFolderProvider
    {
        public string? GetPath(KnownFolder folder) => null;
    }

    [TestMethod]
    public void JumpList_ListsPinnedThenFrequentAndForgetsRemovedFolders()
    {
        using var temp = new TempDirectory();
        using var settings = new SettingsService(new SettingsStore(temp.Combine("settings.json")), NullLogger<SettingsService>.Instance);
        settings.Update("sidebar", s => s.Sidebar.PinnedFolders = [Root("Work")]);
        var pins = new PinnedFolders(settings, new NoKnownFolders());
        using var frequent = new FrequentFolders(null, () => Now);
        foreach (var path in new[] { Root("Work"), Root("Work"), Root("Photos"), Root("Photos"), Root("Music"), Root("Music") })
            frequent.Record(path);
        var jumpList = new RecordingJumpList();
        using var updater = new JumpListUpdater(jumpList, pins, frequent, settings, new Localizer());

        var categories = updater.BuildCategories();
        Assert.AreEqual(2, categories.Count);
        CollectionAssert.AreEqual(new[] { "Work" }, categories[0].Folders.Select(f => f.Title).ToArray());
        CollectionAssert.AreEquivalent(new[] { Root("Photos"), Root("Music") }, categories[1].Folders.Select(f => f.Path).ToArray(), "pinned folders are not repeated");

        updater.Forget([Root("Photos")]);
        CollectionAssert.AreEqual(new[] { Root("Music") }, updater.BuildCategories()[1].Folders.Select(f => f.Path).ToArray());
        Assert.IsFalse(frequent.Top.Contains(Root("Photos")));

        settings.Update("home", s => s.General.ShowFrequentFolders = false);
        Assert.AreEqual(1, updater.BuildCategories().Count, "frequent folders can be turned off");
    }

    [TestMethod]
    public void JumpList_DoesNothingWhereUnsupported()
    {
        Assert.IsFalse(UnsupportedJumpList.Instance.IsSupported);
        Assert.AreEqual(0, UnsupportedJumpList.Instance.Update([new JumpListCategory("x", [new JumpListFolder(Root("a"), "a")])]).Count);
    }

    // ── Settings ─────────────────────────────────────────────

    [TestMethod]
    public void NewSettings_AreOnByDefaultAndSurviveOlderFiles()
    {
        var settings = new AppSettings();
        Assert.IsTrue(settings.FilesAndFolders.OpenZipAsFolder);
        Assert.IsTrue(settings.General.ShowFrequentFolders);
        Assert.IsTrue(settings.Sidebar.ShowGallery);
        Assert.IsTrue(settings.Sidebar.ShowLibraries);

        using var temp = new TempDirectory();
        var file = temp.CreateFile("settings.json", """{ "filesAndFolders": { "showHiddenItems": true } }""");
        var loaded = new SettingsStore(file).Load().Settings;
        Assert.IsTrue(loaded.FilesAndFolders.ShowHiddenItems);
        Assert.IsTrue(loaded.FilesAndFolders.OpenZipAsFolder);
    }
}
