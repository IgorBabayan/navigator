using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO.Enumeration;
using System.Runtime.CompilerServices;
using Navigator.Core.IO;
using Navigator.Core.Sorting;

namespace Navigator.Core.Navigation;

/// <summary>
/// One row of the navigation tree: a root (home folder, drive) or a folder below it, or the "N more…" row that stands
/// for the children not shown yet. Rows are flat (see <see cref="FolderTree.Rows"/>); <see cref="Depth"/> drives the
/// indentation, so the view needs no hierarchical control and expanding a node inserts rows instead of re-templating.
/// </summary>
public sealed class FolderTreeNode : INotifyPropertyChanged
{
    private bool _isExpanded;
    private bool _isLoading;
    private bool _isSelected;
    private bool _mayHaveChildren = true;
    private string? _toolTip;
    private object? _tag;

    internal FolderTreeNode(string name, string path, int depth, FolderTreeNode? parent, string iconKey = "Folder", string? systemIconKey = null)
    {
        Name = name;
        Path = path;
        Depth = depth;
        Parent = parent;
        IconKey = iconKey;
        SystemIconKey = systemIconKey;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Name { get; private set; }

    /// <summary>Full path of the folder; for a "more" row, the path of the folder whose children it completes.</summary>
    public string Path { get; }

    public int Depth { get; }

    public FolderTreeNode? Parent { get; }

    public string IconKey { get; }

    public string? SystemIconKey { get; }

    /// <summary>Hover text: the root's own text (a drive's free space) or else the path.</summary>
    public string ToolTip => _toolTip ?? Path;

    /// <summary>Host data attached to a root (the sidebar keeps the drive's entry with its actions here); null below roots.</summary>
    public object? Tag => _tag;

    /// <summary>The row that reveals the children beyond <see cref="FolderTree.MaxChildrenShown"/>.</summary>
    public bool IsMore { get; private init; }

    /// <summary>Left indentation in device-independent pixels (the view binds it directly).</summary>
    public double Indent => Depth * 12;

    public bool IsExpanded
    {
        get => _isExpanded;
        internal set => Set(ref _isExpanded, value);
    }

    public bool IsLoading
    {
        get => _isLoading;
        internal set => Set(ref _isLoading, value);
    }

    public bool IsSelected
    {
        get => _isSelected;
        internal set => Set(ref _isSelected, value);
    }

    /// <summary>
    /// False once the folder is known to have no subfolders (the expander arrow hides). Unknown counts as "may have":
    /// probing every listed folder for subfolders would cost one directory listing per row.
    /// </summary>
    public bool MayHaveChildren
    {
        get => _mayHaveChildren;
        internal set
        {
            if (Set(ref _mayHaveChildren, value))
                OnPropertyChanged(nameof(ShowsExpander));
        }
    }

    public bool ShowsExpander => !IsMore && _mayHaveChildren;

    /// <summary>Loaded children (null until first expanded).</summary>
    internal List<FolderTreeNode>? Children { get; set; }

    /// <summary>Number of children currently represented by rows (the rest sit behind the "more" row).</summary>
    internal int ShownChildren { get; set; }

    internal int LoadVersion { get; set; }

    internal static FolderTreeNode CreateMore(FolderTreeNode parent, string label)
        => new(label, parent.Path, parent.Depth + 1, parent, "DotsHorizontal") { IsMore = true };

    /// <summary>Refreshes a kept root's host data (free space, available actions) without rebuilding its subtree.</summary>
    internal void Update(string? toolTip, object? tag)
    {
        if (!string.Equals(_toolTip, toolTip, StringComparison.Ordinal))
        {
            _toolTip = toolTip;
            OnPropertyChanged(nameof(ToolTip));
        }

        if (!ReferenceEquals(_tag, tag))
        {
            _tag = tag;
            OnPropertyChanged(nameof(Tag));
        }
    }

    internal void Rename(string name)
    {
        if (string.Equals(Name, name, StringComparison.Ordinal))
            return;
        Name = name;
        OnPropertyChanged(nameof(Name));
    }

    public override string ToString() => IsMore ? Name : Path;

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private void OnPropertyChanged(string? name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>A top-level entry of the tree. <paramref name="Tag"/> is host data kept on the root row (see <see cref="FolderTreeNode.Tag"/>).</summary>
public sealed record FolderTreeRoot(string Name, string Path, string IconKey, string? SystemIconKey = null, string? ToolTip = null, object? Tag = null);

/// <summary>Visible rows with range notifications: expanding a folder adds its rows in one event, collapsing removes them in one.</summary>
public sealed class FolderTreeRows : ObservableCollection<FolderTreeNode>
{
    internal void InsertRange(int index, IReadOnlyList<FolderTreeNode> rows)
    {
        if (rows.Count == 0)
            return;
        CheckReentrancy();
        for (var i = 0; i < rows.Count; i++)
            Items.Insert(index + i, rows[i]);
        RaiseCountChanged();
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, rows.ToList(), index));
    }

    internal void RemoveRange(int index, int count)
    {
        if (count <= 0)
            return;
        CheckReentrancy();
        var removed = new List<FolderTreeNode>(count);
        for (var i = 0; i < count; i++)
            removed.Add(Items[index + i]);
        for (var i = count - 1; i >= 0; i--)
            Items.RemoveAt(index + i);
        RaiseCountChanged();
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Remove, removed, index));
    }

    internal void ReplaceAll(IReadOnlyList<FolderTreeNode> rows)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var row in rows)
            Items.Add(row);
        RaiseCountChanged();
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    private void RaiseCountChanged()
    {
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
    }
}

/// <summary>
/// Explorer-style folder tree for the sidebar. Children are listed lazily (only folders, off the calling thread through
/// the loader), at most <see cref="MaxChildrenShown"/> rows per folder until the user asks for more, so a folder with
/// tens of thousands of subfolders never creates tens of thousands of controls. Re-expanding a folder lists it again
/// and keeps the nodes (and their expanded state) of subfolders that still exist.
/// <para>All members must be called from one thread (the UI thread); the loader is the only part that runs elsewhere.</para>
/// </summary>
public sealed class FolderTree
{
    public const int MaxChildrenShown = 256;

    private readonly Func<string, CancellationToken, Task<IReadOnlyList<string>>> _loader;
    private readonly Func<int, string> _moreLabel;
    private readonly List<FolderTreeNode> _roots = [];
    private FolderTreeNode? _selected;

    /// <param name="loader">Lists the subfolders of a folder (full paths, display order). Runs off the UI thread itself.</param>
    /// <param name="moreLabel">Text of the row standing for the children not shown yet ("{0} more…").</param>
    public FolderTree(Func<string, CancellationToken, Task<IReadOnlyList<string>>> loader, Func<int, string>? moreLabel = null)
    {
        ArgumentNullException.ThrowIfNull(loader);
        _loader = loader;
        _moreLabel = moreLabel ?? (count => count.ToString(System.Globalization.CultureInfo.InvariantCulture) + " more…");
    }

    public FolderTreeRows Rows { get; } = [];

    public IReadOnlyList<FolderTreeNode> Roots => _roots;

    public FolderTreeNode? Selected => _selected;

    /// <summary>Replaces the roots; roots that keep their path keep their expanded subtree.</summary>
    public void SetRoots(IReadOnlyList<FolderTreeRoot> roots)
    {
        ArgumentNullException.ThrowIfNull(roots);
        var previous = _roots.ToDictionary(r => r.Path, PathUtil.Comparer);
        _roots.Clear();
        foreach (var root in roots)
        {
            if (!previous.TryGetValue(root.Path, out var node) || node.IconKey != root.IconKey || node.Name != root.Name || node.SystemIconKey != root.SystemIconKey)
                node = new FolderTreeNode(root.Name, root.Path, 0, null, root.IconKey, root.SystemIconKey);
            node.Update(root.ToolTip, root.Tag);
            _roots.Add(node);
        }

        var rows = new List<FolderTreeNode>(Rows.Count + roots.Count);
        foreach (var root in _roots)
        {
            rows.Add(root);
            AppendVisibleDescendants(root, rows);
        }

        Rows.ReplaceAll(rows);
        if (_selected is not null && !Rows.Contains(_selected))
            SelectNode(null);
    }

    public Task ToggleAsync(FolderTreeNode node, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (node.IsMore)
        {
            ShowMore(node);
            return Task.CompletedTask;
        }

        if (node.IsExpanded)
        {
            Collapse(node);
            return Task.CompletedTask;
        }

        return ExpandAsync(node, cancellationToken);
    }

    /// <summary>Lists the folder and shows its children. Already expanded folders are listed again (new subfolders appear).</summary>
    public async Task ExpandAsync(FolderTreeNode node, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (node.IsMore)
            return;

        var version = ++node.LoadVersion;
        if (!node.IsExpanded && node.Children is { Count: > 0 })
        {
            // Known children show at once; the fresh listing below brings them up to date.
            node.IsExpanded = true;
            InsertChildRows(node);
        }

        node.IsLoading = true;
        IReadOnlyList<string> paths;
        try
        {
            paths = await _loader(node.Path, cancellationToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // Superseded (newer navigation, sidebar closed): the rows stay as they were.
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            paths = [];
        }
        finally
        {
            if (version == node.LoadVersion)
                node.IsLoading = false;
        }

        if (version != node.LoadVersion || cancellationToken.IsCancellationRequested)
            return;

        var previous = node.Children;
        var merged = Merge(node, paths);
        node.MayHaveChildren = merged.Count > 0;
        if (node.IsExpanded && previous is not null && SameNodes(previous, merged))
        {
            // Nothing changed on disk: the rows already shown stay untouched (no container is rebuilt).
            node.Children = merged;
            return;
        }

        if (node.IsExpanded)
            RemoveChildRows(node);
        node.Children = merged;
        node.IsExpanded = merged.Count > 0;
        if (node.IsExpanded)
            InsertChildRows(node);
    }

    private static bool SameNodes(List<FolderTreeNode> a, List<FolderTreeNode> b)
    {
        if (a.Count != b.Count)
            return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (!ReferenceEquals(a[i], b[i]))
                return false;
        }

        return true;
    }

    public void Collapse(FolderTreeNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (!node.IsExpanded)
            return;
        node.LoadVersion++;
        node.IsLoading = false;
        RemoveChildRows(node);
        node.IsExpanded = false;
        if (_selected is not null && !Rows.Contains(_selected))
            SelectNode(null);
    }

    /// <summary>
    /// Lists every expanded folder again, parents first (after the hidden-items options changed, or on request).
    /// Folders that disappeared take their rows with them; unchanged folders keep their rows untouched.
    /// </summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        var expanded = new List<FolderTreeNode>();
        foreach (var row in Rows)
        {
            if (row.IsExpanded)
                expanded.Add(row);
        }

        foreach (var node in expanded)
        {
            if (cancellationToken.IsCancellationRequested)
                return;
            // A parent refreshed earlier may have dropped this folder (deleted, or now hidden).
            if (node.IsExpanded && Rows.Contains(node))
                await ExpandAsync(node, cancellationToken).ConfigureAwait(true);
        }

        if (_selected is not null && !Rows.Contains(_selected))
            SelectNode(null);
    }

    /// <summary>The folders whose children are shown: what a watcher needs to observe to keep the tree current.</summary>
    public IReadOnlyList<string> ExpandedPaths()
    {
        var paths = new List<string>();
        foreach (var row in Rows)
        {
            if (row.IsExpanded)
                paths.Add(row.Path);
        }

        return paths;
    }

    /// <summary>
    /// A folder changed on disk (a subfolder was created, deleted or renamed): an expanded row is listed again (only
    /// changed rows move), a collapsed one just learns that it may have children. Folders not in the tree are ignored.
    /// </summary>
    public async Task RefreshFolderAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        FolderTreeNode? node = null;
        foreach (var row in Rows)
        {
            if (!row.IsMore && PathUtil.AreEqual(row.Path, path))
            {
                node = row;
                break;
            }
        }

        if (node is null)
            return;
        if (node.IsExpanded)
        {
            await ExpandAsync(node, cancellationToken).ConfigureAwait(true);
            if (_selected is not null && !Rows.Contains(_selected))
                SelectNode(null);
        }
        else
        {
            // The listing is left for the next expand; the expander appears so a new first subfolder can be reached.
            node.Children = null;
            node.MayHaveChildren = true;
        }
    }

    /// <summary>Replaces a "more" row with the next batch of its folder's children.</summary>
    public void ShowMore(FolderTreeNode more)
    {
        ArgumentNullException.ThrowIfNull(more);
        if (!more.IsMore || more.Parent is not { Children: { } children } parent)
            return;
        var index = Rows.IndexOf(more);
        if (index < 0)
            return;

        var from = parent.ShownChildren;
        var to = Math.Min(children.Count, from + MaxChildrenShown);
        var rows = new List<FolderTreeNode>(to - from + 1);
        for (var i = from; i < to; i++)
        {
            rows.Add(children[i]);
            AppendVisibleDescendants(children[i], rows);
        }

        parent.ShownChildren = to;
        Rows.RemoveRange(index, 1);
        if (to < children.Count)
        {
            more.Rename(_moreLabel(children.Count - to));
            rows.Add(more);
        }

        Rows.InsertRange(index, rows);
    }

    /// <summary>
    /// Highlights the row of <paramref name="path"/>. With <paramref name="expand"/> the folders above it are expanded
    /// first ("expand to open folder"); otherwise only an already visible row is highlighted.
    /// </summary>
    public async Task RevealAsync(string? path, bool expand, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(path) || RemoteUri.IsRemote(path))
        {
            SelectNode(null);
            return;
        }

        var current = BestRoot(path);
        if (current is null)
        {
            SelectNode(null);
            return;
        }

        while (!PathUtil.AreEqual(current.Path, path))
        {
            if (!expand && !current.IsExpanded)
                break;
            if (!current.IsExpanded || current.Children is null || FindChild(current, path) is null)
            {
                if (!expand)
                    break;
                await ExpandAsync(current, cancellationToken).ConfigureAwait(true);
                if (cancellationToken.IsCancellationRequested)
                    return;
            }

            var next = FindChild(current, path);
            if (next is null)
                break;
            EnsureShown(current, next);
            current = next;
        }

        SelectNode(PathUtil.AreEqual(current.Path, path) ? current : null);
    }

    public void SelectNode(FolderTreeNode? node)
    {
        if (ReferenceEquals(node, _selected))
            return;
        if (_selected is not null)
            _selected.IsSelected = false;
        _selected = node;
        if (node is not null)
            node.IsSelected = true;
    }

    /// <summary>Default loader: the subfolders of <paramref name="path"/>, naturally sorted, listed on a pool thread.</summary>
    public static Task<IReadOnlyList<string>> ListSubfoldersAsync(string path, EnumerationFilter filter, CancellationToken cancellationToken)
        => Task.Run(() => ListSubfolders(path, filter, cancellationToken), cancellationToken);

    /// <summary>Lists only directories (no file entries are materialized); inaccessible folders yield an empty list.</summary>
    public static IReadOnlyList<string> ListSubfolders(string path, EnumerationFilter filter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        if (!Directory.Exists(path))
            return [];
        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false,
            AttributesToSkip = 0,
            BufferSize = 16 * 1024,
        };

        var result = new List<string>();
        try
        {
            var enumerable = new FileSystemEnumerable<string>(path, static (ref FileSystemEntry entry) => entry.ToFullPath(), options)
            {
                ShouldIncludePredicate = (ref FileSystemEntry entry) => entry.IsDirectory && filter.ShouldInclude(ref entry),
            };
            foreach (var folder in enumerable)
            {
                cancellationToken.ThrowIfCancellationRequested();
                result.Add(folder);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        result.Sort(static (a, b) => NaturalStringComparer.Compare(System.IO.Path.GetFileName(a.AsSpan()), System.IO.Path.GetFileName(b.AsSpan())));
        return result;
    }

    private static List<FolderTreeNode> Merge(FolderTreeNode parent, IReadOnlyList<string> paths)
    {
        Dictionary<string, FolderTreeNode>? previous = null;
        if (parent.Children is { Count: > 0 } old)
        {
            previous = new Dictionary<string, FolderTreeNode>(old.Count, PathUtil.Comparer);
            foreach (var child in old)
                previous.TryAdd(child.Path, child);
        }

        var children = new List<FolderTreeNode>(paths.Count);
        foreach (var path in paths)
        {
            if (previous is not null && previous.TryGetValue(path, out var kept))
            {
                children.Add(kept);
                continue;
            }

            var name = System.IO.Path.GetFileName(PathUtil.TrimTrailingSeparator(path));
            children.Add(new FolderTreeNode(string.IsNullOrEmpty(name) ? path : name, path, parent.Depth + 1, parent));
        }

        parent.ShownChildren = Math.Min(children.Count, Math.Max(MaxChildrenShown, parent.ShownChildren));
        return children;
    }

    private void InsertChildRows(FolderTreeNode node)
    {
        var index = Rows.IndexOf(node);
        if (index < 0)
            return;
        var rows = new List<FolderTreeNode>();
        AppendVisibleDescendants(node, rows);
        Rows.InsertRange(index + 1, rows);
    }

    private void RemoveChildRows(FolderTreeNode node)
    {
        var index = Rows.IndexOf(node);
        if (index < 0)
            return;
        var end = index + 1;
        while (end < Rows.Count && Rows[end].Depth > node.Depth)
            end++;
        Rows.RemoveRange(index + 1, end - index - 1);
    }

    private void AppendVisibleDescendants(FolderTreeNode node, List<FolderTreeNode> rows)
    {
        if (!node.IsExpanded || node.Children is not { } children)
            return;
        var shown = Math.Min(node.ShownChildren, children.Count);
        for (var i = 0; i < shown; i++)
        {
            rows.Add(children[i]);
            AppendVisibleDescendants(children[i], rows);
        }

        if (shown < children.Count)
            rows.Add(FolderTreeNode.CreateMore(node, _moreLabel(children.Count - shown)));
    }

    /// <summary>A child beyond the shown batch (behind "more") is revealed by showing all children up to it.</summary>
    private void EnsureShown(FolderTreeNode parent, FolderTreeNode child)
    {
        if (Rows.Contains(child) || parent.Children is not { } children)
            return;
        var position = children.IndexOf(child);
        if (position < 0)
            return;
        RemoveChildRows(parent);
        parent.ShownChildren = Math.Min(children.Count, position + 1 + MaxChildrenShown / 2);
        InsertChildRows(parent);
    }

    private FolderTreeNode? BestRoot(string path)
    {
        FolderTreeNode? best = null;
        foreach (var root in _roots)
        {
            if (PathUtil.IsSameOrDescendant(root.Path, path) && (best is null || root.Path.Length > best.Path.Length))
                best = root;
        }

        return best;
    }

    private static FolderTreeNode? FindChild(FolderTreeNode parent, string path)
    {
        if (parent.Children is not { } children)
            return null;
        foreach (var child in children)
        {
            if (PathUtil.IsSameOrDescendant(child.Path, path))
                return child;
        }

        return null;
    }
}
