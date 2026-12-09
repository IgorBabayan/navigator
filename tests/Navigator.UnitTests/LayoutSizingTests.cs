using Navigator.Core.Interaction;
using Navigator.Core.Settings;
using Navigator.Tests;

namespace Navigator.UnitTests;

/// <summary>The layout flyout: kinds of layout and the size behind each slider position.</summary>
[TestClass]
public sealed class LayoutSizingTests
{
    [TestMethod]
    public void EveryLayout_BelongsToAFamilyWhoseButtonReturnsToIt()
    {
        var sizes = new LayoutSizeSettings();
        foreach (var layout in Enum.GetValues<FolderLayout>())
        {
            var family = LayoutSizing.FamilyOf(layout);
            CollectionAssert.Contains(LayoutSizing.Families.ToArray(), family);
            Assert.AreEqual(family, LayoutSizing.FamilyOf(LayoutSizing.LayoutFor(family, sizes)), layout.ToString());
        }

        Assert.AreEqual(FolderLayout.Tiles, LayoutSizing.LayoutFor(LayoutFamily.Cards, sizes));
        Assert.AreEqual(LayoutFamily.Grid, LayoutSizing.FamilyOf(FolderLayout.ExtraLargeIcons));
        Assert.AreEqual(6, LayoutSizing.Families.Count);
    }

    [TestMethod]
    public void GridSlider_StepsThroughTheFourIconLayouts()
    {
        FolderLayout[] expected = [FolderLayout.SmallIcons, FolderLayout.MediumIcons, FolderLayout.LargeIcons, FolderLayout.ExtraLargeIcons];
        Assert.AreEqual(expected.Length, LayoutSizing.LevelCount(LayoutFamily.Grid));
        for (var level = 0; level < expected.Length; level++)
        {
            Assert.AreEqual(expected[level], LayoutSizing.GridLayout(level));
            Assert.AreEqual(level, LayoutSizing.GridLevel(expected[level]));
            Assert.AreEqual(level, LayoutSizing.LevelOf(expected[level], new LayoutSizeSettings()), "the layout itself is the grid's size");
        }

        Assert.AreEqual(FolderLayout.ExtraLargeIcons, LayoutSizing.GridLayout(99));
        Assert.AreEqual(FolderLayout.SmallIcons, LayoutSizing.GridLayout(-3));
        Assert.AreEqual(FolderLayout.LargeIcons, LayoutSizing.LayoutFor(LayoutFamily.Grid, new LayoutSizeSettings { Grid = 2 }), "the Grid button reopens the last icon size");
    }

    [TestMethod]
    public void DefaultPositions_KeepTodaysLook()
    {
        var sizes = new LayoutSizeSettings();
        foreach (var density in Enum.GetValues<InterfaceDensity>())
            Assert.AreEqual(LayoutSizing.DensityRowHeight(density), LayoutSizing.RowHeight(density, sizes.Details), density.ToString());
        Assert.AreEqual(18, LayoutSizing.RowIconSize(sizes.List));
        Assert.AreEqual(260, LayoutSizing.CardWidth(sizes.Cards));
        Assert.AreEqual(48, LayoutSizing.CardIconSize(sizes.Cards));
        Assert.AreEqual(56, LayoutSizing.ContentRowHeight(sizes.Content));
        Assert.AreEqual(40, LayoutSizing.ContentPanelSize(sizes.Content));
        Assert.AreEqual(32, LayoutSizing.ContentIconSize(sizes.Content));
        Assert.AreEqual(FolderLayout.MediumIcons, LayoutSizing.LayoutFor(LayoutFamily.Grid, sizes));
    }

    [TestMethod]
    public void LargerPositions_NeverShrinkAnything()
    {
        foreach (var density in Enum.GetValues<InterfaceDensity>())
        {
            for (var level = 1; level < LayoutSizing.LevelCount(LayoutFamily.Details); level++)
            {
                Assert.IsTrue(LayoutSizing.RowHeight(density, level) > LayoutSizing.RowHeight(density, level - 1), $"{density} {level}");
                Assert.IsTrue(LayoutSizing.RowIconSize(level) >= LayoutSizing.RowIconSize(level - 1));
                Assert.IsTrue(LayoutSizing.RowHeight(density, level) >= LayoutSizing.RowIconSize(level) + 4, "the icon fits its row");
            }
        }

        for (var level = 1; level < LayoutSizing.LevelCount(LayoutFamily.Cards); level++)
        {
            Assert.IsTrue(LayoutSizing.CardWidth(level) > LayoutSizing.CardWidth(level - 1));
            Assert.IsTrue(LayoutSizing.CardIconSize(level) > LayoutSizing.CardIconSize(level - 1));
        }

        for (var level = 1; level < LayoutSizing.LevelCount(LayoutFamily.Content); level++)
        {
            Assert.IsTrue(LayoutSizing.ContentRowHeight(level) > LayoutSizing.ContentRowHeight(level - 1));
            Assert.IsTrue(LayoutSizing.ContentPanelSize(level) >= LayoutSizing.ContentIconSize(level));
        }
    }

    [TestMethod]
    public void EachFamily_KeepsItsOwnClampedSize()
    {
        var sizes = new LayoutSizeSettings();
        LayoutSizing.Set(sizes, LayoutFamily.Details, 4);
        LayoutSizing.Set(sizes, LayoutFamily.Content, 9);
        LayoutSizing.Set(sizes, LayoutFamily.Cards, -1);

        Assert.AreEqual(4, LayoutSizing.Get(sizes, LayoutFamily.Details));
        Assert.AreEqual(2, LayoutSizing.Get(sizes, LayoutFamily.Content), "content has three sizes");
        Assert.AreEqual(0, LayoutSizing.Get(sizes, LayoutFamily.Cards));
        Assert.AreEqual(2, LayoutSizing.Get(sizes, LayoutFamily.List), "other kinds are untouched");
        Assert.AreEqual(4, LayoutSizing.LevelOf(FolderLayout.Details, sizes));
        Assert.AreEqual(2, LayoutSizing.LevelOf(FolderLayout.Columns, sizes));
    }

    [TestMethod]
    public void Sanitize_RepairsMissingAndHandEditedSizes()
    {
        var repaired = LayoutSizing.Sanitize(new LayoutSizeSettings { Details = 40, Grid = -2, Content = 7 });
        Assert.AreEqual(4, repaired.Details);
        Assert.AreEqual(0, repaired.Grid);
        Assert.AreEqual(2, repaired.Content);
        Assert.AreEqual(2, LayoutSizing.Sanitize(null).Details);
    }

    [TestMethod]
    public void Sizes_AreSavedAndClampedOnLoad()
    {
        using var temp = new TempDirectory();
        var store = new SettingsStore(temp.Combine("settings.json"));
        var settings = new AppSettings();
        settings.FilesAndFolders.LayoutSizes.Cards = 4;
        settings.FilesAndFolders.LayoutSizes.Grid = 3;
        store.Save(settings);

        var loaded = store.Load().Settings.FilesAndFolders.LayoutSizes;
        Assert.AreEqual(4, loaded.Cards);
        Assert.AreEqual(3, loaded.Grid);
        Assert.AreEqual(2, loaded.Details);

        var edited = temp.CreateFile("edited.json", """{ "schemaVersion": 1, "filesAndFolders": { "layoutSizes": { "details": 12, "content": -4 } } }""");
        var clamped = new SettingsStore(edited).Load().Settings.FilesAndFolders.LayoutSizes;
        Assert.AreEqual(4, clamped.Details);
        Assert.AreEqual(0, clamped.Content);

        var missing = temp.CreateFile("missing.json", """{ "schemaVersion": 1, "filesAndFolders": { "layoutSizes": null } }""");
        Assert.AreEqual(1, new SettingsStore(missing).Load().Settings.FilesAndFolders.LayoutSizes.Grid);
    }
}
