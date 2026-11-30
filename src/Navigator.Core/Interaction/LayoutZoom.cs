using Navigator.Core.Settings;

namespace Navigator.Core.Interaction;

/// <summary>
/// Ctrl + mouse wheel steps through the layouts from the most compact to the largest icons, in Explorer's order:
/// Content, Tiles, Details, List, Small, Medium, Large, Extra large icons. The column (Miller) layout is not part of the
/// sequence: zooming there switches to the nearest grid of the requested direction.
/// </summary>
public static class LayoutZoom
{
    private static readonly FolderLayout[] Sequence =
    [
        FolderLayout.Content,
        FolderLayout.Tiles,
        FolderLayout.Details,
        FolderLayout.List,
        FolderLayout.SmallIcons,
        FolderLayout.MediumIcons,
        FolderLayout.LargeIcons,
        FolderLayout.ExtraLargeIcons,
    ];

    /// <summary>The layout <paramref name="steps"/> positions away (positive = larger icons); clamped at both ends.</summary>
    public static FolderLayout Step(FolderLayout current, int steps)
    {
        if (steps == 0)
            return current;
        var index = Array.IndexOf(Sequence, current);
        if (index < 0)
        {
            // Columns behave like List (the closest look); the first step then moves from there.
            index = Array.IndexOf(Sequence, FolderLayout.List);
        }

        var target = Math.Clamp(index + steps, 0, Sequence.Length - 1);
        return Sequence[target];
    }
}

/// <summary>
/// Turns wheel deltas into whole steps. A mouse notch reports ±1; precision touchpads report many small fractions,
/// which are summed so a gentle swipe does not race through every layout. Direction changes start over.
/// </summary>
public sealed class WheelStepAccumulator
{
    private double _pending;

    /// <summary>Adds a delta and returns the whole steps it completes (usually 0 or ±1).</summary>
    public int Add(double delta)
    {
        if (double.IsNaN(delta) || delta == 0)
            return 0;
        if (Math.Sign(delta) != Math.Sign(_pending))
            _pending = 0;
        _pending += delta;
        var steps = (int)Math.Truncate(_pending);
        _pending -= steps;
        return steps;
    }

    public void Reset() => _pending = 0;
}
