using System.Collections.Specialized;
using Navigator.Core.IO;
using Navigator.Core.Navigation;
using Navigator.Tests;

namespace Navigator.UnitTests;

[TestClass]
public sealed class FolderTreeTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "navigator-tree");

    private static string P(params string[] parts) => Path.Combine([Root, .. parts]);

    /// <summary>In-memory folder hierarchy: parent path → child folder paths. Counts listings per folder.</summary>
    private sealed class FakeDisk
    {
        public Dictionary<string, List<string>> Children { get; } = new(PathUtil.Comparer);

        public Dictionary<string, int> Listings { get; } = new(PathUtil.Comparer);

        public FakeDisk Add(params string[] relative)
        {
            foreach (var path in relative)
            {
                var full = P(path);
                var parent = Path.GetDirectoryName(full)!;
                if (!Children.TryGetValue(parent, out var list))
                    Children[parent] = list = [];
                if (!list.Contains(full, PathUtil.Comparer))
                    list.Add(full);
            }

            return this;
        }

        public void Remove(string relative)
        {
            var full = P(relative);
            Children[Path.GetDirectoryName(full)!].RemoveAll(p => PathUtil.AreEqual(p, full));
        }

        public Task<IReadOnlyList<string>> LoadAsync(string path, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Listings[path] = Listings.GetValueOrDefault(path) + 1;
            IReadOnlyList<string> result = Children.TryGetValue(path, out var list) ? [.. list] : [];
            return Task.FromResult(result);
        }
    }

    private static FolderTree CreateTree(FakeDisk disk)
    {
        var tree = new FolderTree(disk.LoadAsync, count => $"{count} more");
        tree.SetRoots([new FolderTreeRoot("Root", Root, "Home")]);
        return tree;
    }

    private static List<string> Visible(FolderTree tree) => [.. tree.Rows.Select(r => r.IsMore ? "more:" + r.Name : r.Path)];

    [TestMethod]
    public void SetRoots_ShowsOneCollapsedRowPerRoot()
    {
        var tree = new FolderTree(new FakeDisk().LoadAsync);
        tree.SetRoots([new FolderTreeRoot("Home", P("home"), "Home"), new FolderTreeRoot("Data", P("data"), "Drive")]);

        CollectionAssert.AreEqual(new[] { P("home"), P("data") }, Visible(tree));
        Assert.IsTrue(tree.Rows.All(r => r.Depth == 0 && !r.IsExpanded && r.ShowsExpander));
    }

    [TestMethod]
    public async Task Expand_InsertsSubfoldersBelowTheFolder_InOneNotification()
    {
        var disk = new FakeDisk().Add("a", "b");
        var tree = CreateTree(disk);
        var notifications = 0;
        tree.Rows.CollectionChanged += (_, e) =>
        {
            notifications++;
            Assert.AreEqual(NotifyCollectionChangedAction.Add, e.Action);
            Assert.AreEqual(2, e.NewItems!.Count);
        };

        await tree.ExpandAsync(tree.Roots[0]);

        CollectionAssert.AreEqual(new[] { Root, P("a"), P("b") }, Visible(tree));
        Assert.AreEqual(1, notifications);
        Assert.IsTrue(tree.Roots[0].IsExpanded);
        Assert.AreEqual(1, tree.Rows[1].Depth);
        Assert.AreEqual("a", tree.Rows[1].Name);
    }

    [TestMethod]
    public async Task Collapse_RemovesEveryDescendant_AndReexpandKeepsNestedState()
    {
        var disk = new FakeDisk().Add("a", Path.Combine("a", "x"), "b");
        var tree = CreateTree(disk);
        await tree.ExpandAsync(tree.Roots[0]);
        var a = tree.Rows[1];
        await tree.ExpandAsync(a);
        CollectionAssert.AreEqual(new[] { Root, P("a"), P("a", "x"), P("b") }, Visible(tree));

        tree.Collapse(tree.Roots[0]);
        CollectionAssert.AreEqual(new[] { Root }, Visible(tree));

        await tree.ToggleAsync(tree.Roots[0]);
        CollectionAssert.AreEqual(new[] { Root, P("a"), P("a", "x"), P("b") }, Visible(tree));
        Assert.AreSame(a, tree.Rows[1]);
    }

    [TestMethod]
    public async Task EmptyFolder_LosesItsExpander_AndStaysCollapsed()
    {
        var disk = new FakeDisk().Add("empty");
        var tree = CreateTree(disk);
        await tree.ExpandAsync(tree.Roots[0]);
        var empty = tree.Rows[1];

        await tree.ExpandAsync(empty);

        Assert.IsFalse(empty.IsExpanded);
        Assert.IsFalse(empty.ShowsExpander);
        Assert.AreEqual(2, tree.Rows.Count);
    }

    [TestMethod]
    public async Task UnchangedRelisting_LeavesTheRowsAlone()
    {
        var disk = new FakeDisk().Add("a", "b");
        var tree = CreateTree(disk);
        await tree.ExpandAsync(tree.Roots[0]);
        var changes = 0;
        tree.Rows.CollectionChanged += (_, _) => changes++;

        await tree.ExpandAsync(tree.Roots[0]);

        Assert.AreEqual(0, changes);
        Assert.AreEqual(2, disk.Listings[Root]);
    }

    [TestMethod]
    public async Task Relisting_ShowsNewFolders_AndDropsDeletedOnes()
    {
        var disk = new FakeDisk().Add("a", "b");
        var tree = CreateTree(disk);
        await tree.ExpandAsync(tree.Roots[0]);

        disk.Remove("a");
        disk.Add("c");
        await tree.RefreshAsync();

        CollectionAssert.AreEqual(new[] { Root, P("b"), P("c") }, Visible(tree));
    }

    [TestMethod]
    public async Task LargeFolder_ShowsABatch_ThenTheRestOnDemand()
    {
        var disk = new FakeDisk();
        var names = Enumerable.Range(0, FolderTree.MaxChildrenShown + 44).Select(i => "f" + i.ToString("D4", System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        disk.Add(names);
        var tree = CreateTree(disk);

        await tree.ExpandAsync(tree.Roots[0]);

        Assert.AreEqual(1 + FolderTree.MaxChildrenShown + 1, tree.Rows.Count);
        var more = tree.Rows[^1];
        Assert.IsTrue(more.IsMore);
        Assert.AreEqual("44 more", more.Name);
        Assert.IsFalse(more.ShowsExpander);

        await tree.ToggleAsync(more);

        Assert.AreEqual(1 + names.Length, tree.Rows.Count);
        Assert.IsFalse(tree.Rows.Any(r => r.IsMore));
        Assert.AreEqual(P(names[^1]), tree.Rows[^1].Path);
    }

    [TestMethod]
    public async Task Reveal_ExpandsDownToTheFolder_AndSelectsIt()
    {
        var disk = new FakeDisk().Add("a", Path.Combine("a", "x"), Path.Combine("a", "x", "deep"), "b");
        var tree = CreateTree(disk);

        await tree.RevealAsync(P("a", "x", "deep"), expand: true);

        Assert.IsNotNull(tree.Selected);
        Assert.AreEqual(P("a", "x", "deep"), tree.Selected.Path);
        Assert.IsTrue(tree.Selected.IsSelected);
        CollectionAssert.AreEqual(new[] { Root, P("a"), P("a", "x"), P("a", "x", "deep"), P("b") }, Visible(tree));
    }

    [TestMethod]
    public async Task Reveal_WithoutExpanding_OnlyHighlightsVisibleRows()
    {
        var disk = new FakeDisk().Add("a", Path.Combine("a", "x"));
        var tree = CreateTree(disk);

        await tree.RevealAsync(P("a", "x"), expand: false);
        Assert.IsNull(tree.Selected);
        Assert.AreEqual(0, disk.Listings.Count, "no folder may be listed");

        await tree.ExpandAsync(tree.Roots[0]);
        await tree.RevealAsync(P("a"), expand: false);
        Assert.AreEqual(P("a"), tree.Selected?.Path);

        // Leaving for a place outside the tree clears the highlight.
        await tree.RevealAsync("sftp://host/home", expand: true);
        Assert.IsNull(tree.Selected);
        Assert.IsFalse(tree.Rows.Any(r => r.IsSelected));
    }

    [TestMethod]
    public async Task Reveal_ReachesAFolderBehindTheMoreRow()
    {
        var disk = new FakeDisk();
        var names = Enumerable.Range(0, FolderTree.MaxChildrenShown + 10).Select(i => "f" + i.ToString("D4", System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        disk.Add(names);
        var tree = CreateTree(disk);

        await tree.RevealAsync(P(names[^1]), expand: true);

        Assert.AreEqual(P(names[^1]), tree.Selected?.Path);
        Assert.IsTrue(tree.Rows.Contains(tree.Selected!));
    }

    [TestMethod]
    public async Task CancelledListing_KeepsTheTreeAsItWas()
    {
        var disk = new FakeDisk().Add("a");
        var tree = CreateTree(disk);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await tree.ExpandAsync(tree.Roots[0], cancelled.Token);

        Assert.AreEqual(1, tree.Rows.Count);
        Assert.IsFalse(tree.Roots[0].IsExpanded);
        Assert.IsFalse(tree.Roots[0].IsLoading);
    }

    [TestMethod]
    public async Task SetRoots_KeepsTheExpandedSubtreeOfRootsThatStay()
    {
        var disk = new FakeDisk().Add("a");
        var tree = CreateTree(disk);
        await tree.ExpandAsync(tree.Roots[0]);

        var other = Path.Combine(Path.GetTempPath(), "navigator-tree-other");
        tree.SetRoots([new FolderTreeRoot("Root", Root, "Home"), new FolderTreeRoot("Other", other, "Drive")]);

        CollectionAssert.AreEqual(new[] { Root, P("a"), other }, Visible(tree));
    }

    [TestMethod]
    public async Task Roots_CarryTheirHostData_RefreshedWithoutLosingTheirSubtree()
    {
        var disk = new FakeDisk().Add("a");
        var tree = new FolderTree(disk.LoadAsync);
        var first = new object();
        tree.SetRoots([new FolderTreeRoot("C:", Root, "Drive", ToolTip: "10 GB free", Tag: first)]);
        await tree.ExpandAsync(tree.Roots[0]);
        var root = tree.Roots[0];
        Assert.AreEqual("10 GB free", root.ToolTip);
        Assert.AreSame(first, root.Tag);
        Assert.AreEqual(P("a"), tree.Rows[1].ToolTip, "rows below a root show their path");

        var second = new object();
        tree.SetRoots([new FolderTreeRoot("C:", Root, "Drive", ToolTip: "9 GB free", Tag: second)]);

        Assert.AreSame(root, tree.Roots[0]);
        Assert.AreEqual("9 GB free", root.ToolTip);
        Assert.AreSame(second, root.Tag);
        CollectionAssert.AreEqual(new[] { Root, P("a") }, Visible(tree));
    }

    [TestMethod]
    public void ListSubfolders_ReturnsOnlyFolders_NaturallySorted_WithoutHiddenOnes()
    {
        using var temp = new TempDirectory();
        temp.CreateDirectory("item10");
        temp.CreateDirectory("item2");
        temp.CreateDirectory(".hidden");
        temp.CreateFile("file.txt");
        temp.CreateFile(Path.Combine("item2", "inner", "deep.txt"));

        var visible = FolderTree.ListSubfolders(temp.Path, EnumerationFilter.Default);
        CollectionAssert.AreEqual(new[] { temp.Combine("item2"), temp.Combine("item10") }, visible.ToArray());

        var all = FolderTree.ListSubfolders(temp.Path, EnumerationFilter.All);
        Assert.AreEqual(3, all.Count);
        Assert.IsTrue(all.Contains(temp.Combine(".hidden")));
    }

    [TestMethod]
    public void ListSubfolders_OfAMissingFolder_IsEmpty()
        => Assert.AreEqual(0, FolderTree.ListSubfolders(P("does-not-exist"), EnumerationFilter.Default).Count);
}
