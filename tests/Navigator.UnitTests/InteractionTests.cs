using Navigator.Core.Interaction;
using Navigator.Core.IO;
using Navigator.Core.Settings;

namespace Navigator.UnitTests;

[TestClass]
public sealed class LayoutZoomTests
{
    [TestMethod]
    public void WheelUp_GrowsTheIcons_InExplorersOrder()
    {
        var layout = FolderLayout.Content;
        var seen = new List<FolderLayout> { layout };
        for (var i = 0; i < 7; i++)
            seen.Add(layout = LayoutZoom.Step(layout, +1));

        CollectionAssert.AreEqual(new[]
        {
            FolderLayout.Content, FolderLayout.Tiles, FolderLayout.Details, FolderLayout.List, FolderLayout.SmallIcons,
            FolderLayout.MediumIcons, FolderLayout.LargeIcons, FolderLayout.ExtraLargeIcons,
        }, seen);
    }

    [TestMethod]
    public void Steps_StopAtBothEnds()
    {
        Assert.AreEqual(FolderLayout.ExtraLargeIcons, LayoutZoom.Step(FolderLayout.ExtraLargeIcons, +1));
        Assert.AreEqual(FolderLayout.Content, LayoutZoom.Step(FolderLayout.Content, -1));
        Assert.AreEqual(FolderLayout.Content, LayoutZoom.Step(FolderLayout.Tiles, -1));
        Assert.AreEqual(FolderLayout.Content, LayoutZoom.Step(FolderLayout.LargeIcons, -100));
        Assert.AreEqual(FolderLayout.Details, LayoutZoom.Step(FolderLayout.Details, 0));
    }

    [TestMethod]
    public void ColumnLayout_ZoomsFromTheListPosition()
    {
        Assert.AreEqual(FolderLayout.SmallIcons, LayoutZoom.Step(FolderLayout.Columns, +1));
        Assert.AreEqual(FolderLayout.Details, LayoutZoom.Step(FolderLayout.Columns, -1));
        Assert.AreEqual(FolderLayout.Columns, LayoutZoom.Step(FolderLayout.Columns, 0));
    }
}

[TestClass]
public sealed class WheelStepAccumulatorTests
{
    [TestMethod]
    public void MouseNotches_AreOneStepEach()
    {
        var wheel = new WheelStepAccumulator();
        Assert.AreEqual(1, wheel.Add(1));
        Assert.AreEqual(-1, wheel.Add(-1));
        Assert.AreEqual(2, wheel.Add(2));
        Assert.AreEqual(0, wheel.Add(0));
        Assert.AreEqual(0, wheel.Add(double.NaN));
    }

    [TestMethod]
    public void TouchpadFractions_AddUpToWholeSteps()
    {
        var wheel = new WheelStepAccumulator();
        Assert.AreEqual(0, wheel.Add(0.4));
        Assert.AreEqual(0, wheel.Add(0.4));
        Assert.AreEqual(1, wheel.Add(0.4));
        Assert.AreEqual(0, wheel.Add(0.5));
    }

    [TestMethod]
    public void ChangingDirection_OrResetting_StartsOver()
    {
        var wheel = new WheelStepAccumulator();
        Assert.AreEqual(0, wheel.Add(0.9));
        Assert.AreEqual(0, wheel.Add(-0.5));
        Assert.AreEqual(-1, wheel.Add(-0.5));

        Assert.AreEqual(0, wheel.Add(0.9));
        wheel.Reset();
        Assert.AreEqual(0, wheel.Add(0.9));
    }
}

[TestClass]
public sealed class HoverActivationTests
{
    private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(500);

    [TestMethod]
    public void Folder_OpensOnlyAfterTheDelay_AndOnlyOnce()
    {
        var hover = new HoverActivation(Delay);
        Assert.IsTrue(hover.Hover("/a", 1_000));
        Assert.IsFalse(hover.Hover("/a", 1_200), "the same folder does not restart the timer");
        Assert.IsNull(hover.Due(1_400));
        Assert.AreEqual("/a", hover.Due(1_500));
        Assert.IsNull(hover.Due(2_000));
    }

    [TestMethod]
    public void MovingToAnotherFolder_RestartsTheWait()
    {
        var hover = new HoverActivation(Delay);
        hover.Hover("/a", 0);
        Assert.IsTrue(hover.Hover("/b", 400));
        Assert.IsNull(hover.Due(600));
        Assert.AreEqual("/b", hover.Due(900));
    }

    [TestMethod]
    public void LeavingTheFolder_OrResetting_CancelsIt()
    {
        var hover = new HoverActivation(Delay);
        hover.Hover("/a", 0);
        hover.Hover(null, 100);
        Assert.IsNull(hover.Due(10_000));

        hover.Hover("/a", 0);
        hover.Reset();
        Assert.IsNull(hover.Target);
        Assert.IsNull(hover.Due(10_000));

        // After a reset the same folder can open again.
        Assert.IsTrue(hover.Hover("/a", 20_000));
        Assert.AreEqual("/a", hover.Due(20_500));
    }

    [TestMethod]
    public void DefaultDelay_IsUnderASecond()
        => Assert.IsTrue(HoverActivation.DefaultDelay > TimeSpan.Zero && HoverActivation.DefaultDelay < TimeSpan.FromSeconds(1));
}

[TestClass]
public sealed class ShortcutNamingTests
{
    private static readonly string Folder = Path.Combine(Path.GetTempPath(), "navigator-shortcuts");

    private static string Label(string name) => name + " - Shortcut";

    [TestMethod]
    public void EachItem_GetsALabelledShortcut()
    {
        var plan = ShortcutNaming.Plan([Path.Combine("/src", "report.txt"), Path.Combine("/src", "Photos")], Folder, Label, ".lnk", _ => false);

        Assert.AreEqual(2, plan.Count);
        Assert.AreEqual(Path.Combine("/src", "report.txt"), plan[0].Target);
        Assert.AreEqual(Path.Combine(Folder, "report.txt - Shortcut.lnk"), plan[0].ShortcutPath);
        Assert.AreEqual(Path.Combine(Folder, "Photos - Shortcut.lnk"), plan[1].ShortcutPath);
    }

    [TestMethod]
    public void TakenNames_InTheFolderOrInTheBatch_GetACounter()
    {
        var taken = Path.Combine(Folder, "a - Shortcut.lnk");
        var plan = ShortcutNaming.Plan([Path.Combine("/one", "a"), Path.Combine("/two", "a")], Folder, Label, ".lnk",
            p => PathUtil.AreEqual(p, taken));

        Assert.AreEqual(Path.Combine(Folder, "a - Shortcut (2).lnk"), plan[0].ShortcutPath);
        Assert.AreEqual(Path.Combine(Folder, "a - Shortcut (3).lnk"), plan[1].ShortcutPath);
    }

    [TestMethod]
    public void SymbolicLinks_HaveNoExtension_AndKeepDotsInTheName()
    {
        var plan = ShortcutNaming.Plan([Path.Combine("/src", "notes.v2.txt")], Folder, Label, string.Empty, p => p.EndsWith("Shortcut", StringComparison.Ordinal));

        Assert.AreEqual(Path.Combine(Folder, "notes.v2.txt - Shortcut (2)"), plan[0].ShortcutPath);
    }

    [TestMethod]
    public void EmptyTargets_AreSkipped()
        => Assert.AreEqual(1, ShortcutNaming.Plan(["", Path.Combine("/src", "x")], Folder, Label, ".lnk", _ => false).Count);

    [TestMethod]
    public void Roots_AreNamedAfterTheirDrive()
    {
        Assert.AreEqual("root", ShortcutNaming.DisplayName("/"));
        Assert.AreEqual("docs", ShortcutNaming.DisplayName(Path.Combine("/home", "docs") + Path.DirectorySeparatorChar));
        if (OperatingSystem.IsWindows())
            Assert.AreEqual("C", ShortcutNaming.DisplayName(@"C:\"));
    }
}

[TestClass]
public sealed class NavigationSettingsTests
{
    [TestMethod]
    public void Defaults_MatchExplorer()
    {
        var settings = new AppSettings();
        Assert.IsTrue(settings.Sidebar.ShowDrives, "the drives are the folder tree");
        Assert.IsFalse(settings.Sidebar.ExpandTreeToCurrentFolder, "Explorer leaves \"Expand to open folder\" off");
        Assert.IsTrue(settings.FilesAndFolders.OpenFoldersOnDragHover);
    }

    [TestMethod]
    public void NewOptions_SurviveSaveAndLoad()
    {
        using var temp = new Navigator.Tests.TempDirectory();
        var store = new SettingsStore(temp.Combine("settings.json"));
        var settings = new AppSettings();
        settings.Sidebar.ExpandTreeToCurrentFolder = true;
        settings.FilesAndFolders.OpenFoldersOnDragHover = false;
        store.Save(settings);

        var loaded = store.Load().Settings;
        Assert.IsTrue(loaded.Sidebar.ExpandTreeToCurrentFolder);
        Assert.IsFalse(loaded.FilesAndFolders.OpenFoldersOnDragHover);
        StringAssert.Contains(File.ReadAllText(temp.Combine("settings.json")), "\"expandTreeToCurrentFolder\": true");
    }

    [TestMethod]
    public void FilesWithTheRetiredFolderTreeSwitch_StillLoad()
    {
        using var temp = new Navigator.Tests.TempDirectory();
        var path = temp.Combine("settings.json");
        var store = new SettingsStore(path);
        store.Save(new AppSettings());
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"showDrives\": true", "\"showDrives\": false, \"showFolderTree\": true", StringComparison.Ordinal));

        var loaded = store.Load();

        Assert.AreEqual(SettingsLoadStatus.Loaded, loaded.Status);
        Assert.IsFalse(loaded.Settings.Sidebar.ShowDrives);
    }
}
