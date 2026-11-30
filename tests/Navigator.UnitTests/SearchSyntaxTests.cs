using Navigator.Core.IO;
using Navigator.Core.Search;
using Navigator.Core.Settings;
using Navigator.Core.Sorting;

namespace Navigator.UnitTests;

[TestClass]
public sealed class SearchSyntaxTests
{
    /// <summary>Monday 30 November 2026, 14:30 local time.</summary>
    private static readonly DateTime Now = new(2026, 11, 30, 14, 30, 0, DateTimeKind.Local);

    private static IReadOnlyCollection<string>? Categories(string kind) => kind switch
    {
        "picture" => [".jpg", ".png"],
        "document" => [".docx", ".pdf"],
        _ => null,
    };

    private static ParsedSearch Parse(string text) => SearchSyntax.Parse(text, Now, Categories);

    private static DateTime Local(int year, int month, int day) => new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Local).ToUniversalTime();

    [TestMethod]
    public void Words_AndQuotedPhrases_AreSeparateTerms()
    {
        var parsed = Parse("annual  \"q1 report\" *.pdf");

        CollectionAssert.AreEqual(new[] { "annual", "q1 report", "*.pdf" }, parsed.Terms.ToArray());
        Assert.AreEqual("annual \"q1 report\" *.pdf", parsed.NameText);
        Assert.IsFalse(parsed.HasFilters);
    }

    [TestMethod]
    public void EmptyText_IsEmpty()
    {
        Assert.IsTrue(Parse("   ").IsEmpty);
        Assert.IsTrue(SearchSyntax.Parse(null, Now).IsEmpty);
    }

    [TestMethod]
    public void Kind_SelectsFoldersFilesOrACategory()
    {
        Assert.AreEqual(SearchItemKind.Folders, Parse("kind:folder").Kind);
        Assert.AreEqual(SearchItemKind.Folders, Parse("kind:=Folders").Kind, "Windows writes kind:=folder");
        Assert.AreEqual(SearchItemKind.Files, Parse("kind:file").Kind);

        var pictures = Parse("holiday kind:photos");
        Assert.AreEqual(SearchItemKind.Files, pictures.Kind);
        CollectionAssert.AreEquivalent(new[] { ".jpg", ".png" }, pictures.Extensions.ToArray());
        CollectionAssert.AreEqual(new[] { "holiday" }, pictures.Terms.ToArray());
    }

    [TestMethod]
    public void UnknownKinds_AndUnresolvedCategories_StayWords()
    {
        CollectionAssert.AreEqual(new[] { "kind:spaceship" }, Parse("kind:spaceship").Terms.ToArray());
        CollectionAssert.AreEqual(new[] { "kind:music" }, Parse("kind:music").Terms.ToArray(), "the host knows no music extensions here");
        CollectionAssert.AreEqual(new[] { "kind:picture" }, SearchSyntax.Parse("kind:picture", Now).Terms.ToArray());
    }

    [TestMethod]
    public void Ext_AcceptsListsWithOrWithoutDots()
    {
        CollectionAssert.AreEquivalent(new[] { ".jpg", ".png" }, Parse("ext:jpg,.PNG").Extensions.ToArray());
        CollectionAssert.AreEquivalent(new[] { ".md" }, Parse("type:*.md").Extensions.ToArray());
        CollectionAssert.AreEqual(new[] { "ext:a/b" }, Parse("ext:a/b").Terms.ToArray());
    }

    [TestMethod]
    [DataRow("size:>10MB", 10L * 1024 * 1024 + 1, null)]
    [DataRow("size:>=10mb", 10L * 1024 * 1024, null)]
    [DataRow("size:<1KB", null, 1023L)]
    [DataRow("size:<=1KB", null, 1024L)]
    [DataRow("size:1.5k", 1536L, 1536L)]
    [DataRow("size:1MB..2MB", 1024L * 1024, 2L * 1024 * 1024)]
    [DataRow("size:empty", 0L, 0L)]
    [DataRow("size:tiny", 1L, 16L * 1024 - 1)]
    [DataRow("size:medium", 1024L * 1024, 128L * 1024 * 1024 - 1)]
    [DataRow("size:gigantic", 4L * 1024 * 1024 * 1024, null)]
    public void Size_UnderstandsOperatorsRangesAndBuckets(string text, long? min, long? max)
    {
        var parsed = Parse(text);
        Assert.AreEqual(min, parsed.MinSize, text);
        Assert.AreEqual(max, parsed.MaxSize, text);
        Assert.AreEqual(0, parsed.Terms.Count);
    }

    [TestMethod]
    public void BadSizes_StayWords()
    {
        CollectionAssert.AreEqual(new[] { "size:big" }, Parse("size:big").Terms.ToArray());
        CollectionAssert.AreEqual(new[] { "size:2MB..1MB" }, Parse("size:2MB..1MB").Terms.ToArray());
        CollectionAssert.AreEqual(new[] { "size:10XB" }, Parse("size:10XB").Terms.ToArray());
    }

    [TestMethod]
    public void RelativeDates_FollowTheCalendar()
    {
        var today = Parse("modified:today");
        Assert.AreEqual(Local(2026, 11, 30), today.ModifiedAfterUtc);
        Assert.AreEqual(Local(2026, 12, 1).AddTicks(-1), today.ModifiedBeforeUtc);

        var yesterday = Parse("date:yesterday");
        Assert.AreEqual(Local(2026, 11, 29), yesterday.ModifiedAfterUtc);

        // Weeks start on Monday, as in grouping by date.
        Assert.AreEqual(Local(2026, 11, 30), Parse("datemodified:thisweek").ModifiedAfterUtc);
        var lastWeek = Parse("modified:lastweek");
        Assert.AreEqual(Local(2026, 11, 23), lastWeek.ModifiedAfterUtc);
        Assert.AreEqual(Local(2026, 11, 30).AddTicks(-1), lastWeek.ModifiedBeforeUtc);

        var lastMonth = Parse("modified:lastmonth");
        Assert.AreEqual(Local(2026, 10, 1), lastMonth.ModifiedAfterUtc);
        Assert.AreEqual(Local(2026, 11, 1).AddTicks(-1), lastMonth.ModifiedBeforeUtc);
        Assert.AreEqual(Local(2025, 1, 1), Parse("modified:lastyear").ModifiedAfterUtc);
    }

    [TestMethod]
    public void WrittenDates_AndComparisons()
    {
        var year = Parse("modified:2025");
        Assert.AreEqual(Local(2025, 1, 1), year.ModifiedAfterUtc);
        Assert.AreEqual(Local(2026, 1, 1).AddTicks(-1), year.ModifiedBeforeUtc);

        var after = Parse("modified:>2025-03-01");
        Assert.AreEqual(Local(2025, 3, 2), after.ModifiedAfterUtc);
        Assert.IsNull(after.ModifiedBeforeUtc);

        var before = Parse("modified:<2025-03");
        Assert.IsNull(before.ModifiedAfterUtc);
        Assert.AreEqual(Local(2025, 3, 1).AddTicks(-1), before.ModifiedBeforeUtc);

        var range = Parse("modified:2025-01..2025-03");
        Assert.AreEqual(Local(2025, 1, 1), range.ModifiedAfterUtc);
        Assert.AreEqual(Local(2025, 4, 1).AddTicks(-1), range.ModifiedBeforeUtc);

        CollectionAssert.AreEqual(new[] { "modified:someday" }, Parse("modified:someday").Terms.ToArray());
    }

    [TestMethod]
    public void Content_KeepsAQuotedPhraseWhole()
    {
        Assert.AreEqual("budget", Parse("content:budget").ContentText);
        Assert.AreEqual("\"exact phrase\"", Parse("content:\"exact phrase\"").ContentText);
        CollectionAssert.AreEqual(new[] { "exact phrase" }, SearchSyntax.SplitTerms(Parse("content:\"exact phrase\"").ContentText).ToArray());
    }

    [TestMethod]
    public void PathsAndOtherColons_AreWords()
    {
        CollectionAssert.AreEqual(new[] { @"C:\temp" }, Parse(@"C:\temp").Terms.ToArray());
        CollectionAssert.AreEqual(new[] { "note:2" }, Parse("note:2").Terms.ToArray());
        CollectionAssert.AreEqual(new[] { "12:30" }, Parse("12:30").Terms.ToArray());
    }

    [TestMethod]
    public void Apply_SearchesNamesOrContents_ForPlainWords()
    {
        var root = new SearchQuery { Root = "/data" };

        var both = SearchSyntax.Apply(Parse("invoice 2025"), root, searchContents: true);
        Assert.IsTrue(both.MatchNameOrContent);
        Assert.AreEqual("invoice 2025", both.Text);
        Assert.AreEqual("invoice 2025", both.ContentText);

        Assert.IsNull(SearchSyntax.Apply(Parse("invoice"), root, searchContents: false).ContentText);
        Assert.IsFalse(SearchSyntax.Apply(Parse("ab"), root, searchContents: true).MatchNameOrContent, "short words are names only");
        Assert.IsFalse(SearchSyntax.Apply(Parse("*.pdf"), root, searchContents: true).MatchNameOrContent, "patterns are names only");

        var explicitContent = SearchSyntax.Apply(Parse("report content:budget size:>1KB"), root, searchContents: true);
        Assert.IsFalse(explicitContent.MatchNameOrContent, "content: must match the contents");
        Assert.AreEqual("budget", explicitContent.ContentText);
        Assert.AreEqual(1025, explicitContent.MinSize);
        Assert.AreEqual("/data", explicitContent.Root);
    }

    [TestMethod]
    public void SetFilter_ReplacesEveryAlias_AndKeepsWords()
    {
        Assert.AreEqual("report modified:lastweek", SearchSyntax.SetFilter("report date:today", "modified", "lastweek"));
        Assert.AreEqual("report", SearchSyntax.SetFilter("report kind:folder", "kind", null));
        Assert.AreEqual("kind:folder", SearchSyntax.SetFilter(string.Empty, "kind", "folder"));
        Assert.AreEqual("\"q1 report\" content:\"two words\"", SearchSyntax.SetFilter("\"q1 report\"", "content", "two words"));
        Assert.AreEqual("today", SearchSyntax.GetFilter("x datemodified:today", "modified"));
        Assert.IsNull(SearchSyntax.GetFilter("x", "kind"));
        Assert.AreEqual("annual report", SearchSyntax.ClearFilters("annual kind:folder report size:large"));
    }

    [TestMethod]
    [DataRow("512", 512L)]
    [DataRow("4k", 4096L)]
    [DataRow("1 GB", 1024L * 1024 * 1024)]
    [DataRow("2,5MB", 2621440L)]
    public void Bytes_AreBinaryUnits(string text, long expected)
    {
        Assert.IsTrue(SearchSyntax.TryBytes(text, out var bytes));
        Assert.AreEqual(expected, bytes);
    }

    [TestMethod]
    public void MenuLists_MatchWhatTheParserUnderstands()
    {
        foreach (var bucket in SearchSyntax.SizeBuckets)
            Assert.IsNotNull(Parse("size:" + bucket).MinSize ?? Parse("size:" + bucket).MaxSize, bucket);
        foreach (var word in SearchSyntax.DateWords)
            Assert.IsNotNull(Parse("modified:" + word).ModifiedAfterUtc, word);
    }
}

[TestClass]
public sealed class SearchFilterMatchingTests
{
    private static FileEntry File(string name, long length = 10, DateTime? modified = null, FileAttributes attributes = FileAttributes.Normal)
        => new(name, "/data/" + name, false, length, DateTime.UtcNow, modified ?? new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc), attributes);

    private static FileEntry Folder(string name) => new(name, "/data/" + name, true, 0, DateTime.UtcNow, DateTime.UtcNow, FileAttributes.Directory);

    [TestMethod]
    public void IndexResults_AreCheckedAgainstTheFilters()
    {
        var query = new SearchQuery
        {
            Root = "/data",
            Kind = SearchItemKind.Files,
            Extensions = new HashSet<string>([".jpg"], StringComparer.OrdinalIgnoreCase),
            MinSize = 5,
            ModifiedAfterUtc = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        };

        Assert.IsTrue(FileSearchEngine.MatchesFilters(File("a.JPG"), query));
        Assert.IsFalse(FileSearchEngine.MatchesFilters(File("a.png"), query));
        Assert.IsFalse(FileSearchEngine.MatchesFilters(File("a.jpg", length: 2), query));
        Assert.IsFalse(FileSearchEngine.MatchesFilters(File("a.jpg", modified: new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc)), query));
        Assert.IsFalse(FileSearchEngine.MatchesFilters(Folder("a.jpg"), query));
    }

    [TestMethod]
    public void HiddenItems_AndSizeFiltersOnFolders_AreLeftOut()
    {
        var query = new SearchQuery { Root = "/data" };
        Assert.IsFalse(FileSearchEngine.MatchesFilters(File("x.txt", attributes: FileAttributes.Hidden), query));
        Assert.IsFalse(FileSearchEngine.MatchesFilters(File(".profile"), query));
        Assert.IsTrue(FileSearchEngine.MatchesFilters(File(".profile"), query with { IncludeHidden = true }));
        Assert.IsTrue(FileSearchEngine.MatchesFilters(Folder("docs"), query));
        Assert.IsFalse(FileSearchEngine.MatchesFilters(Folder("docs"), query with { MaxSize = 100 }), "a size filter asks for files");
    }
}

[TestClass]
public sealed class ExtraColumnTests
{
    [TestMethod]
    public void Attributes_UseExplorersLetters()
    {
        Assert.AreEqual("A", ItemPropertyReader.FormatAttributes(FileAttributes.Archive));
        Assert.AreEqual("RHSA", ItemPropertyReader.FormatAttributes(FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive));
        Assert.AreEqual("HSD", ItemPropertyReader.FormatAttributes(FileAttributes.Hidden | FileAttributes.System | FileAttributes.Directory));
        Assert.AreEqual("DL", ItemPropertyReader.FormatAttributes(FileAttributes.Directory | FileAttributes.ReparsePoint));
        Assert.AreEqual(string.Empty, ItemPropertyReader.FormatAttributes(FileAttributes.Normal));
    }

    [TestMethod]
    public void LengthAndDimensions_AreFormattedLikeExplorer()
    {
        Assert.AreEqual("00:03:45", ItemPropertyReader.FormatLength(TimeSpan.FromSeconds(225)));
        Assert.AreEqual("01:02:03", ItemPropertyReader.FormatLength(new TimeSpan(1, 2, 3)));
        Assert.AreEqual("00:00:00", ItemPropertyReader.FormatLength(TimeSpan.FromSeconds(-5)));
        Assert.AreEqual("1920 x 1080", ItemPropertyReader.FormatDimensions(1920, 1080));
    }

    [TestMethod]
    public void OnlyFilesThatCanHoldAValue_AreOpened()
    {
        Assert.IsTrue(ItemPropertyReader.CanRead(".png", ItemPropertyKinds.Dimensions));
        Assert.IsFalse(ItemPropertyReader.CanRead(".png", ItemPropertyKinds.Length));
        Assert.IsTrue(ItemPropertyReader.CanRead(".mp3", ItemPropertyKinds.Length));
        Assert.IsTrue(ItemPropertyReader.CanRead(".docx", ItemPropertyKinds.Authors));
        Assert.IsTrue(ItemPropertyReader.CanRead(".pdf", ItemPropertyKinds.Authors));
        Assert.IsFalse(ItemPropertyReader.CanRead(".txt", ItemPropertyKinds.Dimensions | ItemPropertyKinds.Length | ItemPropertyKinds.Authors));
        Assert.IsFalse(ItemPropertyReader.CanRead(".png", ItemPropertyKinds.None));
        Assert.AreSame(ItemPropertyValues.None, ItemPropertyReader.Read("/nowhere/file.txt", ItemPropertyKinds.Dimensions));
    }

    [TestMethod]
    public void PictureDimensions_AreReadFromTheHeader()
    {
        using var temp = new Navigator.Tests.TempDirectory();
        var path = temp.Combine("tiny.png");
        System.IO.File.WriteAllBytes(path, MinimalPng(640, 480));

        var values = ItemPropertyReader.Read(path, ItemPropertyKinds.Dimensions);

        Assert.AreEqual(640, values.Width);
        Assert.AreEqual(480, values.Height);
        Assert.AreSame(ItemPropertyValues.None, ItemPropertyReader.Read(temp.Combine("missing.png"), ItemPropertyKinds.Dimensions));
    }

    [TestMethod]
    public void AccessTime_ComesWithTheListing_AndSorts()
    {
        using var temp = new Navigator.Tests.TempDirectory();
        var older = temp.CreateFile("older.txt");
        var newer = temp.CreateFile("newer.txt");
        System.IO.File.SetLastAccessTimeUtc(older, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        System.IO.File.SetLastAccessTimeUtc(newer, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        var entries = DirectoryEnumerator.List(temp.Path, EnumerationFilter.All);
        Assert.AreEqual(new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), entries.Single(e => e.Name == "older.txt").LastAccessTimeUtc);

        EntrySorter.Sort(entries, new SortOptions(SortColumn.DateAccessed, SortDirection.Descending, FoldersFirst: true));
        CollectionAssert.AreEqual(new[] { "newer.txt", "older.txt" }, entries.Select(e => e.Name).ToArray());
        Assert.AreEqual(new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc), FileEntry.FromInfo(new FileInfo(newer)).LastAccessTimeUtc);
    }

    [TestMethod]
    public void NewColumns_AreKnown_HiddenByDefault_AndSized()
    {
        var defaults = new FilesAndFoldersSettings().Columns;
        foreach (var id in (string[])["accessed", "attributes", "dimensions", "length", "authors"])
        {
            Assert.IsTrue(ColumnOrder.Known.Contains(id), id);
            Assert.IsFalse(defaults.Single(c => c.Id == id).IsVisible, id);
            Assert.AreNotEqual(ColumnWidths.PluginDefault, ColumnWidths.Default(id), id);
        }

        CollectionAssert.AreEqual(new[] { "dimensions", "length", "authors" }, ColumnOrder.FileProperties.ToArray());
    }

    /// <summary>A PNG signature and IHDR chunk: enough for the header reader.</summary>
    private static byte[] MinimalPng(int width, int height)
    {
        var data = new List<byte> { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R' };
        data.AddRange(BigEndian(width));
        data.AddRange(BigEndian(height));
        data.AddRange([8, 6, 0, 0, 0, 0, 0, 0, 0]); // bit depth, color type, compression, filter, interlace, CRC (unchecked)
        return [.. data];

        static byte[] BigEndian(int value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];
    }
}

[TestClass]
public sealed class SavedSearchSettingsTests
{
    [TestMethod]
    public void Sanitize_DropsBrokenEntries_NamesUnnamedOnes_AndCapsTheList()
    {
        var settings = new AppSettings();
        settings.Search.Saved.Add(new SavedSearch { Name = "", Root = "/data", Query = "kind:folder" });
        settings.Search.Saved.Add(new SavedSearch { Name = "x", Root = "", Query = "a" });
        settings.Search.Saved.Add(null!);
        for (var i = 0; i < SearchSettings.MaxSaved + 5; i++)
            settings.Search.Saved.Add(new SavedSearch { Name = "s" + i, Root = "/data", Query = "q" + i });

        SettingsStore.Sanitize(settings);

        Assert.AreEqual(SearchSettings.MaxSaved, settings.Search.Saved.Count);
        Assert.AreEqual("kind:folder", settings.Search.Saved[0].Name);
        Assert.IsTrue(settings.Search.Saved.All(s => s.Root.Length > 0));
    }

    [TestMethod]
    public void SavedSearches_SurviveSaveAndLoad()
    {
        using var temp = new Navigator.Tests.TempDirectory();
        var store = new SettingsStore(temp.Combine("settings.json"));
        var settings = new AppSettings();
        settings.Search.Saved.Add(new SavedSearch { Name = "Big videos", Root = "/media", Query = "kind:video size:>1GB" });
        store.Save(settings);

        var loaded = store.Load().Settings.Search.Saved.Single();
        Assert.AreEqual("Big videos", loaded.Name);
        Assert.AreEqual("/media", loaded.Root);
        Assert.AreEqual("kind:video size:>1GB", loaded.Query);
    }
}
