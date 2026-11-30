namespace Navigator.Core.Settings;

/// <summary>
/// Width rules of the details-view columns, shared by the header grips, the stored settings and plugin columns: every
/// width stays within [<see cref="Min"/>, <see cref="Max"/>], and a missing or broken stored width (0, negative, NaN,
/// infinity from a hand-edited or older file) falls back to the column's default instead of breaking the layout.
/// </summary>
public static class ColumnWidths
{
    public const double Min = 48;

    public const double Max = 1200;

    /// <summary>Width of a plugin column the user never resized, when the plugin does not say.</summary>
    public const double PluginDefault = 140;

    /// <summary>Default width of a built-in column (<see cref="ColumnOrder.Known"/>); unknown ids get <see cref="PluginDefault"/>.</summary>
    public static double Default(string? id) => id switch
    {
        "name" => 320,
        "modified" => 170,
        "type" => 140,
        "size" => 100,
        "created" => 170,
        "tags" => 120,
        "accessed" => 170,
        "attributes" => 90,
        "dimensions" => 110,
        "length" => 90,
        "authors" => 160,
        _ => PluginDefault,
    };

    /// <summary>Keeps a width a column can take: within bounds; <paramref name="fallback"/> when it is not a usable number.</summary>
    public static double Clamp(double width, double fallback)
        => double.IsFinite(width) && width > 0 ? Math.Clamp(width, Min, Max) : Math.Clamp(fallback, Min, Max);

    /// <summary>A width assigned while the app runs: within bounds; <paramref name="current"/> stays when it is not a number.</summary>
    public static double Coerce(double width, double current)
        => Math.Clamp(double.IsFinite(width) ? width : current, Min, Max);

    /// <summary>The width after a grip drag of <paramref name="delta"/> pixels (a NaN delta leaves the width as it was).</summary>
    public static double Resize(double width, double delta)
        => Math.Clamp(double.IsFinite(delta) ? width + delta : width, Min, Max);
}
