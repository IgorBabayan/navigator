namespace Navigator.Core.Platform;

/// <summary>
/// Navigator's entry in the desktop's applications menu (Linux: a freedesktop desktop entry plus its icon in the user's
/// data folder). Portable copies and AppImages are not installed by a package, so without it they cannot be found in the
/// menu, pinned to a dock or picked as an "Open with" application. Every member does a little file I/O: call them off
/// the UI thread.
/// </summary>
public interface IApplicationMenuEntryService
{
    bool IsSupported { get; }

    /// <summary>True when the entry Navigator wrote is in place.</summary>
    bool IsInstalled { get; }

    /// <summary>Writes (or rewrites) the entry for <paramref name="command"/>; nothing is written when it is already current.</summary>
    void Install(AppLaunchCommand command);

    /// <summary>
    /// Points an installed entry at <paramref name="command"/> (the AppImage or folder moved). Does nothing, and reads
    /// nothing beyond one small file, when no entry is installed or it is already current. Returns true when rewritten.
    /// </summary>
    bool Refresh(AppLaunchCommand command);

    /// <summary>Removes the entry and its icon.</summary>
    void Remove();
}

public sealed class UnsupportedApplicationMenuEntry : IApplicationMenuEntryService
{
    public static UnsupportedApplicationMenuEntry Instance { get; } = new();

    public bool IsSupported => false;

    public bool IsInstalled => false;

    public void Install(AppLaunchCommand command) => throw new PlatformNotSupportedException();

    public bool Refresh(AppLaunchCommand command) => false;

    public void Remove()
    {
    }
}
