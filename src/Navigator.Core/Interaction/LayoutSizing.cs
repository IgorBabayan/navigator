using Navigator.Core.Settings;

namespace Navigator.Core.Interaction;

/// <summary>The kinds of layout offered by the layout flyout; each has its own size slider.</summary>
public enum LayoutFamily
{
    Details,
    List,
    Cards,
    Content,
    Grid,
    Columns,
}

/// <summary>
/// Item sizes behind the layout flyout's slider. Pure lookups (no allocation): the views read them whenever a pane's
/// layout or a size changes. Row layouts (details, list, columns) grow around the density's row height, so the middle
/// position is exactly the row Settings → Appearance → Density gives; the grid slider steps through the four icon layouts.
/// </summary>
public static class LayoutSizing
{
    /// <summary>The settings section raised when a slider moves.</summary>
    public const string SettingsSection = "layoutSizes";

    private static readonly double[] RowDeltas = [-6, -3, 0, 8, 16];
    private static readonly double[] RowIcons = [16, 16, 18, 24, 32];
    private static readonly double[] CardWidths = [200, 230, 260, 300, 340];
    private static readonly double[] CardIcons = [32, 40, 48, 64, 80];
    private static readonly double[] ContentHeights = [44, 56, 72];
    private static readonly double[] ContentIcons = [24, 32, 48];
    private static readonly double[] ContentPanels = [32, 40, 56];

    private static readonly FolderLayout[] GridLayouts =
        [FolderLayout.SmallIcons, FolderLayout.MediumIcons, FolderLayout.LargeIcons, FolderLayout.ExtraLargeIcons];

    /// <summary>The flyout's buttons, in display order.</summary>
    public static IReadOnlyList<LayoutFamily> Families { get; } =
        [LayoutFamily.Details, LayoutFamily.List, LayoutFamily.Cards, LayoutFamily.Content, LayoutFamily.Grid, LayoutFamily.Columns];

    public static LayoutFamily FamilyOf(FolderLayout layout) => layout switch
    {
        FolderLayout.Details => LayoutFamily.Details,
        FolderLayout.List => LayoutFamily.List,
        FolderLayout.Tiles => LayoutFamily.Cards,
        FolderLayout.Content => LayoutFamily.Content,
        FolderLayout.Columns => LayoutFamily.Columns,
        _ => LayoutFamily.Grid,
    };

    /// <summary>Number of slider positions.</summary>
    public static int LevelCount(LayoutFamily family) => family switch
    {
        LayoutFamily.Grid => GridLayouts.Length,
        LayoutFamily.Content => ContentHeights.Length,
        _ => RowDeltas.Length,
    };

    public static int Clamp(LayoutFamily family, int level) => Math.Clamp(level, 0, LevelCount(family) - 1);

    /// <summary>The layout a family's button switches to (Grid: the icon size last chosen there).</summary>
    public static FolderLayout LayoutFor(LayoutFamily family, LayoutSizeSettings sizes)
    {
        ArgumentNullException.ThrowIfNull(sizes);
        return family switch
        {
            LayoutFamily.Details => FolderLayout.Details,
            LayoutFamily.List => FolderLayout.List,
            LayoutFamily.Cards => FolderLayout.Tiles,
            LayoutFamily.Content => FolderLayout.Content,
            LayoutFamily.Columns => FolderLayout.Columns,
            _ => GridLayout(sizes.Grid),
        };
    }

    /// <summary>Slider position of <paramref name="layout"/>: the stored one, or for icon layouts the layout itself.</summary>
    public static int LevelOf(FolderLayout layout, LayoutSizeSettings sizes)
    {
        ArgumentNullException.ThrowIfNull(sizes);
        var family = FamilyOf(layout);
        return family == LayoutFamily.Grid ? GridLevel(layout) : Get(sizes, family);
    }

    public static int Get(LayoutSizeSettings sizes, LayoutFamily family)
    {
        ArgumentNullException.ThrowIfNull(sizes);
        return Clamp(family, family switch
        {
            LayoutFamily.Details => sizes.Details,
            LayoutFamily.List => sizes.List,
            LayoutFamily.Cards => sizes.Cards,
            LayoutFamily.Content => sizes.Content,
            LayoutFamily.Grid => sizes.Grid,
            _ => sizes.Columns,
        });
    }

    public static void Set(LayoutSizeSettings sizes, LayoutFamily family, int level)
    {
        ArgumentNullException.ThrowIfNull(sizes);
        level = Clamp(family, level);
        switch (family)
        {
            case LayoutFamily.Details: sizes.Details = level; break;
            case LayoutFamily.List: sizes.List = level; break;
            case LayoutFamily.Cards: sizes.Cards = level; break;
            case LayoutFamily.Content: sizes.Content = level; break;
            case LayoutFamily.Grid: sizes.Grid = level; break;
            default: sizes.Columns = level; break;
        }
    }

    /// <summary>Settings from disk: missing becomes the defaults, out-of-range positions are clamped.</summary>
    public static LayoutSizeSettings Sanitize(LayoutSizeSettings? sizes)
    {
        sizes ??= new LayoutSizeSettings();
        foreach (var family in Families)
            Set(sizes, family, Get(sizes, family));
        return sizes;
    }

    public static FolderLayout GridLayout(int level) => GridLayouts[Math.Clamp(level, 0, GridLayouts.Length - 1)];

    public static int GridLevel(FolderLayout layout) => Math.Max(0, Array.IndexOf(GridLayouts, layout));

    /// <summary>Row height of Settings → Appearance → Density (the middle slider position of row layouts).</summary>
    public static double DensityRowHeight(InterfaceDensity density) => density switch
    {
        InterfaceDensity.Compact => 26,
        InterfaceDensity.Comfortable => 40,
        _ => 32,
    };

    /// <summary>Row height of details, list and column rows at <paramref name="level"/>.</summary>
    public static double RowHeight(InterfaceDensity density, int level)
        => Math.Max(RowIconSize(level) + 4, DensityRowHeight(density) + RowDeltas[Index(level, RowDeltas.Length)]);

    public static double RowIconSize(int level) => RowIcons[Index(level, RowIcons.Length)];

    /// <summary>Width of one card (tile) including its margin.</summary>
    public static double CardWidth(int level) => CardWidths[Index(level, CardWidths.Length)];

    public static double CardIconSize(int level) => CardIcons[Index(level, CardIcons.Length)];

    public static double ContentRowHeight(int level) => ContentHeights[Index(level, ContentHeights.Length)];

    public static double ContentIconSize(int level) => ContentIcons[Index(level, ContentIcons.Length)];

    /// <summary>Box the content row's icon or thumbnail sits in.</summary>
    public static double ContentPanelSize(int level) => ContentPanels[Index(level, ContentPanels.Length)];

    private static int Index(int level, int count) => Math.Clamp(level, 0, count - 1);
}
