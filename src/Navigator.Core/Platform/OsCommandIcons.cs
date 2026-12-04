using System.Collections.Frozen;

namespace Navigator.Core.Platform;

/// <summary>
/// How each operating system draws one command icon: a glyph of the Windows icon font (Segoe Fluent Icons / Segoe MDL2
/// Assets — only code points both fonts share), freedesktop icon theme names (most wanted first, the recolorable
/// "-symbolic" variant ahead of the full-color one) and an SF Symbol (macOS 11+). Any of them may be missing: that
/// system then draws Navigator's own icon.
/// </summary>
public sealed record OsCommandIcon(char? WindowsGlyph, string? MacSymbol, string[] FreedesktopNames);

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

    /// <summary>The SF Symbol name for a key, or null.</summary>
    public static string? MacSymbol(string? key) => Find(key)?.MacSymbol;

    /// <summary>freedesktop icon names for a key, most wanted first; empty when the icon theme has nothing to offer.</summary>
    public static string[] FreedesktopNames(string? key) => Find(key)?.FreedesktopNames ?? [];

    /// <summary>
    /// True when the system <paramref name="os"/> has its own picture for the key. Decided from the table alone (nothing
    /// is loaded), so a menu row whose icon the OS does not know never queues an icon lookup.
    /// </summary>
    public static bool HasPicture(string? key, OperatingSystemKind os) => Find(key) is { } icon && os switch
    {
        OperatingSystemKind.Windows => icon.WindowsGlyph is not null,
        OperatingSystemKind.MacOS => icon.MacSymbol is not null,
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

        void Add(string key, char? windows, string? mac, string[] freedesktop) => map[key] = new OsCommandIcon(windows, mac, freedesktop);

        // ── Toolbar commands (File Explorer's command bar, Finder's toolbar) ──
        Add("New", '', "plus.circle", ["list-add-symbolic", "document-new-symbolic", "list-add", "document-new"]); // AddTo
        Add("Cut", '', "scissors", Theme("edit-cut"));
        Add("Copy", '', "doc.on.doc", Theme("edit-copy"));
        Add("Paste", '', "doc.on.clipboard", Theme("edit-paste"));
        Add("Rename", '', "pencil", ["edit-rename-symbolic", "document-edit-symbolic", "edit-rename", "document-edit"]);
        Add("Delete", '', "trash", ["edit-delete-symbolic", "user-trash-symbolic", "edit-delete"]);
        Add("Trash", '', "trash", Theme("user-trash"));
        Add("Share", '', "square.and.arrow.up", ["emblem-shared-symbolic", "document-send-symbolic", "emblem-shared"]);
        Add("Sort", '', "arrow.up.arrow.down", ["view-sort-ascending-symbolic", "view-sort-symbolic", "view-sort-ascending"]);
        Add("Group", '', "square.grid.3x1.below.line.grid.1x2", ["view-group-symbolic", "view-list-tree-symbolic", "view-group"]);
        Add("Layout", '', "list.bullet", ["view-list-details-symbolic", "view-list-symbolic", "view-list-details"]); // BulletedList: Explorer's "View"
        Add("More", '', "ellipsis.circle", ["view-more-symbolic", "open-menu-symbolic", "view-more-horizontal-symbolic", "application-menu"]);
        Add("Properties", '', "info.circle", Theme("document-properties")); // Info
        Add("Info", '', "info.circle", Theme("dialog-information"));
        Add("Download", '', "arrow.down.circle", ["folder-download-symbolic", "download-symbolic"]);
        Add("Upload", '', "arrow.up.circle", ["document-send-symbolic", "upload-symbolic"]);

        // ── Menu commands ──
        Add("Add", '', "plus", Theme("list-add"));
        Add("TabPlus", null, "plus.square.on.square", Theme("tab-new"));
        Add("Window", '', "macwindow", Theme("window-new")); // OpenInNewWindow
        Add("OpenInNew", '', "arrow.up.right.square", Theme("window-new"));
        Add("OpenWith", '', "arrow.up.right.square", Theme("document-open"));
        Add("Back", '', "arrow.left", Theme("go-previous"));
        Add("Forward", '', "arrow.right", Theme("go-next"));
        Add("Up", '', "arrow.up", Theme("go-up"));
        Add("ArrowDown", '', "arrow.down", Theme("go-down"));
        Add("ChevronLeft", '', "chevron.left", Theme("go-previous"));
        Add("ChevronRight", '', "chevron.right", Theme("go-next"));
        Add("Refresh", '', "arrow.clockwise", Theme("view-refresh"));
        Add("History", '', "clock.arrow.circlepath", Theme("document-open-recent"));
        Add("Home", '', "house", Theme("go-home"));
        Add("Search", '', "magnifyingglass", ["edit-find-symbolic", "system-search-symbolic", "edit-find", "system-search"]);
        Add("Undo", '', "arrow.uturn.backward", Theme("edit-undo"));
        Add("Redo", '', "arrow.uturn.forward", Theme("edit-redo"));
        Add("SelectAll", '', "checkmark.circle", Theme("edit-select-all"));
        Add("SelectionOff", '', "circle.slash", Theme("edit-clear"));
        Add("Check", '', "checkmark", Theme("object-select"));
        Add("Close", '', "xmark", Theme("window-close"));
        Add("Pin", '', "pin", Theme("view-pin"));
        Add("Unpin", '', "pin.slash", []);
        Add("Tag", '', "tag", []);
        Add("FolderAdd", '', "folder.badge.plus", Theme("folder-new"));
        Add("Shortcut", '', "link", Theme("insert-link"));
        Add("SendTo", '', "paperplane", Theme("document-send"));
        Add("ContentSave", '', "square.and.arrow.down", Theme("document-save"));
        Add("Terminal", '', "terminal", Theme("utilities-terminal")); // CommandPrompt
        Add("Settings", '', "gearshape", ["preferences-system-symbolic", "emblem-system-symbolic", "preferences-system"]);
        Add("Keyboard", '', "keyboard", Theme("input-keyboard"));
        Add("MapNetworkDrive", '', "network", Theme("network-server")); // MapDrive
        Add("LanDisconnect", '', null, Theme("network-offline")); // DisconnectDrive
        Add("Eject", null, "eject", Theme("media-eject"));
        Add("Shield", '', "lock.shield", Theme("security-high"));
        Add("UserSwitch", '', "person.2", Theme("system-switch-user")); // SwitchUser
        Add("Hidden", '', "eye.slash", ["view-conceal-symbolic", "view-hidden-symbolic", "view-hidden"]); // Hide
        Add("Play", '', "play", Theme("media-playback-start"));
        Add("Pause", '', "pause", Theme("media-playback-pause"));
        Add("Warning", '', "exclamationmark.triangle", Theme("dialog-warning"));
        Add("Error", '', "xmark.octagon", Theme("dialog-error"));

        return map.ToFrozenDictionary(StringComparer.Ordinal);
    }
}
