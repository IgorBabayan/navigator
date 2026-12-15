using Navigator.Core.Settings;

namespace Navigator.Presentation.Shell;

/// <summary>Decides whether closing a main window first asks "close all tabs?".</summary>
public static class WindowCloseConfirmation
{
    /// <summary>
    /// Only a window closed on its own may ask. When the whole app is ending (<paramref name="appIsExiting"/>: an installer
    /// replacing the program files, sign-out, the tray's Exit, the built-in updater) the close must never be held back:
    /// Windows takes a cancelled close as a refusal, so Setup aborts the update. The session is saved either way.
    /// </summary>
    public static bool IsNeeded(bool appIsExiting, int tabCount, GeneralSettings general)
    {
        ArgumentNullException.ThrowIfNull(general);
        return !appIsExiting && tabCount > 1 && general.ConfirmCloseWithMultipleTabs;
    }
}
