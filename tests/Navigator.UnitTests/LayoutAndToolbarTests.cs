using Navigator.Core.Navigation;
using Navigator.Core.Settings;
using Navigator.Presentation.Localization;
using Navigator.Presentation.SettingsPages;
using Navigator.Presentation.Shell;

namespace Navigator.UnitTests;

[TestClass]
public sealed class ColumnTrailTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "navigator-trail");

    private static string Under(params string[] names) => Path.Combine([Root, .. names]);

    [TestMethod]
    public void Build_ListsEveryFolderFromTheAnchorToTheParentOfTheCurrentOne()
    {
        var trail = ColumnTrail.Build(Root, Under("a", "b", "c"));

        Assert.AreEqual(3, trail.Count);
        Assert.AreEqual(new TrailColumn(Root, Under("a")), trail[0]);
        Assert.AreEqual(new TrailColumn(Under("a"), Under("a", "b")), trail[1]);
        Assert.AreEqual(new TrailColumn(Under("a", "b"), Under("a", "b", "c")), trail[2]);
    }

    [TestMethod]
    public void Build_IsEmptyAtTheAnchorAndOutsideIt()
    {
        Assert.AreEqual(0, ColumnTrail.Build(Root, Root).Count);
        Assert.AreEqual(0, ColumnTrail.Build(Under("a"), Root).Count);
        Assert.AreEqual(0, ColumnTrail.Build(Under("a"), Under("ab", "c")).Count, "a sibling sharing a name prefix is not inside");
    }

    [TestMethod]
    public void Build_KeepsOnlyTheDeepestColumnsOfALongTrail()
    {
        var deep = Under([.. Enumerable.Range(0, ColumnTrail.MaxColumns + 6).Select(i => "d" + i)]);
        var trail = ColumnTrail.Build(Root, deep);

        Assert.AreEqual(ColumnTrail.MaxColumns, trail.Count);
        Assert.AreEqual(deep, trail[^1].OpenChild);
        Assert.AreEqual(Path.GetDirectoryName(deep), trail[^1].Folder);
    }

    [TestMethod]
    public void NextAnchor_StaysInsideMovesUpAndRestartsElsewhere()
    {
        Assert.AreEqual(Under("a"), ColumnTrail.NextAnchor(Under("a"), Under("a", "b")));
        Assert.AreEqual(Root, ColumnTrail.NextAnchor(Under("a"), Root));
        Assert.AreEqual(Under("x"), ColumnTrail.NextAnchor(Under("a"), Under("x")));
        Assert.AreEqual(Under("x"), ColumnTrail.NextAnchor(null, Under("x")));
    }

    [TestMethod]
    public void Continues_CoversDescendantsAndAncestorsOnly()
    {
        Assert.IsTrue(ColumnTrail.Continues(Under("a"), Under("a", "b")));
        Assert.IsTrue(ColumnTrail.Continues(Under("a"), Root));
        Assert.IsFalse(ColumnTrail.Continues(Under("a"), Under("x")));
        Assert.IsFalse(ColumnTrail.Continues(null, Under("a")));
    }
}

[TestClass]
public sealed class ColumnOrderTests
{
    [TestMethod]
    public void Normalize_PutsNameFirstDropsUnknownAndAppendsMissing()
    {
        var order = ColumnOrder.Normalize(["size", "bogus", "name", "size", "tags", null]);

        CollectionAssert.AreEqual(new[] { "name", "size", "tags", "modified", "type", "created", "accessed", "attributes", "dimensions", "length", "authors" }, order.ToArray());
    }

    [TestMethod]
    public void Normalize_OfNothingIsTheDefaultOrder()
        => CollectionAssert.AreEqual(ColumnOrder.Known.ToArray(), ColumnOrder.Normalize(null).ToArray());

    [TestMethod]
    public void Move_KeepsTheNameColumnFirst()
    {
        var order = ColumnOrder.Known;

        CollectionAssert.AreEqual(new[] { "name", "size", "modified", "type", "created", "tags", "accessed", "attributes", "dimensions", "length", "authors" }, ColumnOrder.Move(order, "size", 0).ToArray());
        CollectionAssert.AreEqual(new[] { "name", "type", "size", "created", "tags", "accessed", "attributes", "dimensions", "length", "authors", "modified" }, ColumnOrder.Move(order, "modified", 99).ToArray());
        Assert.AreSame(order, ColumnOrder.Move(order, "name", 3), "the name column does not move");
        Assert.AreSame(order, ColumnOrder.Move(order, "unknown", 2));
    }

    [TestMethod]
    public void DefaultColumnSettings_FollowTheKnownOrder()
        => CollectionAssert.AreEqual(ColumnOrder.Known.ToArray(), new FilesAndFoldersSettings().Columns.Select(c => c.Id).ToArray());
}

[TestClass]
public sealed class ColumnWidthsTests
{
    [TestMethod]
    public void Resize_AddsTheDragDeltaWithinBounds()
    {
        Assert.AreEqual(150, ColumnWidths.Resize(120, 30));
        Assert.AreEqual(90, ColumnWidths.Resize(120, -30));
        Assert.AreEqual(ColumnWidths.Min, ColumnWidths.Resize(120, -500), "a column never collapses below the minimum");
        Assert.AreEqual(ColumnWidths.Max, ColumnWidths.Resize(1100, 500));
    }

    [TestMethod]
    public void Resize_IgnoresAnUnusableDelta()
    {
        Assert.AreEqual(120, ColumnWidths.Resize(120, double.NaN));
        Assert.AreEqual(120, ColumnWidths.Resize(120, double.PositiveInfinity));
    }

    [TestMethod]
    public void Clamp_FallsBackForBrokenWidths()
    {
        Assert.AreEqual(200, ColumnWidths.Clamp(200, 100));
        Assert.AreEqual(ColumnWidths.Min, ColumnWidths.Clamp(10, 100));
        Assert.AreEqual(ColumnWidths.Max, ColumnWidths.Clamp(9999, 100));
        Assert.AreEqual(100, ColumnWidths.Clamp(double.NaN, 100));
        Assert.AreEqual(100, ColumnWidths.Clamp(double.NegativeInfinity, 100));
        Assert.AreEqual(100, ColumnWidths.Clamp(0, 100), "0 is what an older file without a width gives");
        Assert.AreEqual(100, ColumnWidths.Clamp(-5, 100));
    }

    [TestMethod]
    public void Coerce_ClampsLiveWidthsAndKeepsTheCurrentOneForNonNumbers()
    {
        Assert.AreEqual(ColumnWidths.Min, ColumnWidths.Coerce(-300, 200), "an overshooting drag stops at the minimum");
        Assert.AreEqual(ColumnWidths.Max, ColumnWidths.Coerce(1e6, 200));
        Assert.AreEqual(250, ColumnWidths.Coerce(250, 200));
        Assert.AreEqual(200, ColumnWidths.Coerce(double.NaN, 200));
    }

    [TestMethod]
    public void Default_MatchesTheDefaultColumnSettings()
    {
        foreach (var column in new FilesAndFoldersSettings().Columns)
            Assert.AreEqual(column.Width, ColumnWidths.Default(column.Id), column.Id);
        Assert.AreEqual(ColumnWidths.PluginDefault, ColumnWidths.Default("git.status"));
    }

    [TestMethod]
    public void Sanitize_RepairsStoredColumnWidths()
    {
        var settings = new AppSettings();
        settings.FilesAndFolders.Columns =
        [
            new ColumnSetting { Id = "name", Width = double.NaN },
            new ColumnSetting { Id = "modified", Width = 0 },
            new ColumnSetting { Id = "type", Width = 5000 },
            new ColumnSetting { Id = "size", Width = 12 },
            new ColumnSetting { Id = "tags", Width = 260 },
            null!,
        ];

        SettingsStore.Sanitize(settings);

        CollectionAssert.AreEqual(new[] { "name", "modified", "type", "size", "tags" }, settings.FilesAndFolders.Columns.Select(c => c.Id).ToArray());
        CollectionAssert.AreEqual(new[] { 320d, 170, ColumnWidths.Max, ColumnWidths.Min, 260 }, settings.FilesAndFolders.Columns.Select(c => c.Width).ToArray());
    }
}

[TestClass]
public sealed class ToolbarLayoutTests
{
    [TestMethod]
    public void Resolve_OfNothingIsTheCatalogWithItsDefaults()
    {
        var slots = ToolbarLayout.Resolve([]);

        CollectionAssert.AreEqual(ToolbarLayout.Catalog.Select(i => i.Id).ToArray(), slots.Select(s => s.Item.Id).ToArray());
        Assert.IsFalse(slots.Single(s => s.Item.Id == "alwaysOnTop").IsVisible);
        Assert.IsTrue(slots.Single(s => s.Item.Id == "compactOverlay").IsVisible);
    }

    [TestMethod]
    public void Resolve_KeepsTheStoredOrderAndPlacesNewButtonsAfterTheirDefaultNeighbour()
    {
        // A file written before "compactOverlay" and "alwaysOnTop" existed, with the view buttons rearranged.
        var stored = new List<ToolbarItemSetting>
        {
            new() { Id = "settings" },
            new() { Id = "copy", IsVisible = false },
            new() { Id = "unknown" },
            new() { Id = "previewPane" },
            new() { Id = "copy" },
        };

        var slots = ToolbarLayout.Resolve(stored);
        var view = slots.Where(s => s.Item.Group == ToolbarGroup.View).Select(s => s.Item.Id).ToList();
        var commands = slots.Where(s => s.Item.Group == ToolbarGroup.Commands).ToList();

        Assert.AreEqual(ToolbarLayout.Catalog.Count, slots.Count, "every button exactly once");
        Assert.IsFalse(commands.Single(s => s.Item.Id == "copy").IsVisible, "the first entry for an id wins");
        Assert.AreEqual(commands.FindIndex(s => s.Item.Id == "copy") + 1, commands.FindIndex(s => s.Item.Id == "paste"));
        Assert.IsTrue(view.IndexOf("settings") < view.IndexOf("previewPane"), "stored order wins");
        Assert.AreEqual(view.IndexOf("previewPane") + 1, view.IndexOf("compactOverlay"), "a new button follows its default predecessor");
    }

    [TestMethod]
    public void ToSettings_RoundTrips()
    {
        var slots = ToolbarLayout.Resolve([new() { Id = "more", IsVisible = false }]);
        var again = ToolbarLayout.Resolve(ToolbarLayout.ToSettings(slots));

        CollectionAssert.AreEqual(slots.ToArray(), again.ToArray());
    }

    [TestMethod]
    public void EveryToolbarEntryHasAName()
    {
        var localizer = new Localizer();
        foreach (var item in ToolbarLayout.Catalog)
            Assert.IsTrue(localizer.HasKey(item.NameKey), item.NameKey);
    }

    [TestMethod]
    public void Sanitize_DropsEmptyToolbarEntries()
    {
        var settings = new AppSettings();
        settings.Appearance.ToolbarItems = [new() { Id = " " }, new() { Id = "copy" }];
        SettingsStore.Sanitize(settings);

        Assert.AreEqual(1, settings.Appearance.ToolbarItems.Count);
        Assert.AreEqual("copy", settings.Appearance.ToolbarItems[0].Id);
    }
}

[TestClass]
public sealed class SettingsSearchTests
{
    private static readonly Localizer Text = new();

    [TestMethod]
    public void EverySearchableSettingHasItsStrings()
    {
        foreach (var entry in SettingsSearch.Entries)
        {
            Assert.IsTrue(Text.HasKey(entry.TitleKey), entry.TitleKey);
            if (entry.DescriptionKey is { } description)
                Assert.IsTrue(Text.HasKey(description), description);
            if (entry.PageTitleKey is { } section)
                Assert.IsTrue(Text.HasKey(section), section);
            Assert.AreNotEqual(entry.PageId, SettingsSearch.PageTitle(entry.PageId, Text), entry.PageId);
        }
    }

    [TestMethod]
    public void Find_MatchesWordsOfTheNameFirst()
    {
        var results = SettingsSearch.Find("hidden", Text, 5);

        Assert.IsTrue(results.Count > 0);
        Assert.AreEqual("Settings.ShowHiddenItems", results[0].TitleKey);
        Assert.AreEqual("files", results[0].PageId);
    }

    [TestMethod]
    public void Find_RequiresEveryWord()
    {
        Assert.IsTrue(SettingsSearch.Find("toolbar", Text, 10).Any(r => r.TitleKey == "Settings.Toolbar"));
        Assert.AreEqual(0, SettingsSearch.Find("toolbar zzzz", Text, 10).Count);
    }

    [TestMethod]
    public void Find_IgnoresTooShortQueriesAndHonoursTheLimit()
    {
        Assert.AreEqual(0, SettingsSearch.Find("a", Text, 5).Count);
        Assert.AreEqual(0, SettingsSearch.Find("   ", Text, 5).Count);
        Assert.IsTrue(SettingsSearch.Find("show", Text, 2).Count <= 2);
    }
}

[TestClass]
public sealed class CaptionButtonTests
{
    private const string FullScreenButtonSelector = "WindowDrawnDecorations /template/ Button#PART_FullScreenButton";

    [TestMethod]
    public void AppTheme_CollapsesFullScreenCaptionButton()
    {
        var style = FullScreenButtonStyle();

        StringAssert.Contains(style, "<Setter Property=\"Width\" Value=\"0\" />");
        StringAssert.Contains(style, "<Setter Property=\"MinWidth\" Value=\"0\" />");
        StringAssert.Contains(style, "<Setter Property=\"Opacity\" Value=\"0\" />");
        StringAssert.Contains(style, "<Setter Property=\"IsHitTestVisible\" Value=\"False\" />");
    }

    [TestMethod]
    public void AppTheme_DoesNotHideFullScreenCaptionButtonWithIsVisible()
    {
        // A style-set IsVisible=False keeps the button's width in the caption panel: an empty gap right of Close.
        Assert.IsFalse(FullScreenButtonStyle().Contains("Property=\"IsVisible\"", StringComparison.Ordinal));
    }

    [TestMethod]
    public void MainWindow_DoesNotStyleCaptionButtons()
        => Assert.IsFalse(ReadAppFile("Views", "MainWindow.axaml").Contains(FullScreenButtonSelector, StringComparison.Ordinal));

    private static string FullScreenButtonStyle()
    {
        var xaml = ReadAppFile("Theme", "Controls.axaml");
        var start = xaml.IndexOf(FullScreenButtonSelector, StringComparison.Ordinal);
        Assert.IsTrue(start >= 0, "the full-screen caption button style is missing");
        return xaml[start..xaml.IndexOf("</Style>", start, StringComparison.Ordinal)];
    }

    private static string ReadAppFile(params string[] path)
        => File.ReadAllText(Path.Combine([RepositoryRoot(), "src", "Navigator.App", .. path]));

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Navigator.slnx")))
                return directory.FullName;
        }

        throw new InvalidOperationException("Repository root not found.");
    }
}
