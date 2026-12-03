using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging.Abstractions;
using Navigator.Core.Archives;
using Navigator.Core.IO;
using Navigator.Core.Libraries;
using Navigator.Core.Navigation;
using Navigator.Core.Platform;
using Navigator.Core.Settings;
using Navigator.Presentation.Details;
using Navigator.Presentation.Items;
using Navigator.Presentation.Localization;
using Navigator.Presentation.Menus;
using Navigator.Presentation.Services;
using Navigator.Presentation.Settings;
using Navigator.Presentation.Shell;
using Navigator.Tests;

namespace Navigator.UnitTests;

/// <summary>
/// Libraries next to pinned folders, drive tools, Print and Pin to Start, Folder Options (empty drives, colors, full
/// path), folder templates, the Details pane, the Drives tree watcher and the sidebar's eject button.
/// </summary>
[TestClass]
public sealed class SmallerItemsTests
{
    private static string Root(string name) => OperatingSystem.IsWindows() ? @"C:\data\" + name : "/data/" + name;

    private static VolumeInfo Volume(string root, VolumeKind kind, bool ready = true) => new(root, string.Empty, kind, "NTFS", 100, 50, ready);

    // ── Libraries ────────────────────────────────────────────

    [TestMethod]
    public void Libraries_ThatOnlyRepeatPinnedFoldersAreLeftOut()
    {
        var documents = new LibraryDescription("Documents", [new LibraryFolder(Root("Documents"), true)]);
        var work = new LibraryDescription("Work", [new LibraryFolder(Root("Documents"), true), new LibraryFolder(Root("Projects"), false)]);
        string[] pinned = [Root("Desktop"), Root("Documents")];

        Assert.IsFalse(LibraryFile.AddsTo(documents, pinned), "Documents library = pinned Documents folder");
        Assert.IsTrue(LibraryFile.AddsTo(work, pinned), "a library with an unpinned folder still shows");
        Assert.IsTrue(LibraryFile.AddsTo(documents, []), "with Pinned hidden, libraries are not duplicates");
        Assert.IsFalse(LibraryFile.AddsTo(new LibraryDescription("Empty", []), pinned), "an empty library shows nothing");
    }

    // ── Drive tools ──────────────────────────────────────────

    [TestMethod]
    public void WindowsDriveTools_FollowTheDriveKind()
    {
        CollectionAssert.AreEqual(new[] { DriveTool.CleanUp, DriveTool.Optimize, DriveTool.BitLocker },
            DriveToolRules.ForWindows(Volume(@"C:\", VolumeKind.Fixed), 'C', true, true, true).ToArray(), "the system drive is never formatted");
        CollectionAssert.AreEqual(new[] { DriveTool.Format, DriveTool.CleanUp, DriveTool.Optimize },
            DriveToolRules.ForWindows(Volume(@"D:\", VolumeKind.Fixed), 'c', true, true, false).ToArray(), "no BitLocker where Windows lacks it");
        CollectionAssert.AreEqual(new[] { DriveTool.Format },
            DriveToolRules.ForWindows(Volume(@"E:\", VolumeKind.Removable, ready: false), 'C', true, true, true).ToArray(), "a drive without media can only be formatted");
        Assert.AreEqual(0, DriveToolRules.ForWindows(Volume(@"Z:\", VolumeKind.Network), 'C', true, true, true).Count);
        Assert.AreEqual(0, DriveToolRules.ForWindows(Volume(@"F:\", VolumeKind.Optical), 'C', true, true, true).Count);
        Assert.AreEqual(0, DriveToolRules.ForWindows(Volume(@"\\server\share", VolumeKind.Fixed), 'C', true, true, true).Count);
    }

    [TestMethod]
    public void LinuxDriveTools_NeedTheirPrograms()
    {
        CollectionAssert.AreEqual(new[] { DriveTool.Format, DriveTool.CleanUp },
            DriveToolRules.ForLinux(Volume("/media/usb", VolumeKind.Removable), hasDisks: true, hasUsageAnalyzer: true, isBlockDevice: true).ToArray());
        CollectionAssert.AreEqual(new[] { DriveTool.CleanUp },
            DriveToolRules.ForLinux(Volume("/", VolumeKind.Fixed), true, true, true).ToArray(), "the root file system is not formatted");
        Assert.AreEqual(0, DriveToolRules.ForLinux(Volume("/media/usb", VolumeKind.Removable), false, false, true).Count);
        Assert.AreEqual(0, DriveToolRules.ForLinux(Volume("/run/user/1000/gvfs/mtp:host=x", VolumeKind.Device), true, true, false).Count);
    }

    [TestMethod]
    [DataRow(@"D:\", 'D')]
    [DataRow("e:", 'E')]
    [DataRow("/media/usb", null)]
    [DataRow(@"\\server\share", null)]
    public void DriveLetters_AreReadFromRoots(string root, char? letter) => Assert.AreEqual(letter, DriveToolRules.DriveLetter(root));

    [TestMethod]
    public void DriveTools_AreNamedForWhatTheyOpen()
    {
        Assert.AreEqual("Command.FormatDrive", DriveActions.ToolText(DriveTool.Format).Key);
        Assert.AreEqual(OperatingSystem.IsWindows() ? "Command.DiskCleanup" : "Command.DiskUsage", DriveActions.ToolText(DriveTool.CleanUp).Key);
        Assert.AreEqual("Command.OptimizeDrive", DriveActions.ToolText(DriveTool.Optimize).Key);
        Assert.AreEqual("Command.BitLocker", DriveActions.ToolText(DriveTool.BitLocker).Key);
        var text = new Localizer();
        foreach (var tool in Enum.GetValues<DriveTool>())
            Assert.AreNotEqual(DriveActions.ToolText(tool).Key, text[DriveActions.ToolText(tool).Key], "every tool has a translated name");
    }

    [TestMethod]
    public async Task UnsupportedSystems_OfferNoTools()
    {
        var none = UnsupportedSystemTools.Instance;
        Assert.AreEqual(0, none.GetTools(Volume(@"D:\", VolumeKind.Fixed)).Count);
        Assert.IsFalse(await none.RunAsync(Volume(@"D:\", VolumeKind.Fixed), DriveTool.Format, 0));
        Assert.IsFalse(none.CanPrint(Root("a.pdf")));
        Assert.IsFalse(none.CanPinToStart(Root("app.exe"), false));
        var services = ItemActionServices.Unsupported;
        Assert.AreSame(UnsupportedSystemTools.Instance, services.DriveTools);
        Assert.AreSame(UnsupportedSystemTools.Instance, services.Verbs);
    }

    // ── Sidebar eject button ─────────────────────────────────

    private static SidebarItemViewModel DriveEntry(params SidebarCommandViewModel[] commands)
        => new("USB (E:)", "DriveRemovable", Location.Folder(Root("usb"))) { Commands = commands };

    [TestMethod]
    public async Task SidebarDrive_WithEjectAction_ShowsTheButtonRunningTheMenuCommand()
    {
        var ejected = 0;
        var eject = new AsyncRelayCommand(() => { ejected++; return Task.CompletedTask; });
        var entry = DriveEntry(
            new SidebarCommandViewModel("Eject", "Eject", false, eject, SidebarCommandIds.Eject),
            new SidebarCommandViewModel("Format", "Eraser", true, new AsyncRelayCommand(() => Task.CompletedTask)));

        Assert.IsTrue(entry.CanEject, "a removable drive shows the eject button");
        Assert.AreSame(eject, entry.EjectCommand, "the button runs the context menu's own Eject command");
        Assert.AreEqual(2, entry.Commands.Count, "Eject stays in the context menu too");

        await entry.EjectCommand!.ExecuteAsync(null);
        Assert.AreEqual(1, ejected);
    }

    [TestMethod]
    public void SidebarDrive_WithoutEjectAction_HasNoButton()
    {
        Assert.IsFalse(DriveEntry().CanEject, "fixed drive: no actions");
        Assert.IsNull(DriveEntry().EjectCommand);

        // Only the well-known id counts: a plugin action that happens to be titled "Eject" is not the drive's eject.
        var plugin = DriveEntry(new SidebarCommandViewModel("Eject", "Eject", false, new AsyncRelayCommand(() => Task.CompletedTask)));
        Assert.IsFalse(plugin.CanEject);

        var network = DriveEntry(new SidebarCommandViewModel("Disconnect", "LanDisconnect", true, new AsyncRelayCommand(() => Task.CompletedTask)));
        Assert.IsFalse(network.CanEject, "network drives disconnect from the menu, no eject button");
    }

    [TestMethod]
    public async Task SidebarDrive_EjectButtonIsDisabledWhileEjecting()
    {
        var release = new TaskCompletionSource();
        var entry = DriveEntry(new SidebarCommandViewModel("Eject", "Eject", false, new AsyncRelayCommand(() => release.Task), SidebarCommandIds.Eject));

        var running = entry.EjectCommand!.ExecuteAsync(null);
        Assert.IsFalse(entry.EjectCommand.CanExecute(null), "a second click cannot start a second ejection");

        release.SetResult();
        await running;
        Assert.IsTrue(entry.EjectCommand.CanExecute(null));
    }

    [TestMethod]
    public void SidebarEntry_NullCommands_AreTreatedAsNone()
    {
        var entry = new SidebarItemViewModel("Home", "Home", Location.Folder(Root("home"))) { Commands = null! };
        Assert.AreEqual(0, entry.Commands.Count);
        Assert.IsFalse(entry.HasCommands);
        Assert.IsFalse(entry.CanEject);
    }

    // ── Ejected drives leave the drive lists ─────────────────

    private sealed class ManualVolumes : IVolumeProvider
    {
        public IReadOnlyList<VolumeInfo> Volumes { get; set; } = [];

        public int Queries { get; private set; }

        public IReadOnlyList<VolumeInfo> GetVolumes()
        {
            Queries++;
            return Volumes;
        }

        public event EventHandler? VolumesChanged;

        public void RaiseChanged() => VolumesChanged?.Invoke(this, EventArgs.Empty);
    }

    private static string DriveRoot(string letter) => OperatingSystem.IsWindows() ? letter + @":" : "/media/" + letter;

    private static void Eject(IVolumeProvider volumes, string root) => volumes.MarkEjected(root);

    private static string[] Roots(IVolumeProvider volumes) => [.. volumes.GetVolumes().Select(v => v.RootPath)];

    [TestMethod]
    public void EjectedDrive_RefreshesListenersAtOnceAndDropsTheCachedListing()
    {
        var inner = new ManualVolumes { Volumes = [Volume(DriveRoot("C"), VolumeKind.Fixed), Volume(DriveRoot("E"), VolumeKind.Removable)] };
        using var cache = new VolumeSnapshotCache(inner, () => 0); // the clock never moves: only an event can drop the snapshot
        var changed = 0;
        cache.VolumesChanged += (_, _) => changed++;
        _ = cache.GetVolumes();
        Assert.AreEqual(1, inner.Queries);

        // The drive letter disappeared, but Windows' letter-based polling has not run yet.
        inner.Volumes = [Volume(DriveRoot("C"), VolumeKind.Fixed)];
        cache.MarkEjected(DriveRoot("E"));

        Assert.AreEqual(1, changed, "every sidebar and Home re-read the drives right after ejecting");
        CollectionAssert.AreEqual(new[] { DriveRoot("C") }, Roots(cache));
        Assert.AreEqual(2, inner.Queries, "the cached listing was dropped");
    }

    [TestMethod]
    public void EjectedDrive_KeepingItsLetterWithoutMedia_IsHiddenUntilTheMediaIsBack()
    {
        // Windows keeps E: for many USB sticks and card readers after "Eject": listed, but not ready.
        var inner = new ManualVolumes { Volumes = [Volume(DriveRoot("C"), VolumeKind.Fixed), Volume(DriveRoot("E"), VolumeKind.Removable, ready: false)] };
        using var cache = new VolumeSnapshotCache(inner, () => 0);
        cache.VolumesChanged += (_, _) => { }; // the cache follows the provider's changes only while someone listens
        cache.MarkEjected(DriveRoot("E"));
        CollectionAssert.AreEqual(new[] { DriveRoot("C") }, Roots(cache), "hidden even with \"Hide empty drives\" off");

        // Re-inserted (or re-plugged, same letter): ready again, so it shows.
        inner.Volumes = [Volume(DriveRoot("C"), VolumeKind.Fixed), Volume(DriveRoot("E"), VolumeKind.Removable)];
        inner.RaiseChanged();
        CollectionAssert.AreEqual(new[] { DriveRoot("C"), DriveRoot("E") }, Roots(cache));

        // Forgotten once back: media later pulled without ejecting follows the usual "Hide empty drives" rule.
        inner.Volumes = [Volume(DriveRoot("C"), VolumeKind.Fixed), Volume(DriveRoot("E"), VolumeKind.Removable, ready: false)];
        inner.RaiseChanged();
        CollectionAssert.AreEqual(new[] { DriveRoot("C"), DriveRoot("E") }, Roots(cache));
    }

    [TestMethod]
    public void EjectedDrive_ThatWasUnplugged_IsForgotten()
    {
        var inner = new ManualVolumes { Volumes = [Volume(DriveRoot("C"), VolumeKind.Fixed)] };
        using var cache = new VolumeSnapshotCache(inner, () => 0);
        cache.VolumesChanged += (_, _) => { };
        cache.MarkEjected(DriveRoot("E"));
        CollectionAssert.AreEqual(new[] { DriveRoot("C") }, Roots(cache));

        // Another stick gets the same letter later, its media still spinning up: listed as usual.
        inner.Volumes = [Volume(DriveRoot("C"), VolumeKind.Fixed), Volume(DriveRoot("E"), VolumeKind.Removable, ready: false)];
        inner.RaiseChanged();
        CollectionAssert.AreEqual(new[] { DriveRoot("C"), DriveRoot("E") }, Roots(cache));
    }

    [TestMethod]
    public void EjectedDrive_MatchesItsRootWithOrWithoutTrailingSeparator()
    {
        var root = DriveRoot("E");
        var inner = new ManualVolumes { Volumes = [Volume(PathUtil.TrimTrailingSeparator(root), VolumeKind.Removable, ready: false)] };
        using var cache = new VolumeSnapshotCache(inner, () => 0);
        cache.MarkEjected(root + (OperatingSystem.IsWindows() ? string.Empty : "/"));
        Assert.AreEqual(0, cache.GetVolumes().Count);
    }

    [TestMethod]
    public void VolumeListing_IsNotCopiedWhileNothingIsHidden()
    {
        IReadOnlyList<VolumeInfo> listed = [Volume(DriveRoot("C"), VolumeKind.Fixed), Volume(DriveRoot("E"), VolumeKind.Removable)];
        var inner = new ManualVolumes { Volumes = listed };
        using var cache = new VolumeSnapshotCache(inner, () => 0);
        Assert.AreSame(listed, cache.GetVolumes(), "no ejected drives: the provider's list is passed through as is");

        cache.MarkEjected(DriveRoot("F")); // not listed: forgotten on the next read, nothing filtered
        Assert.AreSame(listed, cache.GetVolumes());
    }

    [TestMethod]
    public void MarkEjected_IsANoOpForProvidersWithoutACache()
    {
        var plain = new ManualVolumes { Volumes = [Volume(DriveRoot("E"), VolumeKind.Removable, ready: false)] };
        Eject(plain, DriveRoot("E"));
        Assert.AreEqual(1, Roots(plain).Length);
    }

    // ── Print and Pin to Start ───────────────────────────────

    [TestMethod]
    [DataRow("app.exe", false, true)]
    [DataRow("Tool.LNK", false, true)]
    [DataRow("site.url", false, true)]
    [DataRow("Projects", true, true)]
    [DataRow("notes.txt", false, false)]
    public void PinToStart_ProgramsShortcutsAndFolders(string name, bool isDirectory, bool expected)
        => Assert.AreEqual(expected, DriveToolRules.IsPinnableToStart(Root(name), isDirectory));

    [TestMethod]
    [DataRow("report.pdf", true)]
    [DataRow("photo.JPG", true)]
    [DataRow("notes.txt", true)]
    [DataRow("book.docx", false)]
    [DataRow("archive.zip", false)]
    public void Cups_PrintsDocumentsTextAndPictures(string name, bool expected)
        => Assert.AreEqual(expected, DriveToolRules.IsPrintableByCups(name));

    private sealed class Probe(bool runnable) : ICommand
    {
        public event EventHandler? CanExecuteChanged
        {
            add { }
            remove { }
        }

        public bool CanExecute(object? parameter) => runnable;

        public void Execute(object? parameter)
        {
        }
    }

    private static List<string> ItemMenu(bool canPrint, bool canPin)
    {
        var text = new Localizer();
        var any = new Probe(true);
        var commands = new PaneMenuCommands
        {
            Open = any, OpenInNewTab = any, OpenInNewWindow = any, OpenInOtherPane = any, OpenFileLocation = any,
            RunAsAdministrator = any, RunAsOtherUser = any, Cut = any, Copy = any, Paste = any, PasteIntoFolder = any,
            CopyPath = any, CreateFolderWithSelection = any, CreateShortcut = any, Rename = any, Delete = any,
            DeletePermanently = any, Properties = any, Restore = any, Download = any, Upload = any, TogglePin = any,
            Compress = any, CompressEach = any, ExtractFiles = any, ExtractSmart = any, ExtractHere = any,
            ExtractToFolder = any, OpenInCodeEditor = any, OpenTerminal = any, ToggleTag = any, RemoveTag = any, Duplicate = any,
            RevealInSystem = any, SetLayout = any, SortBy = any, ToggleSortDirection = any, SetGroupBy = any,
            Refresh = any, NewFolder = any, NewFile = any, EmptyTrash = any, SelectAll = any,
            Print = new Probe(canPrint), PinToStart = new Probe(canPin),
        };
        var item = new FileItemViewModel(new FileEntry("app.exe", Root("app.exe"), false, 1, DateTime.UtcNow, DateTime.UtcNow, FileAttributes.Normal),
            new ItemDisplayContext(text, showExtensions: true));
        var entries = PaneMenuComposer.ForItems(new PaneMenuInput
        {
            Text = text,
            Commands = commands,
            Settings = new GeneralSettings(),
            Selection = SelectionTraits.Collect([item], ArchiveService.IsSupportedArchive, _ => ElevationOptions.None),
            OpenWithEntries = _ => Task.FromResult<IReadOnlyList<MenuEntry>>([]),
            SendToEntries = _ => Task.FromResult<IReadOnlyList<MenuEntry>>([]),
        });
        return [.. entries.Where(e => !e.IsSeparator && !e.InStrip && e.IsWanted).Select(e => e.Label)];
    }

    [TestMethod]
    public void ItemMenu_OffersPrintAndPinToStartWhenTheSystemCan()
    {
        var text = new Localizer();
        var both = ItemMenu(canPrint: true, canPin: true);
        CollectionAssert.Contains(both, text["Command.Print"]);
        CollectionAssert.Contains(both, text["Command.PinToStart"]);

        var neither = ItemMenu(canPrint: false, canPin: false);
        CollectionAssert.DoesNotContain(neither, text["Command.Print"]);
        CollectionAssert.DoesNotContain(neither, text["Command.PinToStart"]);
    }

    // ── Folder Options ───────────────────────────────────────

    [TestMethod]
    public void HideEmptyDrives_DropsOnlyRemovableAndOpticalDrivesWithoutMedia()
    {
        Assert.IsFalse(VolumeFilter.IsShown(Volume(@"E:\", VolumeKind.Removable, ready: false), hideEmptyDrives: true));
        Assert.IsFalse(VolumeFilter.IsShown(Volume(@"F:\", VolumeKind.Optical, ready: false), hideEmptyDrives: true));
        Assert.IsTrue(VolumeFilter.IsShown(Volume(@"E:\", VolumeKind.Removable, ready: false), hideEmptyDrives: false));
        Assert.IsTrue(VolumeFilter.IsShown(Volume(@"E:\", VolumeKind.Removable), hideEmptyDrives: true));
        Assert.IsTrue(VolumeFilter.IsShown(Volume(@"Z:\", VolumeKind.Network, ready: false), hideEmptyDrives: true), "a disconnected share stays");
        Assert.IsTrue(VolumeFilter.IsShown(Volume(@"D:\", VolumeKind.Fixed, ready: false), hideEmptyDrives: true));
    }

    [TestMethod]
    public void EncryptedAndCompressedNames_AreTintedOnlyWhenAsked()
    {
        var text = new Localizer();
        FileItemViewModel Item(FileAttributes attributes, bool colors)
            => new(new FileEntry("a.txt", Root("a.txt"), false, 1, DateTime.UtcNow, DateTime.UtcNow, attributes),
                new ItemDisplayContext(text, true) { ColorEncryptedAndCompressed = colors });

        Assert.IsTrue(Item(FileAttributes.Encrypted, colors: true).IsEncryptedTint);
        Assert.IsTrue(Item(FileAttributes.Compressed, colors: true).IsCompressedTint);
        var both = Item(FileAttributes.Encrypted | FileAttributes.Compressed, colors: true);
        Assert.IsTrue(both.IsEncryptedTint);
        Assert.IsFalse(both.IsCompressedTint, "encryption wins, as in Explorer");
        Assert.IsFalse(Item(FileAttributes.Encrypted, colors: false).IsEncryptedTint);
        Assert.IsFalse(Item(FileAttributes.Normal, colors: true).IsCompressedTint);
    }

    [TestMethod]
    public void WindowTitle_ShowsTheFullPathWhenAsked()
    {
        Assert.AreEqual("Projects — Navigator", ShellViewModel.TitleFor("Projects", Root("Projects"), fullPath: false));
        Assert.AreEqual(Root("Projects") + " — Navigator", ShellViewModel.TitleFor("Projects", Root("Projects"), fullPath: true));
        Assert.AreEqual("Home — Navigator", ShellViewModel.TitleFor("Home", null, fullPath: true), "views without a folder keep their name");
    }

    [TestMethod]
    public void NewFolderOptions_HaveExplorersDefaults()
    {
        var files = new FilesAndFoldersSettings();
        Assert.IsTrue(files.HideEmptyDrives);
        Assert.IsFalse(files.ShowEncryptedOrCompressedInColor);
        Assert.IsFalse(files.ShowFullPathInTitleBar);
        Assert.AreEqual(0, files.FolderTemplates.Count);
    }

    // ── Folder templates ─────────────────────────────────────

    [TestMethod]
    public void FolderTemplates_ApplyToTheFolderAndOptionallyBelowIt()
    {
        var photos = Root("Photos");
        var docs = Root("Docs");
        var templates = new Dictionary<string, FolderTemplateSetting>(PathUtil.Comparer)
        {
            [photos] = new() { Template = FolderTemplate.Pictures, IncludeSubfolders = true },
            [docs] = new() { Template = FolderTemplate.Documents },
        };

        Assert.AreEqual(FolderTemplate.Pictures, FolderTemplates.Resolve(photos, templates));
        Assert.AreEqual(FolderTemplate.Pictures, FolderTemplates.Resolve(Path.Combine(photos, "2024", "Summer"), templates));
        Assert.AreEqual(FolderTemplate.Documents, FolderTemplates.Resolve(docs + Path.DirectorySeparatorChar, templates));
        Assert.AreEqual(FolderTemplate.General, FolderTemplates.Resolve(Path.Combine(docs, "Old"), templates), "not applied to subfolders unless asked");
        Assert.AreEqual(FolderTemplate.General, FolderTemplates.Resolve(Root("Other"), templates));
        Assert.AreEqual(FolderTemplate.General, FolderTemplates.Resolve(photos, new Dictionary<string, FolderTemplateSetting>()));
    }

    [TestMethod]
    public void FolderTemplates_PickExplorersLayouts()
    {
        Assert.AreEqual(FolderLayout.LargeIcons, FolderTemplates.Layout(FolderTemplate.Pictures));
        Assert.AreEqual(FolderLayout.LargeIcons, FolderTemplates.Layout(FolderTemplate.Videos));
        Assert.AreEqual(FolderLayout.Details, FolderTemplates.Layout(FolderTemplate.Documents));
        Assert.AreEqual(FolderLayout.Details, FolderTemplates.Layout(FolderTemplate.Music));
        Assert.IsNull(FolderTemplates.Layout(FolderTemplate.General), "General keeps the user's default view");
    }

    [TestMethod]
    public void FolderTemplates_AreSavedAndBrokenEntriesDropped()
    {
        using var temp = new TempDirectory();
        var file = temp.CreateFile("settings.json", """
            { "filesAndFolders": { "folderTemplates": {
                "/data/photos": { "template": "pictures", "includeSubfolders": true },
                "/data/bad": null
            } } }
            """);
        var loaded = new SettingsStore(file).Load().Settings.FilesAndFolders.FolderTemplates;
        Assert.AreEqual(1, loaded.Count);
        Assert.AreEqual(FolderTemplate.Pictures, loaded["/data/photos"].Template);
        Assert.IsTrue(loaded["/data/photos"].IncludeSubfolders);
    }

    [TestMethod]
    public void CustomizeTab_StoresTheTemplateAtOnce()
    {
        using var temp = new TempDirectory();
        using var settings = new SettingsService(new SettingsStore(temp.Combine("settings.json")), NullLogger<SettingsService>.Instance);
        var store = new SettingsFolderTemplateStore(settings);
        var folder = temp.CreateDirectory("Photos");

        var tab = new FolderTemplateViewModel(folder, store, new Localizer());
        Assert.AreEqual(FolderTemplate.General, tab.Selected.Template);
        Assert.AreEqual(Enum.GetValues<FolderTemplate>().Length, tab.Choices.Count);

        tab.Selected = tab.Choices.Single(c => c.Template == FolderTemplate.Pictures);
        tab.IncludeSubfolders = true;
        Assert.AreEqual(FolderTemplate.Pictures, store.Get(folder)!.Template);
        Assert.IsTrue(store.Get(folder + Path.DirectorySeparatorChar)!.IncludeSubfolders);

        var reopened = new FolderTemplateViewModel(folder, store, new Localizer());
        Assert.AreEqual(FolderTemplate.Pictures, reopened.Selected.Template);
        Assert.IsTrue(reopened.IncludeSubfolders);

        reopened.IncludeSubfolders = false;
        reopened.Selected = reopened.Choices.Single(c => c.Template == FolderTemplate.General);
        Assert.IsNull(store.Get(folder), "General without subfolders leaves nothing behind");
    }

    // ── Drives tree watcher ──────────────────────────────────

    /// <summary>Runs posted work when the test drains it, on the test's thread (like the UI thread would).</summary>
    private sealed class QueuedDispatcher : IUiDispatcher
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<Action> _queue = new();

        public bool CheckAccess() => true;

        public void Post(Action action) => _queue.Enqueue(action);

        public Task InvokeAsync(Action action)
        {
            action();
            return Task.CompletedTask;
        }

        public IDisposable StartTimer(TimeSpan interval, Action tick) => new MemoryStream();

        public int Drain()
        {
            var ran = 0;
            while (_queue.TryDequeue(out var action))
            {
                action();
                ran++;
            }

            return ran;
        }
    }

    private static FolderTree Tree() => new((path, token) => FolderTree.ListSubfoldersAsync(path, new EnumerationFilter(false, false, false), token));

    [TestMethod]
    public async Task Tree_RefreshesOnlyTheChangedFolder()
    {
        using var temp = new TempDirectory();
        temp.CreateDirectory("a");
        var tree = Tree();
        tree.SetRoots([new FolderTreeRoot("root", temp.Path, "Drive")]);
        await tree.ExpandAsync(tree.Roots[0]);
        CollectionAssert.AreEqual(new[] { temp.Path }, tree.ExpandedPaths().ToArray());
        Assert.AreEqual(2, tree.Rows.Count);

        temp.CreateDirectory("b");
        await tree.RefreshFolderAsync(temp.Path);
        CollectionAssert.AreEqual(new[] { "root", "a", "b" }, tree.Rows.Select(r => r.Name).ToArray());

        Directory.Delete(temp.Combine("a"));
        await tree.RefreshFolderAsync(temp.Path + Path.DirectorySeparatorChar);
        CollectionAssert.AreEqual(new[] { "root", "b" }, tree.Rows.Select(r => r.Name).ToArray());

        await tree.RefreshFolderAsync(temp.Combine("not-in-tree"));
        Assert.AreEqual(2, tree.Rows.Count);

        // A collapsed folder learns it may have children; it is listed when expanded.
        temp.CreateDirectory(Path.Combine("b", "inner"));
        var b = tree.Rows[1];
        await tree.RefreshFolderAsync(b.Path);
        Assert.IsTrue(b.ShowsExpander);
        Assert.IsFalse(b.IsExpanded);
    }

    [TestMethod]
    public async Task Watcher_FollowsExpandedFoldersAndPicksUpNewSubfolders()
    {
        using var temp = new TempDirectory();
        var tree = Tree();
        tree.SetRoots([new FolderTreeRoot("root", temp.Path, "Drive")]);
        temp.CreateDirectory("first");
        var dispatcher = new QueuedDispatcher();
        using var watcher = new FolderTreeWatcher(tree, dispatcher);
        Assert.AreEqual(0, watcher.Watched.Count, "nothing is watched before a folder is expanded");

        await tree.ExpandAsync(tree.Roots[0]);
        dispatcher.Drain();
        CollectionAssert.AreEqual(new[] { temp.Path }, watcher.Watched.ToArray());

        temp.CreateDirectory("second");
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!tree.Rows.Any(r => r.Name == "second") && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
            dispatcher.Drain();
            await watcher.LastFlush;
        }

        Assert.IsTrue(tree.Rows.Any(r => r.Name == "second"), "a new subfolder appears without re-expanding");

        tree.Collapse(tree.Roots[0]);
        dispatcher.Drain();
        Assert.AreEqual(0, watcher.Watched.Count, "collapsing releases the watcher");
    }

    [TestMethod]
    public async Task Watcher_SkipsFoldersItMayNotWatch()
    {
        using var temp = new TempDirectory();
        var tree = Tree();
        tree.SetRoots([new FolderTreeRoot("root", temp.Path, "Drive")]);
        temp.CreateDirectory("x");
        var dispatcher = new QueuedDispatcher();
        using var watcher = new FolderTreeWatcher(tree, dispatcher, _ => false);
        await tree.ExpandAsync(tree.Roots[0]);
        dispatcher.Drain();
        Assert.AreEqual(0, watcher.Watched.Count);
    }
}
