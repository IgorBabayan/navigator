using System.Globalization;
using Avalonia;
using Avalonia.Media;
using Navigator.Core.Platform;

namespace Navigator.App.Controls;

/// <summary>
/// Toolbar and menu command icons from the operating system (<see cref="OsCommandIcons"/> lists which). On Windows they
/// are glyphs of the system icon font — Segoe Fluent Icons on Windows 11, Segoe MDL2 Assets on Windows 10 — the font File
/// Explorer's command bar draws with; each glyph is turned into a geometry once and shared, so drawing one costs the same
/// as a Material icon. Linux and macOS pictures come through <see cref="SystemIcons"/> with an "action:" key (theme
/// action icons, SF Symbols). Commands no system knows keep Navigator's own icon.
/// </summary>
internal static class OsGlyphs
{
    /// <summary>Font size the geometries are built at; <see cref="IconView"/> scales them to its own size.</summary>
    public const double EmSize = 24;

    private static readonly OperatingSystemKind ThisSystem = OperatingSystem.IsMacOS() ? OperatingSystemKind.MacOS
        : OperatingSystem.IsLinux() ? OperatingSystemKind.Linux
        : OperatingSystemKind.Other; // Windows draws font glyphs, never theme pictures

    private static readonly Lazy<Typeface?> IconFont = new(FindIconFont);
    private static readonly Dictionary<string, Geometry?> Shapes = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string> ActionKeys = new(StringComparer.Ordinal);

    /// <summary>The Windows font glyph for a command, or null (other systems, no icon font, unknown command). UI thread.</summary>
    public static Geometry? Get(string command)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        if (Shapes.TryGetValue(command, out var known))
            return known;

        Geometry? shape = null;
        if (OsCommandIcons.WindowsGlyph(command) is { } code && IconFont.Value is { } font)
        {
            try
            {
                var text = new FormattedText(code.ToString(), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, font, EmSize, Brushes.Black);
                shape = text.BuildGeometry(new Point(0, 0));
                if (shape is null || shape.Bounds.Width <= 0 || shape.Bounds.Height <= 0)
                    shape = null; // the font has no such glyph: the Material icon is drawn instead
            }
            catch (Exception unusable) when (unusable is InvalidOperationException or ArgumentException or NotSupportedException)
            {
                shape = null; // the font could not shape the glyph: the Material icon is drawn instead
            }
        }

        Shapes[command] = shape;
        return shape;
    }

    /// <summary>
    /// True when Linux' icon theme or macOS' SF Symbols may have a picture for the command, so asking the system icon
    /// provider is worthwhile. Commands the OS does not know never queue a lookup; Windows answers false (its pictures
    /// are the font glyphs of <see cref="Get"/>).
    /// </summary>
    public static bool HasSystemPicture(string command) => OsCommandIcons.HasPicture(command, ThisSystem);

    /// <summary>The <see cref="SystemIconKey.Action"/> key of a command, allocated once.</summary>
    public static string ActionKey(string command)
    {
        if (!ActionKeys.TryGetValue(command, out var key))
            ActionKeys[command] = key = SystemIconKey.Action(command);
        return key;
    }

    private static Typeface? FindIconFont()
    {
        var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var family in FontManager.Current.SystemFonts)
            installed.Add(family.Name);
        foreach (var name in new[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" })
        {
            if (installed.Contains(name))
                return new Typeface(new FontFamily(name));
        }

        return null;
    }
}
