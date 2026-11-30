using Navigator.Core.IO;
using Navigator.Core.Navigation;

namespace Navigator.Presentation.Panes;

/// <summary>What a drop of items on a folder does.</summary>
public enum DropAction
{
    None,
    Copy,
    Move,
}

/// <summary>
/// What the menu after a right-button drag offers (Explorer's "Copy here", "Move here", "Create shortcuts here") and
/// which entry is the default (shown in bold): the action a plain left-button drop would have taken.
/// </summary>
public readonly record struct RightDropChoices(bool CanCopy, bool CanMove, bool CanLink, DropAction Default)
{
    public bool HasAny => CanCopy || CanMove || CanLink;
}

/// <summary>
/// Decides what dropping items on a folder does. Pure and allocation-free, so drag targets can call it on every
/// drag-over event (the caller caches by destination and modifiers anyway).
/// </summary>
public static class DropPlanner
{
    /// <summary>
    /// <paramref name="sources"/> are the dragged paths, or null when they are not known before the drop (files dragged
    /// from another application on platforms where reading them mid-drag is slow): those are copied unless Shift is held.
    /// Known sources follow <see cref="PaneViewModel.ShouldMoveOnDrop"/>. A drop is refused when it would put a folder
    /// into itself, when it would leave the items where they already are (Ctrl still copies them as "- Copy"), and when
    /// server items would go anywhere (they leave a server only through Download); local items dropped on a server
    /// folder are uploaded.
    /// </summary>
    public static DropAction Plan(IReadOnlyList<string>? sources, string? destination, bool controlPressed, bool shiftPressed, IVolumeLocator volumes)
    {
        ArgumentNullException.ThrowIfNull(volumes);
        if (string.IsNullOrEmpty(destination))
            return DropAction.None;

        var remoteDestination = RemoteUri.IsRemote(destination);
        if (sources is null)
            return !remoteDestination && shiftPressed && !controlPressed ? DropAction.Move : DropAction.Copy;
        if (sources.Count == 0)
            return DropAction.None;

        var allInDestination = true;
        for (var i = 0; i < sources.Count; i++)
        {
            var source = sources[i];
            if (RemoteUri.IsRemote(source))
                return DropAction.None;
            if (remoteDestination)
                continue;
            if (PathUtil.IsSameOrDescendant(source, destination))
                return DropAction.None;
            if (allInDestination && !PathUtil.AreEqual(Path.GetDirectoryName(PathUtil.TrimTrailingSeparator(source)), destination))
                allInDestination = false;
        }

        if (remoteDestination)
            return DropAction.Copy;
        if (allInDestination)
            return controlPressed ? DropAction.Copy : DropAction.None;
        return PaneViewModel.ShouldMoveOnDrop(sources, destination, controlPressed, shiftPressed, volumes) ? DropAction.Move : DropAction.Copy;
    }

    /// <summary>
    /// The choices after a right-button drag of <paramref name="sources"/> onto <paramref name="destination"/>. Copy and
    /// move follow the same rules as a drop with Ctrl or Shift held (so a folder is never put into itself, and server
    /// items are never moved); shortcuts need local items and a local folder.
    /// </summary>
    public static RightDropChoices PlanRightDrop(IReadOnlyList<string> sources, string? destination, IVolumeLocator volumes)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(volumes);
        if (sources.Count == 0 || string.IsNullOrEmpty(destination))
            return default;

        var canCopy = Plan(sources, destination, controlPressed: true, shiftPressed: false, volumes) == DropAction.Copy;
        var canMove = Plan(sources, destination, controlPressed: false, shiftPressed: true, volumes) == DropAction.Move;
        var canLink = !RemoteUri.IsRemote(destination);
        for (var i = 0; canLink && i < sources.Count; i++)
            canLink = !RemoteUri.IsRemote(sources[i]);

        var preferred = Plan(sources, destination, controlPressed: false, shiftPressed: false, volumes);
        if (preferred == DropAction.None)
            preferred = canCopy ? DropAction.Copy : canMove ? DropAction.Move : DropAction.None;
        return new RightDropChoices(canCopy, canMove, canLink, preferred);
    }
}
