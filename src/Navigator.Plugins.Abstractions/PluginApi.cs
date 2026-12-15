namespace Navigator.Plugins;

/// <summary>
/// Version of the plugin contract in this assembly. A plugin declares the version it was built against
/// (plugin.json "apiVersion"); the host loads it when the major versions are equal and the plugin's minor
/// version is not newer than the host's.
/// </summary>
public static class PluginApi
{
    public const int Major = 1;

    /// <summary>
    /// 1.1: <see cref="IRemoteLocationMapper"/>.
    /// 1.2: sidebar groups (<see cref="IPluginSidebarGroupMember"/>), <see cref="IPluginContext.Secrets"/>,
    /// <see cref="IPluginContext.OpenInBrowser"/> and the cloud helpers in <c>Navigator.Plugins.Cloud</c>.
    /// 1.3: folder decorators (<see cref="IFolderDecorator"/>: columns, icon badges, status bar segments), context-menu
    /// providers (<see cref="IItemMenuProvider"/>), search providers (<see cref="ISearchProvider"/>), settings pages
    /// (<see cref="IPluginSettingsPage"/>), <see cref="IPluginUi.Notify"/>, <see cref="IPluginUninstallHandler"/>,
    /// the "platforms" manifest field and the helpers <see cref="PluginProcess"/> and <see cref="PluginPreferences"/>.
    /// 1.4: search filters on <see cref="PluginSearchRequest"/> (kind, extensions, size, modified time) and its
    /// "name or contents" mode. Hosts re-check every filter on provider results, so a 1.3 provider stays correct.
    /// 1.5: native previews in the preview pane (<see cref="IPreviewProvider"/>, <see cref="IPluginContext.AddPreviewProvider"/>).
    /// 1.6: an icon in front of item names (<see cref="ItemDecoration.NameIcon"/>), such as a cloud sync state.
    /// </summary>
    public const int Minor = 6;

    public static string Version => $"{Major}.{Minor}";

    /// <summary>True when a plugin built against <paramref name="apiVersion"/> ("1.0") can run on this host.</summary>
    public static bool IsCompatible(string? apiVersion)
    {
        if (string.IsNullOrWhiteSpace(apiVersion))
            return false;
        var parts = apiVersion.Split('.');
        return parts.Length is 1 or 2
               && int.TryParse(parts[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var major)
               && major == Major
               && (parts.Length == 1 || (int.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var minor) && minor <= Minor));
    }
}

/// <summary>
/// Entry point of a plugin. The host creates exactly one instance (public parameterless constructor) and calls
/// <see cref="Initialize"/> once, off the UI thread. Implement <see cref="IDisposable"/> to release connections
/// when the plugin is removed or the app exits.
/// </summary>
public interface INavigatorPlugin
{
    /// <summary>
    /// Registers the plugin's contributions with <paramref name="context"/>. Must be quick: no network or disk scans
    /// here (they belong in the contribution methods, which run on demand).
    /// </summary>
    void Initialize(IPluginContext context);
}
