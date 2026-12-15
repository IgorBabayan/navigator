using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Navigator.Plugins;

namespace Navigator.App.Controls;

/// <summary>
/// The icon in front of an item's name (a cloud sync state: check mark, cloud, red cross), like File Explorer's status
/// icons. One control with one binding per row, drawn directly in Render; without an icon it measures to nothing, so
/// items of ordinary folders keep their layout and pay nothing.
/// </summary>
public sealed class NameIconView : Control
{
    private const double IconSize = 16;
    private const double Gap = 6;

    public static readonly StyledProperty<PluginNameIcon?> IconProperty = AvaloniaProperty.Register<NameIconView, PluginNameIcon?>(nameof(Icon));

    public static readonly StyledProperty<IBrush?> ForegroundProperty = TextElement.ForegroundProperty.AddOwner<NameIconView>();

    static NameIconView()
    {
        AffectsMeasure<NameIconView>(IconProperty);
        AffectsRender<NameIconView>(IconProperty, ForegroundProperty);
    }

    public PluginNameIcon? Icon
    {
        get => GetValue(IconProperty);
        set => SetValue(IconProperty, value);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        ArgumentNullException.ThrowIfNull(change);
        base.OnPropertyChanged(change);
        if (change.Property == IconProperty)
            ToolTip.SetTip(this, Icon?.ToolTip);
    }

    protected override Size MeasureOverride(Size availableSize) => Icon is null ? default : new Size(IconSize + Gap, IconSize);

    public override void Render(DrawingContext context)
    {
        if (Icon is not { } shown || IconCatalog.Get(shown.IconKey) is not { } icon)
            return;
        var top = (Bounds.Height - IconSize) / 2;
        // Makes the whole square react to the pointer (tooltip), not only the strokes.
        context.FillRectangle(Brushes.Transparent, new Rect(0, top, IconSize, IconSize));
        var tint = IconView.BrushOf(shown.Tint) ?? Foreground ?? Brushes.Gray;
        using (context.PushTransform(Matrix.CreateScale(IconSize / 24, IconSize / 24) * Matrix.CreateTranslation(0, top)))
        {
            foreach (var (geometry, layerTint) in icon.Layers)
                context.DrawGeometry(layerTint ?? tint, null, geometry);
        }
    }
}
