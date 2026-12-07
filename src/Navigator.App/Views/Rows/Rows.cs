using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Navigator.Presentation.Items;
using Navigator.Presentation.Services;

namespace Navigator.App.Views.Rows;

/// <summary>
/// Starts thumbnail loading when a row becomes visible and cancels it when the row is recycled. The item decides whether
/// its current thumbnail is sharp enough for this layout's size, so a layout switch upgrades blurry ones.
/// </summary>
internal static class RowThumbnails
{
    private static IThumbnailProvider? _provider;

    private static IThumbnailProvider Provider => _provider ??= App.Services.GetRequiredService<IThumbnailProvider>();

    public static void Request(Visual row, FileItemViewModel? item)
    {
        if (item is null)
            return;
        var size = row.FindAncestorOfType<PaneView>()?.Pane?.ThumbnailPixelSize ?? 48;
        item.RequestThumbnail(Provider, size);
    }
}

/// <summary>Reads the in-file columns (dimensions, length, authors) of a row that became visible, when any is shown.</summary>
internal static class RowProperties
{
    private static PaneServices? _services;

    private static PaneServices Services => _services ??= App.Services.GetRequiredService<PaneServices>();

    public static void Request(Visual row, FileItemViewModel? item)
    {
        if (item is null || item.IsDirectory)
            return;
        var wanted = row.FindAncestorOfType<PaneView>()?.Columns.WantedProperties ?? Navigator.Core.IO.ItemPropertyKinds.None;
        if (wanted != Navigator.Core.IO.ItemPropertyKinds.None)
            item.RequestProperties(Services.Scheduler, wanted);
    }
}

/// <summary>Content layout row: thumbnail, name, type with the in-file details, date and size.</summary>
public sealed partial class ContentRow : UserControl
{
    private const Navigator.Core.IO.ItemPropertyKinds Shown =
        Navigator.Core.IO.ItemPropertyKinds.Dimensions | Navigator.Core.IO.ItemPropertyKinds.Length | Navigator.Core.IO.ItemPropertyKinds.Authors;

    private static PaneServices? _services;
    private FileItemViewModel? _item;

    public ContentRow()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            Cancel();
            _item = DataContext as FileItemViewModel;
            if (this.IsAttachedToVisualTree())
                Request();
        };
        AttachedToVisualTree += (_, _) => Request();
        DetachedFromVisualTree += (_, _) => Cancel();
    }

    private static PaneServices Services => _services ??= App.Services.GetRequiredService<PaneServices>();

    private void Request()
    {
        RowThumbnails.Request(this, _item);
        if (_item is { IsDirectory: false } item)
            item.RequestProperties(Services.Scheduler, Shown);
    }

    private void Cancel()
    {
        _item?.CancelThumbnail();
        _item?.CancelProperties();
    }
}

public sealed partial class DetailsRow : UserControl
{
    private FileItemViewModel? _item;

    public DetailsRow()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            _item?.CancelThumbnail();
            _item?.CancelProperties();
            _item = DataContext as FileItemViewModel;
            if (this.IsAttachedToVisualTree())
                Request();
        };
        AttachedToVisualTree += (_, _) => Request();
        DetachedFromVisualTree += (_, _) =>
        {
            _item?.CancelThumbnail();
            _item?.CancelProperties();
        };
    }

    private void Request()
    {
        RowThumbnails.Request(this, _item);
        RowProperties.Request(this, _item);
    }
}

public sealed partial class ListRow : UserControl
{
    private FileItemViewModel? _item;

    public ListRow()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            _item?.CancelThumbnail();
            _item = DataContext as FileItemViewModel;
            if (this.IsAttachedToVisualTree())
                RowThumbnails.Request(this, _item);
        };
        AttachedToVisualTree += (_, _) => RowThumbnails.Request(this, _item);
        DetachedFromVisualTree += (_, _) => _item?.CancelThumbnail();
    }
}

public sealed partial class TileRow : UserControl
{
    public TileRow() => InitializeComponent();

    private void OnTileAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is Control { DataContext: FileItemViewModel item } control)
            RowThumbnails.Request(control, item);
    }

    private void OnTileDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is Control { DataContext: FileItemViewModel item })
            item.CancelThumbnail();
    }
}

public sealed partial class GroupHeaderRow : UserControl
{
    public GroupHeaderRow() => InitializeComponent();
}

/// <summary>
/// Picks the row visual for each entry of PaneViewModel.Rows according to the pane's current layout.
/// Rows are rebuilt (one Reset) whenever the layout changes, so containers never mix templates.
/// </summary>
internal sealed class RowTemplates(PaneView owner) : IDataTemplate
{
    public bool Match(object? data) => data is FileItemViewModel or TileRowViewModel or GroupHeaderViewModel;

    public Control? Build(object? param) => param switch
    {
        TileRowViewModel => new TileRow(),
        GroupHeaderViewModel => new GroupHeaderRow(),
        FileItemViewModel when owner.Pane?.IsListLayout == true => new ListRow(),
        FileItemViewModel when owner.Pane?.IsContentLayout == true => new ContentRow(),
        FileItemViewModel => new DetailsRow(),
        _ => null,
    };
}
