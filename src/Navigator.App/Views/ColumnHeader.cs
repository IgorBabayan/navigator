using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Navigator.App.Controls;
using Navigator.Core.Settings;
using Navigator.Core.Sorting;

namespace Navigator.App.Views;

/// <summary>Widths of the details-view columns, shared by the header and every realized row of one pane.</summary>
public sealed class ColumnLayout : ObservableObject
{
    private double _name = ColumnWidths.Default("name"), _modified = ColumnWidths.Default("modified"), _type = ColumnWidths.Default("type");
    private double _size = ColumnWidths.Default("size"), _created = ColumnWidths.Default("created"), _tags = ColumnWidths.Default("tags");
    private bool _showCreated, _showTags = true;
    private IReadOnlyList<string> _order = ColumnOrder.Known;

    public double NameWidth { get => _name; set => SetProperty(ref _name, ColumnWidths.Coerce(value, _name)); }

    public double ModifiedWidth { get => _modified; set => SetProperty(ref _modified, ColumnWidths.Coerce(value, _modified)); }

    public double TypeWidth { get => _type; set => SetProperty(ref _type, ColumnWidths.Coerce(value, _type)); }

    public double SizeWidth { get => _size; set => SetProperty(ref _size, ColumnWidths.Coerce(value, _size)); }

    public double CreatedWidth { get => _created; set => SetProperty(ref _created, ColumnWidths.Coerce(value, _created)); }

    public double TagsWidth { get => _tags; set => SetProperty(ref _tags, ColumnWidths.Coerce(value, _tags)); }

    public bool ShowCreated { get => _showCreated; set => SetProperty(ref _showCreated, value); }

    public bool ShowTags { get => _showTags; set => SetProperty(ref _showTags, value); }

    /// <summary>Column ids left to right (the name column first); rows and the header arrange their cells by it.</summary>
    public IReadOnlyList<string> Order { get => _order; private set => SetProperty(ref _order, value); }

    /// <summary>Widens (or narrows, for a negative delta) the column <paramref name="id"/> by a header grip drag.</summary>
    public void Resize(string id, double delta)
    {
        switch (id)
        {
            case "name": NameWidth = ColumnWidths.Resize(NameWidth, delta); break;
            case "modified": ModifiedWidth = ColumnWidths.Resize(ModifiedWidth, delta); break;
            case "type": TypeWidth = ColumnWidths.Resize(TypeWidth, delta); break;
            case "size": SizeWidth = ColumnWidths.Resize(SizeWidth, delta); break;
            case "created": CreatedWidth = ColumnWidths.Resize(CreatedWidth, delta); break;
            case "tags": TagsWidth = ColumnWidths.Resize(TagsWidth, delta); break;
        }
    }

    /// <summary>Moves a column to <paramref name="index"/> in <see cref="Order"/> (the name column stays first).</summary>
    public void Move(string id, int index) => Order = ColumnOrder.Move(_order, id, index);

    public void Load(IEnumerable<ColumnSetting> columns, bool showTags)
    {
        var stored = columns as IReadOnlyCollection<ColumnSetting> ?? [.. columns];
        Order = ColumnOrder.Normalize(stored.Select(c => c.Id));
        foreach (var column in stored)
        {
            switch (column.Id)
            {
                case "name": NameWidth = Stored(column); break;
                case "modified": ModifiedWidth = Stored(column); break;
                case "type": TypeWidth = Stored(column); break;
                case "size": SizeWidth = Stored(column); break;
                case "created": CreatedWidth = Stored(column); ShowCreated = column.IsVisible; break;
                case "tags": TagsWidth = Stored(column); break;
            }
        }

        ShowTags = showTags;

        static double Stored(ColumnSetting column) => ColumnWidths.Clamp(column.Width, ColumnWidths.Default(column.Id));
    }

    /// <summary>The stored form: one entry per column, in display order.</summary>
    public List<ColumnSetting> ToSettings() => [.. _order.Select(ToSetting)];

    private ColumnSetting ToSetting(string id) => id switch
    {
        "modified" => new() { Id = id, Width = ModifiedWidth },
        "type" => new() { Id = id, Width = TypeWidth },
        "size" => new() { Id = id, Width = SizeWidth },
        "created" => new() { Id = id, Width = CreatedWidth, IsVisible = ShowCreated },
        "tags" => new() { Id = id, Width = TagsWidth, IsVisible = ShowTags },
        _ => new() { Id = id, Width = NameWidth },
    };
}

/// <summary>
/// One details-view column header: sort on click (with direction glyph), resize by dragging its right edge (the grip is
/// styled by Thumb.columnGrip in Controls.axaml: Fluent has no template for a bare Thumb, and an untemplated one draws
/// nothing, so it could never be grabbed), and move
/// the column by dragging the header sideways (it follows the pointer through a render transform, so nothing is laid
/// out while dragging; the drop position is reported to the pane, which reorders the columns once).
/// </summary>
public sealed class ColumnHeader : Grid
{
    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<ColumnHeader, string?>(nameof(Text));

    private const double ReorderThreshold = 8;
    private readonly TranslateTransform _shift = new();
    private Point? _pressAt;
    private bool _reordering;
    private bool _suppressClick;

    private readonly TextBlock _label = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12 };
    private readonly IconView _glyph = new() { Kind = "ChevronDown", Width = 10, Height = 10, IsVisible = false, Margin = new Thickness(6, 0, 0, 0) };

    public ColumnHeader()
    {
        ColumnDefinitions = new ColumnDefinitions("*,6");
        var button = new Button
        {
            Classes = { "subtle" },
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(8, 0),
            Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { _label, _glyph } },
        };
        button.Click += (_, _) =>
        {
            if (_suppressClick)
            {
                _suppressClick = false;
                return;
            }

            if (IsSortable)
                SortRequested?.Invoke(this, Column);
        };
        // The button handles presses and releases itself, so the reorder gesture listens to handled events too.
        button.AddHandler(PointerPressedEvent, OnHeaderPressed, handledEventsToo: true);
        button.AddHandler(PointerMovedEvent, OnHeaderMoved, handledEventsToo: true);
        button.AddHandler(PointerReleasedEvent, OnHeaderReleased, handledEventsToo: true);
        // Capture can be released just before the release event is seen here: cancel a little later, so a drop wins.
        button.AddHandler(PointerCaptureLostEvent, (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() => EndReorder(drop: false, x: 0)), handledEventsToo: true);
        RenderTransform = _shift;

        var grip = new Thumb { Classes = { GripClass }, Cursor = new Cursor(StandardCursorType.SizeWestEast), Background = Brushes.Transparent, Width = 6 };
        grip.DragDelta += (_, e) => Resized?.Invoke(this, e.Vector.X);
        grip.DragCompleted += (_, _) => ResizeCompleted?.Invoke(this, EventArgs.Empty);
        SetColumn(grip, 1);
        Children.Add(button);
        Children.Add(grip);
    }

    /// <summary>Style class of the resize grip (its template lives in Controls.axaml).</summary>
    public const string GripClass = "columnGrip";

    public SortColumn Column { get; set; }

    /// <summary>Column id ("modified", "tags"…) as stored in settings; the name column cannot be moved.</summary>
    public string ColumnId { get; set; } = ColumnOrder.NameColumn;

    private bool IsMovable => CanMove && !string.Equals(ColumnId, ColumnOrder.NameColumn, StringComparison.Ordinal);

    /// <summary>False for headers that keep their place (plugin columns follow the built-in ones).</summary>
    public bool CanMove { get; set; } = true;

    public bool IsSortable { get; set; } = true;

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public event EventHandler<SortColumn>? SortRequested;

    public event EventHandler<double>? Resized;

    /// <summary>The grip was released: the resize is over (widths are stored once here, not on every pointer move).</summary>
    public event EventHandler? ResizeCompleted;

    /// <summary>A sideways drag ended; the argument is the pointer's x position relative to the header row.</summary>
    public event EventHandler<double>? ReorderDropped;

    private void OnHeaderPressed(object? sender, PointerPressedEventArgs e)
    {
        _suppressClick = false;
        _pressAt = IsMovable && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed ? e.GetPosition(Parent as Visual ?? this) : null;
    }

    private void OnHeaderMoved(object? sender, PointerEventArgs e)
    {
        if (_pressAt is not { } start || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        var dx = e.GetPosition(Parent as Visual ?? this).X - start.X;
        if (!_reordering)
        {
            if (Math.Abs(dx) < ReorderThreshold)
                return;
            _reordering = true;
            _suppressClick = true; // the button raises Click on release before this control sees the release
            ZIndex = 1;
            Opacity = 0.8;
        }

        _shift.X = dx;
    }

    private void OnHeaderReleased(object? sender, PointerReleasedEventArgs e)
        => EndReorder(drop: _reordering, x: e.GetPosition(Parent as Visual ?? this).X);

    private void EndReorder(bool drop, double x)
    {
        var wasReordering = _reordering;
        _pressAt = null;
        _reordering = false;
        if (!wasReordering)
            return;
        _shift.X = 0;
        ZIndex = 0;
        Opacity = 1;
        if (drop)
            ReorderDropped?.Invoke(this, x);
    }

    public void ShowSort(SortOptions sort)
    {
        _glyph.IsVisible = IsSortable && sort.Column == Column;
        _glyph.Kind = sort.Direction == SortDirection.Descending ? "ChevronDown" : "Up";
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty)
            _label.Text = change.GetNewValue<string?>();
    }
}
