using Navigator.Core.Search;
using Navigator.Tests;

namespace Navigator.IntegrationTests;

/// <summary>The search engine with several words, name-or-contents and Explorer-style filters, on real files.</summary>
[TestClass]
public sealed class SearchFilterTests
{
    private static async Task<List<string>> Run(SearchQuery query)
    {
        var names = new List<string>();
        await foreach (var batch in FileSearchEngine.SearchAsync(query))
            names.AddRange(batch.Select(e => e.Name));
        return names;
    }

    private static Task<List<string>> Run(string root, string text, bool searchContents = false)
        => Run(SearchSyntax.Apply(SearchSyntax.Parse(text, DateTime.Now, kind => kind == "picture" ? [".jpg", ".png"] : null),
            new SearchQuery { Root = root }, searchContents));

    [TestMethod]
    public async Task EveryWordMustAppear_InAnyOrder()
    {
        using var temp = new TempDirectory();
        temp.CreateFile("report_annual_2025.pdf");
        temp.CreateFile("annual-budget.xlsx");
        temp.CreateFile("the annual report.docx");

        CollectionAssert.AreEquivalent(new[] { "report_annual_2025.pdf", "the annual report.docx" }, await Run(temp.Path, "annual report"));
        CollectionAssert.AreEquivalent(new[] { "the annual report.docx" }, await Run(temp.Path, "\"annual report\""));
        CollectionAssert.AreEquivalent(new[] { "report_annual_2025.pdf" }, await Run(temp.Path, "annual *.pdf"));
    }

    [TestMethod]
    public async Task NameOrContents_FindsFoldersAndBinaryFilesByName()
    {
        using var temp = new TempDirectory();
        temp.CreateDirectory("invoices");
        File.WriteAllBytes(temp.Combine("invoice.pdf"), [0x25, 0x50, 0x44, 0x46, 0, 0, 1, 2]);
        temp.CreateFile("notes.txt", "pay the INVOICE on monday");
        temp.CreateFile("other.txt", "nothing to see");

        // Before the fix, turning on content search dropped the name match: only notes.txt was found.
        CollectionAssert.AreEquivalent(new[] { "invoices", "invoice.pdf", "notes.txt" }, await Run(temp.Path, "invoice", searchContents: true));
        CollectionAssert.AreEquivalent(new[] { "invoices", "invoice.pdf" }, await Run(temp.Path, "invoice", searchContents: false));
    }

    [TestMethod]
    public async Task ContentFilter_NeedsEveryWordInsideTheFile()
    {
        using var temp = new TempDirectory();
        temp.CreateFile("a.txt", "budget for 2025, approved");
        temp.CreateFile("b.txt", "budget draft");
        temp.CreateFile("budget.txt", "unrelated");

        CollectionAssert.AreEquivalent(new[] { "a.txt" }, await Run(temp.Path, "content:\"budget\" content:2025"), "the last content: wins");
        CollectionAssert.AreEquivalent(new[] { "a.txt", "b.txt" }, await Run(temp.Path, "content:budget"));
        CollectionAssert.AreEquivalent(new[] { "a.txt" }, await Run(new SearchQuery { Root = temp.Path, ContentText = "approved budget" }));
        CollectionAssert.AreEquivalent(Array.Empty<string>(), await Run(new SearchQuery { Root = temp.Path, ContentText = "\"approved budget\"" }));
    }

    [TestMethod]
    public async Task KindSizeDateAndExtensionFilters()
    {
        using var temp = new TempDirectory();
        temp.CreateDirectory("photos");
        temp.CreateFile("photos/big.jpg", new string('x', 4096));
        temp.CreateFile("photos/small.png", "x");
        temp.CreateFile("old.txt", "x", new DateTime(2020, 5, 1, 12, 0, 0, DateTimeKind.Utc));
        temp.CreateFile("new.txt", "x", DateTime.UtcNow);

        CollectionAssert.AreEquivalent(new[] { "photos" }, await Run(temp.Path, "kind:folder"));
        CollectionAssert.AreEquivalent(new[] { "big.jpg", "small.png" }, await Run(temp.Path, "kind:picture"));
        CollectionAssert.AreEquivalent(new[] { "big.jpg" }, await Run(temp.Path, "kind:picture size:>1KB"));
        CollectionAssert.AreEquivalent(new[] { "small.png" }, await Run(temp.Path, "ext:png"));
        CollectionAssert.AreEquivalent(new[] { "old.txt" }, await Run(temp.Path, "modified:2020"));
        CollectionAssert.AreEquivalent(new[] { "new.txt" }, await Run(temp.Path, "ext:txt modified:today"));
        CollectionAssert.AreEquivalent(Array.Empty<string>(), await Run(temp.Path, "size:huge"));
    }
}
