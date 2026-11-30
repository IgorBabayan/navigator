using System.Reflection;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using Navigator.Core.IO;
using Navigator.Core.Search;
using Navigator.Core.Settings;
using Navigator.Plugin.WindowsSearch;
using Navigator.Plugins;
using Navigator.Presentation.Commands;
using Navigator.Presentation.Items;
using Navigator.Presentation.Localization;
using Navigator.Presentation.Menus;
using Navigator.Presentation.Panes;

namespace Navigator.UnitTests;

[TestClass]
public sealed class ExplorerSearchTests
{
    private static readonly Localizer Text = new();

    private sealed class Probe : ICommand
    {
        public event EventHandler? CanExecuteChanged
        {
            add { }
            remove { }
        }

        public bool CanExecute(object? parameter) => true;

        public void Execute(object? parameter)
        {
        }
    }

    private static readonly SearchFilterCommands Commands = new(new Probe(), new Probe(), new Probe());

    [TestMethod]
    public void EverySearchKind_HasExtensions()
    {
        foreach (var kind in SearchSyntax.Categories)
            Assert.IsTrue(ItemCategories.ExtensionsForSearchKind(kind) is { Count: > 0 }, kind);
        CollectionAssert.Contains(ItemCategories.ExtensionsForSearchKind("picture")!.ToArray(), ".jpg");
        CollectionAssert.Contains(ItemCategories.ExtensionsForSearchKind("document")!.ToArray(), ".pdf");
        Assert.IsNull(ItemCategories.ExtensionsForSearchKind("spaceship"));
    }

    [TestMethod]
    public void PaneQuery_UsesTheSyntax_AndNameOrContents()
    {
        var settings = new AppSettings();
        settings.Search.SearchFileContents = true;
        settings.Search.MaxResults = 777;

        var query = PaneViewModel.BuildSearchQuery("/data", "invoice kind:document size:>1MB", settings, DateTime.Now);

        Assert.AreEqual("/data", query.Root);
        Assert.AreEqual("invoice", query.Text);
        Assert.AreEqual("invoice", query.ContentText);
        Assert.IsTrue(query.MatchNameOrContent);
        Assert.AreEqual(SearchItemKind.Files, query.Kind);
        Assert.IsTrue(query.Extensions.Contains(".docx"));
        Assert.AreEqual(1024L * 1024 + 1, query.MinSize);
        Assert.AreEqual(777, query.MaxResults);

        settings.Search.SearchFileContents = false;
        Assert.IsNull(PaneViewModel.BuildSearchQuery("/data", "invoice", settings, DateTime.Now).ContentText);
    }

    [TestMethod]
    public void ProviderResults_AreFiltered_WithoutCopyingWhenAllPass()
    {
        var query = new SearchQuery { Root = "/data", Extensions = new HashSet<string>([".txt"], StringComparer.OrdinalIgnoreCase) };
        IReadOnlyList<FileEntry> all = [Entry("a.txt"), Entry("b.txt")];
        IReadOnlyList<FileEntry> mixed = [Entry("a.txt"), Entry("b.jpg"), Entry("c.txt")];

        Assert.AreSame(all, PaneViewModel.KeepMatching(all, query));
        CollectionAssert.AreEqual(new[] { "a.txt", "c.txt" }, PaneViewModel.KeepMatching(mixed, query).Select(e => e.Name).ToArray());
    }

    [TestMethod]
    public void PluginRequest_CarriesTheFilters()
    {
        var query = new SearchQuery
        {
            Root = "C:\\Data", Text = "a b", ContentText = "a b", MatchNameOrContent = true, Kind = SearchItemKind.Files,
            Extensions = new HashSet<string>([".pdf"]), MinSize = 1, MaxSize = 2, ModifiedAfterUtc = DateTime.UnixEpoch, ModifiedBeforeUtc = DateTime.UnixEpoch.AddDays(1),
        };

        var request = PluginSearchRequest.From(query);

        Assert.AreEqual("a b", request.Text);
        Assert.IsTrue(request.MatchNameOrContent);
        Assert.AreEqual(SearchItemKind.Files, request.Kind);
        Assert.AreSame(query.Extensions, request.Extensions);
        Assert.AreEqual(1L, request.MinSize);
        Assert.AreEqual(2L, request.MaxSize);
        Assert.AreEqual(DateTime.UnixEpoch, request.ModifiedAfterUtc);
        Assert.AreEqual(DateTime.UnixEpoch.AddDays(1), request.ModifiedBeforeUtc);
    }

    [TestMethod]
    public void WindowsSearchSql_EachWordAndNameOrContents()
    {
        var request = new PluginSearchRequest(@"C:\Docs", "annual \"q1 report\"", "annual \"q1 report\"", Recursive: true, IncludeHidden: false, MaxResults: 10)
        {
            MatchNameOrContent = true,
        };

        var sql = SearchSql.Build(request, 10);

        StringAssert.Contains(sql, "AND ((System.FileName LIKE '%annual%' AND System.FileName LIKE '%q1 report%') OR CONTAINS(*, '\"annual*\" AND \"q1 report*\"'))");
    }

    [TestMethod]
    public void WindowsSearchSql_PushesFiltersIntoTheQuery()
    {
        var request = new PluginSearchRequest(@"C:\Docs", "x", null, Recursive: true, IncludeHidden: false, MaxResults: 10)
        {
            Extensions = new HashSet<string>([".png", ".jpg"], StringComparer.OrdinalIgnoreCase),
            MinSize = 1024,
            MaxSize = 4096,
            ModifiedAfterUtc = new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            ModifiedBeforeUtc = new DateTime(2025, 2, 1, 0, 0, 0, DateTimeKind.Utc),
        };

        var sql = SearchSql.Build(request, 10);

        StringAssert.Contains(sql, "AND (System.FileExtension = '.jpg' OR System.FileExtension = '.png')");
        StringAssert.Contains(sql, "AND System.Size >= 1024 AND System.Size <= 4096");
        StringAssert.Contains(sql, "AND System.DateModified >= '2025-01-02 03:04:05' AND System.DateModified <= '2025-02-01 00:00:00'");
        Assert.IsNull(SearchSql.ContentCondition("\"\""));
        Assert.IsNull(SearchSql.NameCondition("  "));
    }

    [TestMethod]
    public void FilterMenu_OffersKindDateAndSize_WithTheCurrentChoiceChecked()
    {
        var menu = SearchFilterMenu.Build(Text, "report kind:folder", Commands, canSave: true);

        CollectionAssert.AreEqual(
            new[] { Text["SearchFilter.Kind"], Text["SearchFilter.Modified"], Text["SearchFilter.Size"], Text["SearchFilter.Clear"], Text["Command.SaveSearch"] },
            menu.Where(e => !e.IsSeparator).Select(e => e.Label).ToArray());

        var kind = menu[0].Children!;
        Assert.AreEqual("kind:", kind[0].Parameter, "\"Any\" removes the filter");
        Assert.IsFalse(kind[0].IsChecked);
        Assert.IsTrue(kind.Single(e => Equals(e.Parameter, "kind:folder")).IsChecked);
        Assert.AreEqual(SearchSyntax.Categories.Count + 3, kind.Count);
        Assert.IsTrue(menu[1].Children![0].IsChecked, "no date filter: \"Any\"");
        Assert.AreEqual(SearchSyntax.SizeBuckets.Count + 1, menu[2].Children!.Count);
        Assert.IsTrue(menu.Single(e => e.Label == Text["SearchFilter.Clear"]).IsEnabled);
        Assert.IsTrue(menu.Single(e => e.Label == Text["Command.SaveSearch"]).IsEnabled);
    }

    [TestMethod]
    public void FilterMenu_WithoutFiltersOrResults_DisablesClearAndSave()
    {
        var menu = SearchFilterMenu.Build(Text, "report", Commands, canSave: false);

        Assert.IsFalse(menu.Single(e => e.Label == Text["SearchFilter.Clear"]).IsEnabled);
        Assert.IsFalse(menu.Single(e => e.Label == Text["Command.SaveSearch"]).IsEnabled);
        foreach (var group in menu.Where(e => e.Children is not null))
        {
            foreach (var choice in group.Children!)
                Assert.IsTrue(Text.HasKey(choice.Label) || choice.Label.Length > 0, choice.Label);
        }
    }

    [TestMethod]
    public void EveryFilterChoice_IsTranslated()
    {
        var ukrainian = new Localizer();
        ukrainian.SetLanguage("uk");
        var keys = new List<string> { "SearchFilter.Title", "SearchFilter.Kind", "SearchFilter.Modified", "SearchFilter.Size", "SearchFilter.Any", "SearchFilter.Clear" };
        keys.AddRange(new[] { "folder", "file" }.Concat(SearchSyntax.Categories).Select(k => "SearchFilter.kind." + k));
        keys.AddRange(SearchSyntax.DateWords.Select(k => "SearchFilter.modified." + k));
        keys.AddRange(SearchSyntax.SizeBuckets.Select(k => "SearchFilter.size." + k));
        foreach (var key in keys)
        {
            Assert.IsTrue(Text.HasKey(key), key);
            Assert.AreNotEqual(Text[key], ukrainian[key], key);
        }
    }

    [TestMethod]
    public void SavingASearch_AddsIt_AndSavingAgainRenamesIt()
    {
        var search = new SearchSettings();

        PaneViewModel.SaveSearch(search, "Big videos", "/media", "kind:video size:>1GB");
        PaneViewModel.SaveSearch(search, "Huge videos", "/media/", "kind:video size:>1GB");
        PaneViewModel.SaveSearch(search, "Photos", "/media", "kind:picture");

        Assert.AreEqual(2, search.Saved.Count);
        Assert.AreEqual("Huge videos", search.Saved[0].Name);
        Assert.AreEqual("Photos", search.Saved[1].Name);

        for (var i = 0; i < SearchSettings.MaxSaved; i++)
            PaneViewModel.SaveSearch(search, "s" + i, "/x", "q" + i);
        Assert.AreEqual(SearchSettings.MaxSaved, search.Saved.Count);
        Assert.AreEqual("s" + (SearchSettings.MaxSaved - 1), search.Saved[^1].Name, "the oldest go first");
    }

    [TestMethod]
    public void SaveSearchAndContentLayout_AreCommands()
    {
        Assert.AreEqual("Command.SaveSearch", CommandRegistry.Find("nav.saveSearch")?.NameKey);
        Assert.AreEqual("Primary+Shift+7", CommandRegistry.Find("view.content")?.DefaultGestures.Single());
        Assert.IsTrue(Text.HasKey("Layout.Content"));
        Assert.IsTrue(Text.HasKey("Sort.DateAccessed"));
        Assert.IsTrue(Text.HasKey("Sidebar.SavedSearches"));
    }

    [TestMethod]
    public void SaveSearchCommandField_HasTheConcreteCommandType()
    {
        // The field is refreshed on every navigation; an interface type fails the CA1859 analyzer in Release builds.
        var field = typeof(PaneViewModel).GetField("_saveSearchCommand", BindingFlags.Instance | BindingFlags.NonPublic);

        Assert.IsNotNull(field);
        Assert.AreEqual(typeof(AsyncRelayCommand), field.FieldType);
        Assert.IsTrue(typeof(IAsyncRelayCommand).IsAssignableFrom(field.FieldType), "the public command keeps its interface");
    }

    [TestMethod]
    public void ExtraColumns_AreFormattedPerRow()
    {
        var context = new ItemDisplayContext(Text, showExtensions: true);
        var entry = new FileEntry("a.txt", "/data/a.txt", false, 1, DateTime.UtcNow, DateTime.UtcNow, FileAttributes.ReadOnly | FileAttributes.Archive)
        {
            LastAccessTimeUtc = new DateTime(2025, 3, 1, 12, 0, 0, DateTimeKind.Utc),
        };
        var item = new FileItemViewModel(entry, context);

        Assert.AreEqual("RA", item.AttributesText);
        Assert.IsTrue(item.AccessedText.Length > 0);
        Assert.AreEqual(string.Empty, item.DimensionsText, "nothing read yet");
        Assert.AreEqual(item.TypeText, item.ContentDetailText);

        var never = new FileItemViewModel(new FileEntry("b", "/data/b", false, 1, DateTime.UtcNow, DateTime.UtcNow, FileAttributes.Normal), context);
        Assert.AreEqual(string.Empty, never.AccessedText, "an unknown access time stays blank");
    }

    private static FileEntry Entry(string name) => new(name, "/data/" + name, false, 1, DateTime.UtcNow, DateTime.UtcNow, FileAttributes.Normal);
}
