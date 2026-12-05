using Navigator.Core.Monitoring;

namespace Navigator.UnitTests;

[TestClass]
public sealed class DirectoryChangeNamesTests
{
    private static DirectoryChangeBatch Batch(string[] deleted, string[] created, string[]? changed = null)
        => new("/folder", created, deleted, changed ?? [], ResetRequired: false, DirectoryRemoved: false);

    [TestMethod]
    public void CaseOnlyRename_OnACaseInsensitiveVolume_IsOneItemSpelledAsOnDisk()
    {
        var asked = new List<string>();
        var names = DirectoryChangeNames.Distinct(Batch(["logo.png"], ["Logo.png"]), StringComparer.OrdinalIgnoreCase, name =>
        {
            asked.Add(name);
            return "Logo.png";
        });

        CollectionAssert.AreEqual(new[] { "Logo.png" }, names.ToArray());
        CollectionAssert.AreEqual(new[] { "Logo.png" }, asked, "the disk is asked once, only for the re-spelled name");
    }

    [TestMethod]
    public void CaseOnlyRename_ThatWasUndoneAgain_TakesTheDisksSpelling()
    {
        // logo → Logo → logo inside one burst: the latest event says "Logo", the disk says "logo".
        var names = DirectoryChangeNames.Distinct(Batch(["logo.png", "Logo.png"], ["Logo.png", "logo.png"]), StringComparer.OrdinalIgnoreCase, _ => "logo.png");
        CollectionAssert.AreEqual(new[] { "logo.png" }, names.ToArray());
    }

    [TestMethod]
    public void ReSpelledItem_ThatIsGone_KeepsTheLatestSpelling()
    {
        var names = DirectoryChangeNames.Distinct(Batch(["logo.png"], ["Logo.png"]), StringComparer.OrdinalIgnoreCase, _ => null);
        CollectionAssert.AreEqual(new[] { "Logo.png" }, names.ToArray());
    }

    [TestMethod]
    public void OnACaseSensitiveVolume_BothSpellingsAreSeparateItems()
    {
        var names = DirectoryChangeNames.Distinct(Batch(["logo.png"], ["Logo.png"]), StringComparer.Ordinal, _ => throw new AssertFailedException("no lookup"));
        CollectionAssert.AreEqual(new[] { "logo.png", "Logo.png" }, names.ToArray());
    }

    [TestMethod]
    public void OrdinaryBatches_NeverTouchTheDisk()
    {
        var names = DirectoryChangeNames.Distinct(
            Batch(["a.txt", "b.txt"], ["c.txt", "a.txt"], ["d.txt", "c.txt"]),
            StringComparer.OrdinalIgnoreCase,
            _ => throw new AssertFailedException("no lookup"));
        CollectionAssert.AreEqual(new[] { "a.txt", "b.txt", "c.txt", "d.txt" }, names.ToArray());
    }

    [TestMethod]
    public void EmptyBatch_HasNoNames()
        => Assert.AreEqual(0, DirectoryChangeNames.Distinct(Batch([], []), StringComparer.OrdinalIgnoreCase, _ => null).Count);

    [TestMethod]
    public void Pane_ReadsChangesThroughTheCaseAwareNames()
    {
        var source = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "Navigator.Presentation", "Panes", "PaneViewModel.View.cs"));
        StringAssert.Contains(source, "DirectoryChangeNames.Distinct(batch, PathUtil.Comparer");
        Assert.IsFalse(source.Contains(".Concat(batch.Changed).Distinct(StringComparer.Ordinal)", StringComparison.Ordinal));
    }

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
