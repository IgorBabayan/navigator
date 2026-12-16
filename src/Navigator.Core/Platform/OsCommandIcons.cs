using System.Collections.Frozen;

namespace Navigator.Core.Platform;

/// <summary>
/// How each operating system draws one command icon: a glyph of the Windows icon font (Segoe Fluent Icons / Segoe MDL2
/// Assets — only code points both fonts share) and freedesktop icon theme names (most wanted first, the recolorable
/// "-symbolic" variant ahead of the full-color one). Either may be missing: that system then draws Navigator's own icon.
/// </summary>
public sealed record OsCommandIcon(char? WindowsGlyph, string[] FreedesktopNames);

/// <summary>
/// The command icons the operating system can draw in place of Navigator's own, keyed by the names menus and toolbars
/// already use for their icons (icon catalog keys such as "Cut", "Undo", "Terminal", or the toolbar's "New", "Layout").
/// Only monochrome command icons are listed: colored pictures (file types, drives, clouds, tags) stay Navigator's so they
/// keep their colors. Lookups are a frozen-dictionary probe with no allocation, so every menu row may ask.
/// </summary>
public static class OsCommandIcons
{
    private static readonly FrozenDictionary<string, OsCommandIcon> Icons = Build();

    /// <summary>Every key that has an OS picture on at least one system.</summary>
    public static IEnumerable<string> Keys => Icons.Keys;

    /// <summary>The OS pictures for an icon key, or null when no system has one (Navigator's icon is drawn everywhere).</summary>
    public static OsCommandIcon? Find(string? key)
        => key is { Length: > 0 } && Icons.TryGetValue(key, out var icon) ? icon : null;

    /// <summary>The Windows icon-font glyph for a key, or null.</summary>
    public static char? WindowsGlyph(string? key) => Find(key)?.WindowsGlyph;

    /// <summary>freedesktop icon names for a key, most wanted first; empty when the icon theme has nothing to offer.</summary>
    public static string[] FreedesktopNames(string? key) => Find(key)?.FreedesktopNames ?? [];

    /// <summary>
    /// True when the system <paramref name="os"/> has its own picture for the key. Decided from the table alone (nothing
    /// is loaded), so a menu row whose icon the OS does not know never queues an icon lookup.
    /// </summary>
    public static bool HasPicture(string? key, OperatingSystemKind os) => Find(key) is { } icon && os switch
    {
        OperatingSystemKind.Windows => icon.WindowsGlyph is not null,
        OperatingSystemKind.Linux => icon.FreedesktopNames.Length > 0,
        _ => false,
    };

    private static FrozenDictionary<string, OsCommandIcon> Build()
    {
        var map = new Dictionary<string, OsCommandIcon>(StringComparer.Ordinal);

        // A theme name with its "-symbolic" variant first; themes without the symbolic set fall back to the colored one.
        static string[] Theme(params string[] names)
        {
            var result = new string[names.Length * 2];
            for (var i = 0; i < names.Length; i++)
            {
                result[i] = names[i] + "-symbolic";
                result[names.Length + i] = names[i];
            }

            return result;
        }

        void Add(string key, char? windows, string[] freedesktop) => map[key] = new OsCommandIcon(windows, freedesktop);

        // ── Toolbar commands (File Explorer's command bar) ──
        Add("New", '', ["list-add-symbolic", "document-new-symbolic", "list-add", "document-new"]); // AddTo
        Add("Cut", '', Theme("edit-cut"));
        Add("Copy", '', Theme("edit-copy"));
        Add("Paste", '', Theme("edit-paste"));
        Add("Rename", '', ["edit-rename-symbolic", "document-edit-symbolic", "edit-rename", "document-edit"]);
        Add("Delete", '', ["edit-delete-symbolic", "user-trash-symbolic", "edit-delete"]);
        Add("Trash", '', Theme("user-trash"));
        Add("Share", '', ["emblem-shared-symbolic", "document-send-symbolic", "emblem-shared"]);
        Add("Sort", '', ["view-sort-ascending-symbolic", "view-sort-symbolic", "view-sort-ascending"]);
        Add("Group", '', ["view-group-symbolic", "view-list-tree-symbolic", "view-group"]);
        Add("Layout", '', ["view-list-details-symbolic", "view-list-symbolic", "view-list-details"]); // BulletedList: Explorer's "View"
        Add("More", '', ["view-more-symbolic", "open-menu-symbolic", "view-more-horizontal-symbolic", "application-menu"]);
        Add("Properties", '', Theme("document-properties")); // Info
        Add("Info", '', Theme("dialog-information"));
        Add("Download", '', ["folder-download-symbolic", "download-symbolic"]);
        Add("Upload", '', ["document-send-symbolic", "upload-symbolic"]);

        // ── Menu commands ──
        Add("Add", '', Theme("list-add"));
        Add("TabPlus", null, Theme("tab-new"));
        Add("Window", '', Theme("window-new")); // OpenInNewWindow
        Add("OpenInNew", '', Theme("window-new"));
        Add("OpenWith", '', Theme("document-open"));
        Add("Back", '', Theme("go-previous"));
        Add("Forward", '', Theme("go-next"));
        Add("Up", '', Theme("go-up"));
        Add("ArrowDown", '', Theme("go-down"));
        Add("ChevronLeft", '', Theme("go-previous"));
        Add("ChevronRight", '', Theme("go-next"));
        Add("Refresh", '', Theme("view-refresh"));
        Add("History", '', Theme("document-open-recent"));
        Add("Home", '', Theme("go-home"));
        Add("Search", '', ["edit-find-symbolic", "system-search-symbolic", "edit-find", "system-search"]);
        Add("Undo", '', Theme("edit-undo"));
        Add("Redo", '', Theme("edit-redo"));
        Add("SelectAll", '', Theme("edit-select-all"));
        Add("SelectionOff", '', Theme("edit-clear"));
        Add("Check", '', Theme("object-select"));
        Add("Close", '', Theme("window-close"));
        Add("Pin", '', Theme("view-pin"));
        Add("Unpin", '', []);
        Add("Tag", '', []);
        Add("FolderAdd", '', Theme("folder-new"));
        Add("Shortcut", '', Theme("insert-link"));
        Add("SendTo", '', Theme("document-send"));
        Add("ContentSave", '', Theme("document-save"));
        Add("Terminal", '', Theme("utilities-terminal")); // CommandPrompt
        Add("Settings", '', ["preferences-system-symbolic", "emblem-system-symbolic", "preferences-system"]);
        Add("Keyboard", '', Theme("input-keyboard"));
        Add("MapNetworkDrive", '', Theme("network-server")); // MapDrive
        Add("LanDisconnect", '', Theme("network-offline")); // DisconnectDrive
        Add("Eject", null, Theme("media-eject"));
        Add("Shield", '', Theme("security-high"));
        Add("UserSwitch", '', Theme("system-switch-user")); // SwitchUser
        Add("Hidden", '', ["view-conceal-symbolic", "view-hidden-symbolic", "view-hidden"]); // Hide
        Add("Play", '', Theme("media-playback-start"));
        Add("Pause", '', Theme("media-playback-pause"));
        Add("Warning", '', Theme("dialog-warning"));
        Add("Error", '', Theme("dialog-error"));

        return map.ToFrozenDictionary(StringComparer.Ordinal);
    }
}
