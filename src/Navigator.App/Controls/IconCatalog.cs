using System.Collections.Concurrent;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Navigator.Presentation.Icons;

namespace Navigator.App.Controls;

/// <summary>
/// One drawable icon: a filled shape on a <paramref name="Grid"/> x <paramref name="Grid"/> square. Without a brush it takes
/// the control's color.
/// </summary>
internal sealed record IconDefinition(Geometry Geometry, double Grid, IBrush? Brush);

/// <summary>
/// The icons of <see cref="IconLibrary"/> as Avalonia geometries. Each one is parsed the first time it is drawn and then
/// shared by every instance, so thousands of rows cost one parse per icon. Icons the operating system draws are not here
/// (<see cref="SystemIcons"/>, <see cref="OsGlyphs"/>).
/// </summary>
internal static class IconCatalog
{
    private static readonly ConcurrentDictionary<string, IconDefinition?> Parsed = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, IBrush> Tints = new(StringComparer.Ordinal);

    public static IconDefinition? Get(string? key)
        => string.IsNullOrEmpty(key) ? null : Parsed.GetOrAdd(key, Create);

    private static IconDefinition? Create(string key)
    {
        if (IconLibrary.Find(key) is not { } shape)
            return null;

        // "F1": SVG fills non-zero by default, Avalonia even-odd (overlapping parts would become holes).
        var geometry = Geometry.Parse("F1" + shape.Path);
        var brush = shape.Color is { } color
            ? Tints.GetOrAdd(color, static hex => new ImmutableSolidColorBrush(Color.Parse(hex)))
            : null;
        return new IconDefinition(geometry, shape.Grid, brush);
    }
}
