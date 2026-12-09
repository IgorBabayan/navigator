using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Navigator.Core.Interaction;
using Navigator.Core.IO;
using Navigator.Core.Navigation;
using Navigator.Presentation.Services;
using Navigator.Presentation.Panes;
using Navigator.Presentation.Shell;

namespace Navigator.App.Views;

public sealed partial class SidebarView : UserControl
{
    /// <summary>Top/bottom share of a pinned entry that inserts before/after it; the middle drops into the folder.</summary>
    private const double PinEdge = 0.25;

    private SidebarItemViewModel? _pressed;
    private FolderTreeNode? _pressedNode;
    private readonly IVolumeLocator _volumes;
    private readonly PaneServices _services;
    private readonly DropEvaluator _drop;
    private Control? _dropHighlight;
    private string? _dropClass;

    // Spring-loaded tree folders: resting a dragged item on a collapsed folder unfolds it.
    private readonly HoverActivation _spring = new(HoverActivation.DefaultDelay);
    private readonly DispatcherTimer _springTimer;
    private FolderTreeNode? _springNode;
    private int _dragSerial;

    public SidebarView()
    {
        InitializeComponent();
        _volumes = App.Services.GetRequiredService<IVolumeLocator>();
        _services = App.Services.GetRequiredService<PaneServices>();
        _drop = new DropEvaluator(_volumes);
        _springTimer = new DispatcherTimer { Interval = HoverActivation.DefaultDelay };
        _springTimer.Tick += OnSpringTimerTick;
        // Drop target: pin folders to the pinned group (header, or between pinned entries), or copy/move/upload items
        // into a pinned folder, a drive or a server entry.
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragEnterEvent, OnDragOver);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    public SidebarViewModel? Model => DataContext as SidebarViewModel;

    /// <summary>Menu items a plugin added to the previous menu; replaced each time a menu opens.</summary>
    private static readonly object PluginItemTag = new();

    /// <summary>Re-checks the trash for its entry, then appends the entry's plugin actions (e.g. "Edit…", "Remove" for a saved server) to its context menu.</summary>
    private void OnItemMenuOpening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (sender is not ContextMenu { DataContext: SidebarItemViewModel item } menu)
            return;
        if (item.IsTrash)
            Model?.RefreshTrashState();
        AppendCommands(menu, item);
    }

    /// <summary>A drive row of the Drives tree gets the same actions as a drive entry (Eject, Disconnect, plugin actions).</summary>
    private void OnTreeNodeMenuOpening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (sender is ContextMenu { DataContext: FolderTreeNode { Tag: SidebarItemViewModel drive } } menu)
            AppendCommands(menu, drive);
    }

    /// <summary>Replaces the entry actions appended to a menu the previous time it opened.</summary>
    private static void AppendCommands(ContextMenu menu, SidebarItemViewModel item)
    {
        for (var i = menu.Items.Count - 1; i >= 0; i--)
        {
            if (menu.Items[i] is Control { Tag: var tag } && ReferenceEquals(tag, PluginItemTag))
                menu.Items.RemoveAt(i);
        }

        if (!item.HasCommands)
            return;
        menu.Items.Add(new Separator { Tag = PluginItemTag });
        foreach (var command in item.Commands)
        {
            var menuItem = new MenuItem
            {
                Header = command.Title,
                Command = command.Command,
                Tag = PluginItemTag,
                Icon = Controls.MenuIcon.Create(command.IconKey),
            };
            if (command.IsDestructive)
                menuItem.Classes.Add("destructive");
            menu.Items.Add(menuItem);
        }
    }

    private void OnItemPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { DataContext: SidebarItemViewModel item })
            _pressed = item;
    }

    /// <summary>Left click navigates, middle click opens in a new tab; dropping a pinned item on another reorders.</summary>
    private void OnItemReleased(object? sender, PointerReleasedEventArgs e)
    {
        var pressed = _pressed;
        _pressed = null;
        if (pressed is null || Model is not { } model)
            return;

        var target = (this.InputHitTest(e.GetPosition(this)) as Control)?.DataContext as SidebarItemViewModel;
        if (target is not null && target != pressed && pressed.Path is not null && target.Path is not null)
        {
            var section = model.Sections.FirstOrDefault(s => s.IsReorderable && s.Items.Contains(target) && s.Items.Contains(pressed));
            if (section is not null)
            {
                model.MovePinned(pressed, section.Items.IndexOf(target));
                return;
            }
        }

        if (target != pressed)
            return;
        if (e.InitialPressMouseButton == MouseButton.Middle)
            model.OpenInNewTabCommand.Execute(pressed);
        else if (e.InitialPressMouseButton == MouseButton.Left)
            model.NavigateCommand.Execute(pressed);
    }

    // ── Folder tree ────────────────────────────────────────────

    private void OnTreeNodePressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { DataContext: FolderTreeNode node })
            _pressedNode = node;
    }

    /// <summary>Left click opens the folder in the active pane (a "more" row shows the rest); middle click opens a new tab.</summary>
    private void OnTreeNodeReleased(object? sender, PointerReleasedEventArgs e)
    {
        var pressed = _pressedNode;
        _pressedNode = null;
        if (pressed is null || Model is not { } model)
            return;

        // The pressed row keeps the pointer: only a release over that same row is a click.
        var released = (this.InputHitTest(e.GetPosition(this)) as Control)?.DataContext as FolderTreeNode;
        if (!ReferenceEquals(pressed, released))
            return;
        if (e.InitialPressMouseButton == MouseButton.Middle)
            model.OpenTreeNodeInNewTabCommand.Execute(pressed);
        else if (e.InitialPressMouseButton == MouseButton.Left)
            model.NavigateTreeNodeCommand.Execute(pressed);
    }

    /// <summary>Double-click also unfolds (or folds) the folder, as in Explorer's navigation pane.</summary>
    private void OnTreeNodeDoubleTapped(object? sender, TappedEventArgs e)
    {
        // The expander arrow toggles by itself; its double-click must not toggle a third time.
        if (e.Source is Visual source && source.FindAncestorOfType<Button>(includeSelf: true) is not null)
            return;
        if (sender is Control { DataContext: FolderTreeNode { IsMore: false } node } && Model is { } model)
        {
            model.ToggleTreeNodeCommand.Execute(node);
            e.Handled = true;
        }
    }

    /// <summary>Tracks the tree folder under a drag; the timer unfolds it once the pointer rested there long enough.</summary>
    private void TrackSpring(FolderTreeNode? node)
    {
        if (!_services.Settings.Current.FilesAndFolders.OpenFoldersOnDragHover)
            node = null;
        if (node is { IsExpanded: true } or { IsMore: true })
            node = null;
        if (!_spring.Hover(node?.Path, Environment.TickCount64))
            return;
        _springNode = node;
        _springTimer.Stop();
        if (node is not null)
            _springTimer.Start();
    }

    private void StopSpring()
    {
        _springTimer.Stop();
        _spring.Reset();
        _springNode = null;
    }

    private void OnSpringTimerTick(object? sender, EventArgs e)
    {
        _springTimer.Stop();
        if (_spring.Due(Environment.TickCount64) is not null && _springNode is { } node && Model is { } model)
            _ = model.ExpandTreeNodeAsync(node);
    }

    // ── Drop target ────────────────────────────────────────────

    private SidebarDropTarget DropTargetAt(DragEventArgs e)
    {
        if (Model is not { } model)
            return default;

        for (var visual = e.Source as Visual; visual is not null && !ReferenceEquals(visual, this); visual = visual.GetVisualParent())
        {
            if (visual is Border { DataContext: SidebarItemViewModel item } surface && surface.Classes.Contains("hoverable"))
                return EntryTarget(model, item, surface, e.GetPosition(surface).Y);

            // A folder of the tree: dropping copies/moves into it; resting there unfolds it.
            if (visual is Border { DataContext: FolderTreeNode node } treeRow && treeRow.Classes.Contains("hoverable"))
                return node.IsMore ? default : new SidebarDropTarget(SidebarDropKind.Into, null, treeRow, 0, "droptarget") { Path = node.Path, Node = node };

            // The pinned group's header pins at the end (also while the group is collapsed or empty).
            if (visual is Button { DataContext: SidebarSectionViewModel { IsReorderable: true } } header && model.CanPin)
                return new SidebarDropTarget(SidebarDropKind.Pin, null, header, model.PinnedCount, "droptarget");
        }

        return default;
    }

    private static SidebarDropTarget EntryTarget(SidebarViewModel model, SidebarItemViewModel item, Border surface, double y)
    {
        var height = surface.Bounds.Height;
        if (model.CanPin && item.IsTrash && model.Sections.Any(s => s.IsReorderable && s.Items.Contains(item)))
            return new SidebarDropTarget(SidebarDropKind.Pin, item, surface, model.PinnedCount, "dropbefore");
        if (model.CanPin && item.IsPinned && height > 0)
        {
            if (y < height * PinEdge)
                return new SidebarDropTarget(SidebarDropKind.Pin, item, surface, model.PinIndexOf(item), "dropbefore");
            if (y > height * (1 - PinEdge))
                return new SidebarDropTarget(SidebarDropKind.Pin, item, surface, model.PinIndexOf(item) + 1, "dropafter");
        }

        return item.Location.Kind is LocationKind.Folder or LocationKind.Remote && item.Path is not null
            ? new SidebarDropTarget(SidebarDropKind.Into, item, surface, 0, "droptarget") { Path = item.Path }
            : default;
    }

    /// <summary>Pinning changes no file: "link" where the source offers it (the OS shows a shortcut arrow), else "copy".</summary>
    private static DragDropEffects PinEffect(DragEventArgs e)
    {
        if (ItemDragDrop.Active is { } own ? own.LocalFolders.Count == 0 : !e.DataTransfer.Contains(DataFormat.File))
            return DragDropEffects.None;
        if (e.DragEffects.HasFlag(DragDropEffects.Link))
            return DragDropEffects.Link;
        return e.DragEffects.HasFlag(DragDropEffects.Copy) ? DragDropEffects.Copy : DragDropEffects.None;
    }

    /// <summary>The pane that performs sidebar drops (its notifications and conflict dialogs belong to this window).</summary>
    private PaneViewModel? ActivePane => (TopLevel.GetTopLevel(this) as MainWindow)?.Shell.ActivePane;

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        _dragSerial++;
        var target = DropTargetAt(e);
        e.DragEffects = target.Kind switch
        {
            SidebarDropKind.Pin => PinEffect(e),
            SidebarDropKind.Into when ActivePane is not null => _drop.Evaluate(e, target.Path),
            _ => DragDropEffects.None,
        };
        SetDropHighlight(e.DragEffects == DragDropEffects.None ? null : target.Surface, target.Highlight);
        TrackSpring(ItemDragDrop.CarriesFiles(e) ? target.Node : null);
        e.Handled = true;
    }

    /// <summary>
    /// Raised for every child crossed (Enter follows at once): the highlight is cleared at once, the spring-loading
    /// only when no other drag event followed (the drag really left the sidebar).
    /// </summary>
    private void OnDragLeave(object? sender, DragEventArgs e)
    {
        SetDropHighlight(null, null);
        var serial = ++_dragSerial;
        Dispatcher.UIThread.Post(() =>
        {
            if (serial == _dragSerial)
                StopSpring();
        });
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        _dragSerial++;
        StopSpring();
        var target = DropTargetAt(e);
        SetDropHighlight(null, null);
        _drop.Reset();
        e.Handled = true;
        switch (target.Kind)
        {
            case SidebarDropKind.Pin when Model is { } model:
                var effect = PinEffect(e);
                List<string> folders = effect == DragDropEffects.None ? [] : ItemDragDrop.FoldersOnDrop(e).Where(p => !RemoteUri.IsRemote(p)).ToList();
                ItemDragDrop.ForgetRead();
                if (folders.Count == 0)
                {
                    e.DragEffects = DragDropEffects.None;
                    return;
                }

                model.PinFolders(folders, target.PinIndex);
                e.DragEffects = effect;
                return;
            case SidebarDropKind.Into:
                e.DragEffects = ItemDragDrop.IsRightButtonDrag
                    ? ItemDragDrop.DropWithMenu(e, target.Path, ActivePane, _volumes, this, _services.Localizer)
                    : ItemDragDrop.Drop(e, target.Path, ActivePane, _volumes);
                return;
            default:
                e.DragEffects = DragDropEffects.None;
                return;
        }
    }

    /// <summary>One highlighted entry at a time; only a style class changes (insertion line or folder outline).</summary>
    private void SetDropHighlight(Control? surface, string? cssClass)
    {
        if (ReferenceEquals(surface, _dropHighlight) && string.Equals(cssClass, _dropClass, StringComparison.Ordinal))
            return;
        if (_dropHighlight is not null && _dropClass is not null)
            _dropHighlight.Classes.Remove(_dropClass);
        _dropHighlight = surface;
        _dropClass = surface is null ? null : cssClass;
        if (surface is not null && cssClass is not null)
            surface.Classes.Add(cssClass);
    }
}

/// <summary>What dropping on the sidebar does at the pointer.</summary>
internal enum SidebarDropKind
{
    None,

    /// <summary>Copy/move/upload into the entry's folder.</summary>
    Into,

    /// <summary>Pin the dragged folders at <see cref="SidebarDropTarget.PinIndex"/>.</summary>
    Pin,
}

internal readonly record struct SidebarDropTarget(SidebarDropKind Kind, SidebarItemViewModel? Item, Control? Surface, int PinIndex, string? Highlight)
{
    /// <summary>Folder that receives an <see cref="SidebarDropKind.Into"/> drop (a sidebar entry's or a tree folder's).</summary>
    public string? Path { get; init; }

    /// <summary>The tree folder under the pointer, for spring-loading; null on other entries.</summary>
    public FolderTreeNode? Node { get; init; }
}

/// <summary>Section expanded → chevron down, collapsed → chevron right.</summary>
public sealed class ExpandGlyphConverter : IValueConverter
{
    public static ExpandGlyphConverter Instance { get; } = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is true ? "ChevronDown" : "ChevronRight";

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => BindingOperations.DoNothing;
}

public sealed partial class HomeView : UserControl
{
    private static readonly object ToolItemTag = new();

    public HomeView() => InitializeComponent();

    /// <summary>Adds the drive's tools (Format, Disk Cleanup, Optimize, BitLocker) to its menu; asked only when it opens.</summary>
    private void OnDriveMenuOpening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (sender is not ContextMenu { DataContext: Presentation.Panes.VolumeItemViewModel drive } menu)
            return;
        for (var i = menu.Items.Count - 1; i >= 0; i--)
        {
            if (menu.Items[i] is Control { Tag: var tag } && ReferenceEquals(tag, ToolItemTag))
                menu.Items.RemoveAt(i);
        }

        if (drive.Tools.Count == 0)
            return;
        menu.Items.Add(new Separator { Tag = ToolItemTag });
        foreach (var tool in drive.Tools)
        {
            menu.Items.Add(new MenuItem
            {
                Header = tool.Title,
                Command = tool.Command,
                Tag = ToolItemTag,
                Icon = Controls.MenuIcon.Create(tool.IconKey),
            });
        }
    }
}

public sealed partial class PreviewPaneView : UserControl
{
    public PreviewPaneView() => InitializeComponent();

    private void OnShowPreview(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => SetMode(detailsOnly: false);

    private void OnShowDetails(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => SetMode(detailsOnly: true);

    private void SetMode(bool detailsOnly)
    {
        if (DataContext is Presentation.Details.PreviewViewModel preview)
            preview.IsDetailsOnly = detailsOnly;
    }
}

public sealed partial class OperationsView : UserControl
{
    public OperationsView() => InitializeComponent();
}

/// <summary>Toolbar "Layout" flyout: layout buttons, the size slider and the display switches (all bound).</summary>
public sealed partial class LayoutFlyoutView : UserControl
{
    public LayoutFlyoutView() => InitializeComponent();
}
