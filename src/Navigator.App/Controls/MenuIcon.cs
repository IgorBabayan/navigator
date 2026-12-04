using Avalonia;
using Avalonia.Controls;

namespace Navigator.App.Controls;

/// <summary>
/// <c>c:MenuIcon.Kind="Tag"</c> on a <see cref="MenuItem"/> gives it a 16 px <see cref="IconView"/> icon (an
/// <see cref="IconCatalog"/> key or any Material icon name) without the verbose <c>MenuItem.Icon</c> element syntax.
/// Every menu icon is drawn the way the operating system draws that command where it has a picture for it (Windows' icon
/// font, the Linux icon theme, SF Symbols on macOS — see <see cref="Navigator.Core.Platform.OsCommandIcons"/>), and as
/// Navigator's own icon everywhere else, including while the OS picture loads.
/// </summary>
public sealed class MenuIcon : AvaloniaObject
{
    /// <summary>Menu icon size, in device-independent pixels.</summary>
    public const double Size = 16;

    public static readonly AttachedProperty<string?> KindProperty = AvaloniaProperty.RegisterAttached<MenuIcon, MenuItem, string?>("Kind");

    static MenuIcon()
    {
        KindProperty.Changed.AddClassHandler<MenuItem>((item, change) =>
            item.Icon = change.NewValue is string { Length: > 0 } kind ? Create(kind) : null);
    }

    private MenuIcon()
    {
    }

    /// <summary>
    /// The icon of a menu row: the OS picture of <paramref name="kind"/> where the OS has one, otherwise the catalog icon.
    /// Colored pictures (file types, drives, tags) are not OS commands and always stay Navigator's.
    /// </summary>
    public static IconView Create(string? kind) => new() { Kind = kind, OsGlyph = kind, Width = Size, Height = Size };

    public static string? GetKind(MenuItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return item.GetValue(KindProperty);
    }

    public static void SetKind(MenuItem item, string? value)
    {
        ArgumentNullException.ThrowIfNull(item);
        item.SetValue(KindProperty, value);
    }
}
