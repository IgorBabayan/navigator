using System.Windows.Input;
using Navigator.Core.Platform;
using Navigator.Core.Settings;
using Navigator.Presentation.Commands;
using Navigator.Presentation.Localization;
using Navigator.Presentation.Menus;
using Navigator.Presentation.Panes;
using Navigator.Presentation.SettingsPages;
using Navigator.Tests;

namespace Navigator.UnitTests;

[TestClass]
public sealed class RightDropTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "navigator-right-drop");
    private static readonly string Source = Path.Combine(Root, "source");
    private static readonly string Target = Path.Combine(Root, "target");

    [TestMethod]
    public void LocalItems_OfferEveryChoice_WithTheLeftDropActionAsDefault()
    {
        string[] items = [Path.Combine(Source, "a.txt")];

        var sameVolume = DropPlanner.PlanRightDrop(items, Target, new FakeVolumeLocator(sameVolume: true));
        Assert.IsTrue(sameVolume is { CanCopy: true, CanMove: true, CanLink: true, HasAny: true });
        Assert.AreEqual(DropAction.Move, sameVolume.Default);

        var otherVolume = DropPlanner.PlanRightDrop(items, Target, new FakeVolumeLocator(sameVolume: false));
        Assert.AreEqual(DropAction.Copy, otherVolume.Default);
        Assert.IsTrue(otherVolume.CanMove);
    }

    [TestMethod]
    public void DropOnTheItemsOwnFolder_OffersCopyAndShortcutsButNotMove()
    {
        string[] items = [Path.Combine(Source, "a.txt")];

        var choices = DropPlanner.PlanRightDrop(items, Source, new FakeVolumeLocator(true));

        Assert.IsTrue(choices.CanCopy);
        Assert.IsFalse(choices.CanMove);
        Assert.IsTrue(choices.CanLink);
        Assert.AreEqual(DropAction.Copy, choices.Default);
    }

    [TestMethod]
    public void FolderIntoItself_CanOnlyGetAShortcut()
    {
        var folder = Path.Combine(Source, "folder");

        var choices = DropPlanner.PlanRightDrop([folder], Path.Combine(folder, "child"), new FakeVolumeLocator(true));

        Assert.IsFalse(choices.CanCopy);
        Assert.IsFalse(choices.CanMove);
        Assert.IsTrue(choices.CanLink);
        Assert.AreEqual(DropAction.None, choices.Default);
    }

    [TestMethod]
    public void Servers_OnlyCopy_AndNeverGetShortcuts()
    {
        const string server = "sftp://host/home/user";

        var upload = DropPlanner.PlanRightDrop([Path.Combine(Source, "a.txt")], server, new FakeVolumeLocator(true));
        Assert.IsTrue(upload is { CanCopy: true, CanMove: false, CanLink: false });

        var download = DropPlanner.PlanRightDrop([server + "/a.txt"], Target, new FakeVolumeLocator(true));
        Assert.IsFalse(download.HasAny);
    }

    [TestMethod]
    public void NothingDragged_OffersNothing()
    {
        Assert.IsFalse(DropPlanner.PlanRightDrop([], Target, new FakeVolumeLocator(true)).HasAny);
        Assert.IsFalse(DropPlanner.PlanRightDrop([Path.Combine(Source, "a")], null, new FakeVolumeLocator(true)).HasAny);
    }
}

[TestClass]
public sealed class ExplorerNavigationCommandTests
{
    private static readonly Localizer Text = new();

    private sealed class Probe(bool runnable = true) : ICommand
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

    private static PaneMenuInput Input(ICommand? pasteShortcut, MenuScope scope = MenuScope.Folder)
    {
        var any = new Probe();
        return new PaneMenuInput
        {
            Text = Text,
            Commands = new PaneMenuCommands
            {
                Open = any, OpenInNewTab = any, OpenInNewWindow = any, OpenInOtherPane = any, OpenFileLocation = any,
                RunAsAdministrator = any, RunAsOtherUser = any, Cut = any, Copy = any, Paste = any, PasteIntoFolder = any,
                CopyPath = any, CreateFolderWithSelection = any, CreateShortcut = any, Rename = any, Delete = any,
                DeletePermanently = any, Properties = any, Restore = any, Download = any, Upload = any, TogglePin = any,
                Compress = any, CompressEach = any, ExtractFiles = any, ExtractSmart = any, ExtractHere = any,
                ExtractToFolder = any, OpenInCodeEditor = any, OpenTerminal = any, ToggleTag = any, RemoveTag = any, Duplicate = any,
                RevealInSystem = any, SetLayout = any, SortBy = any, ToggleSortDirection = any, SetGroupBy = any,
                Refresh = any, NewFolder = any, NewFile = any, EmptyTrash = any, SelectAll = any,
                PasteShortcut = pasteShortcut,
            },
            Settings = new GeneralSettings(),
            Scope = scope,
            ShiftHeld = false,
            CanCreate = scope == MenuScope.Folder,
            Selection = SelectionTraits.Collect([], _ => false, _ => ElevationOptions.None),
            OpenWithEntries = _ => Task.FromResult<IReadOnlyList<MenuEntry>>([]),
            SendToEntries = _ => Task.FromResult<IReadOnlyList<MenuEntry>>([]),
        };
    }

    private static List<string> Rows(IEnumerable<MenuEntry> entries) => [.. entries.Where(e => !e.IsSeparator && !e.InStrip).Select(e => e.Label)];

    [TestMethod]
    public void PasteShortcut_IsAPaletteCommandWithoutADefaultKey()
    {
        var command = CommandRegistry.Find("item.pasteShortcut");
        Assert.IsNotNull(command);
        Assert.AreEqual("Command.PasteShortcut", command.NameKey);
        Assert.AreEqual(0, command.DefaultGestures.Count);
        Assert.IsFalse(command.IsGlobal);
        Assert.IsTrue(Text.HasKey(command.NameKey));
    }

    [TestMethod]
    public void FolderBackgroundMenu_OffersPasteShortcut_WhenItCanRun()
    {
        var label = Text["Command.PasteShortcut"];

        var menu = PaneMenuComposer.ForBackground(Input(new Probe()));
        CollectionAssert.Contains(Rows(menu), label);
        Assert.AreEqual("item.pasteShortcut", menu.Single(e => e.Label == label).GestureId);

        CollectionAssert.DoesNotContain(Rows(PaneMenuComposer.ForBackground(Input(new Probe(runnable: false)))), label);
        CollectionAssert.DoesNotContain(Rows(PaneMenuComposer.ForBackground(Input(null))), label);
        CollectionAssert.DoesNotContain(Rows(PaneMenuComposer.ForBackground(Input(new Probe(), MenuScope.Trash))), label);
    }

    [TestMethod]
    public void DropMenuAndTreeTexts_AreTranslated()
    {
        var ukrainian = new Localizer();
        ukrainian.SetLanguage("uk");
        foreach (var key in new[]
        {
            "Command.CopyHere", "Command.MoveHere", "Command.CreateShortcutsHere", "Command.PasteShortcut",
            "Sidebar.MoreFolders", "Settings.ExpandTreeToCurrentFolder", "Settings.OpenFoldersOnDragHover",
        })
        {
            Assert.IsTrue(Text.HasKey(key), key);
            Assert.AreNotEqual(Text[key], ukrainian[key], key);
        }

        Assert.AreEqual("12 more…", Text.Format("Sidebar.MoreFolders", 12));
    }

    [TestMethod]
    public void NewOptions_CanBeFoundInSettings()
    {
        Assert.IsTrue(SettingsSearch.Find("dragging", Text, 10).Any(r => r.TitleKey == "Settings.OpenFoldersOnDragHover" && r.PageId == "files"));
        Assert.IsTrue(SettingsSearch.Find("open folder", Text, 20).Any(r => r.TitleKey == "Settings.ExpandTreeToCurrentFolder" && r.PageId == "sidebar"));
    }

    [TestMethod]
    public void DrivesSection_ListsTreeRows_OtherSectionsTheirEntries()
    {
        var tree = new Core.Navigation.FolderTree((_, _) => Task.FromResult<IReadOnlyList<string>>([]));
        tree.SetRoots([new Core.Navigation.FolderTreeRoot("Local Disk (C:)", Path.GetPathRoot(Path.GetTempPath())!, "Drive")]);
        var drives = new Presentation.Shell.SidebarSectionViewModel("drives", "Drives", "Drive") { TreeRows = tree.Rows };
        var pinned = new Presentation.Shell.SidebarSectionViewModel("pinned", "Pinned", "Pin");

        Assert.AreSame(tree.Rows, drives.Rows);
        Assert.AreSame(pinned.Items, pinned.Rows);
    }
}
