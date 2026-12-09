using Navigator.Core.Sorting;

namespace Navigator.Core.Settings;

public enum ThemeMode
{
    /// <summary>Light or dark as the OS is set, high contrast too when the OS asks for it.</summary>
    System,
    Light,
    Dark,
    /// <summary>White on black, solid surfaces and strong borders (WCAG AAA text contrast).</summary>
    HighContrastDark,
    /// <summary>Black on white, solid surfaces and strong borders (WCAG AAA text contrast).</summary>
    HighContrastLight,
}

public enum BackdropMaterial
{
    None,
    Mica,
    Acrylic,
}

public enum InterfaceDensity
{
    Compact,
    Standard,
    Comfortable,
}

public enum AnimationLevel
{
    Full,
    Reduced,
    Off,
}

public enum StartupBehavior
{
    OpenHome,
    RestoreSession,
    OpenSpecificLocations,
}

public enum FolderLayout
{
    Details,
    List,
    Tiles,
    SmallIcons,
    MediumIcons,
    LargeIcons,
    ExtraLargeIcons,
    Columns,

    /// <summary>Explorer's "Content": one item per row with a large icon, the type and in-file details, date and size.</summary>
    Content,
}

public enum UpdateChannel
{
    Stable,
    Prerelease,
}

public enum LogVerbosity
{
    Error,
    Warning,
    Information,
    Debug,
}

/// <summary>
/// Persistent user settings. Every property has a safe default so that a missing or partially
/// corrupt file still produces a working configuration. Bump <see cref="CurrentSchemaVersion"/>
/// and add an <see cref="ISettingsMigration"/> whenever a stored shape changes incompatibly.
/// </summary>
public sealed class AppSettings
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    public AppearanceSettings Appearance { get; set; } = new();

    public GeneralSettings General { get; set; } = new();

    public SidebarSettings Sidebar { get; set; } = new();

    public FilesAndFoldersSettings FilesAndFolders { get; set; } = new();

    public FileOperationSettings Operations { get; set; } = new();

    public SearchSettings Search { get; set; } = new();

    public PerformanceSettings Performance { get; set; } = new();

    public UpdateSettings Updates { get; set; } = new();

    public AdvancedSettings Advanced { get; set; } = new();

    /// <summary>Command id → key gestures ("Ctrl+Shift+T"). Only overrides of the defaults are stored.</summary>
    public Dictionary<string, List<string>> KeyBindings { get; set; } = [];

    public List<TagDefinition> Tags { get; set; } =
    [
        new() { Id = "red", Name = "Red", Color = "#E74856" },
        new() { Id = "orange", Name = "Orange", Color = "#F7630C" },
        new() { Id = "yellow", Name = "Yellow", Color = "#FCE100" },
        new() { Id = "green", Name = "Green", Color = "#16C60C" },
        new() { Id = "blue", Name = "Blue", Color = "#0078D4" },
        new() { Id = "purple", Name = "Purple", Color = "#886CE4" },
    ];
}

public sealed class AppearanceSettings
{
    public ThemeMode Theme { get; set; } = ThemeMode.System;

    /// <summary>"#RRGGBB" or null to follow the system accent color.</summary>
    public string? AccentColor { get; set; }

    /// <summary>"#RRGGBB" overriding the window background, or null for the theme default.</summary>
    public string? BackgroundColor { get; set; }

    public BackdropMaterial Backdrop { get; set; } = BackdropMaterial.Mica;

    /// <summary>0 = opaque, 1 = maximum see-through for the backdrop tint.</summary>
    public double Transparency { get; set; } = 0.5;

    public string? BackgroundImagePath { get; set; }

    public double BackgroundImageOpacity { get; set; } = 0.2;

    public InterfaceDensity Density { get; set; } = InterfaceDensity.Standard;

    public AnimationLevel Animations { get; set; } = AnimationLevel.Full;

    /// <summary>Null = platform UI font.</summary>
    public string? FontFamily { get; set; }

    public double FontScale { get; set; } = 1.0;

    public bool ShowToolbarLabels { get; set; } = true;

    /// <summary>
    /// Toolbar buttons as arranged by the user (Settings → Appearance → Toolbar), in display order. Empty means the
    /// default arrangement; ids the current version does not know are ignored, new buttons appear in their default slot.
    /// </summary>
    public List<ToolbarItemSetting> ToolbarItems { get; set; } = [];
}

public sealed class ToolbarItemSetting
{
    public string Id { get; set; } = string.Empty;

    public bool IsVisible { get; set; } = true;
}

public sealed class GeneralSettings
{
    /// <summary>"system", "en" or "uk".</summary>
    public string Language { get; set; } = "system";

    public StartupBehavior Startup { get; set; } = StartupBehavior.OpenHome;

    public List<string> StartupLocations { get; set; } = [];

    public bool OpenFoldersInNewTab { get; set; }

    public bool ConfirmCloseWithMultipleTabs { get; set; } = true;

    /// <summary>
    /// Keep the process (and its notification-area icon) alive after the last window closes, so the global shortcut
    /// opens a window instantly instead of only working while a window is open.
    /// </summary>
    public bool KeepRunningInBackground { get; set; }

    /// <summary>
    /// The global shortcut also opens Navigator while it is not running: a small agent started at sign-in holds the key
    /// (GNOME on Wayland: a desktop shortcut). On by default; turning it off removes the agent and its login item.
    /// </summary>
    public bool GlobalShortcutWhenClosed { get; set; } = true;

    public bool ShowHomeQuickAccess { get; set; } = true;

    public bool ShowHomeDrives { get; set; } = true;

    public bool ShowHomeTags { get; set; } = true;

    public bool ShowHomeRecentFiles { get; set; } = true;

    /// <summary>Quick access (Home) and the taskbar jump list also list the folders opened most often. Off stops recording visits.</summary>
    public bool ShowFrequentFolders { get; set; } = true;

    public bool ShowOpenInNewWindowInContextMenu { get; set; } = true;

    public bool ShowCopyPathInContextMenu { get; set; } = true;

    public bool ShowOpenTerminalInContextMenu { get; set; } = true;

    public bool ShowOpenInNewTabInContextMenu { get; set; } = true;

    public bool ShowOpenInOtherPaneInContextMenu { get; set; } = true;

    public bool ShowCreateFolderWithSelectionInContextMenu { get; set; } = true;

    public bool ShowCreateShortcutInContextMenu { get; set; } = true;

    /// <summary>The Compress and Extract sub-menus.</summary>
    public bool ShowCompressionInContextMenu { get; set; } = true;

    public bool ShowSendToInContextMenu { get; set; } = true;

    public bool ShowPinToSidebarInContextMenu { get; set; } = true;

    public bool ShowEditTagsInContextMenu { get; set; } = true;

    public string? CodeEditorCommand { get; set; }

    /// <summary>Addresses typed into the omnibar, most recent first (its history drop-down); bounded by the omnibar.</summary>
    public List<string> AddressHistory { get; set; } = [];
}

public sealed class SidebarSettings
{
    public bool IsVisible { get; set; } = true;

    public double Width { get; set; } = 240;

    public bool ShowQuickAccess { get; set; } = true;

    public bool ShowDrives { get; set; } = true;

    public bool ShowNetwork { get; set; } = true;

    /// <summary>The "Cloud" group (Google Drive, OneDrive… accounts), shown while a cloud plugin is installed.</summary>
    public bool ShowCloud { get; set; } = true;

    public bool ShowTags { get; set; } = true;

    public bool ShowTrash { get; set; } = true;

    /// <summary>Gallery: every picture and video of the Pictures folders in one view, newest first.</summary>
    public bool ShowGallery { get; set; } = true;

    /// <summary>The Libraries group (Windows): Documents, Music, Pictures, Videos and libraries the user made.</summary>
    public bool ShowLibraries { get; set; } = true;

    /// <summary>The Drives tree follows the active pane, expanding down to its folder ("Expand to open folder").</summary>
    public bool ExpandTreeToCurrentFolder { get; set; }

    /// <summary>User pinned folders in display order. Null on first run means "use the platform defaults".</summary>
    public List<string>? PinnedFolders { get; set; }

    public List<string> CollapsedSections { get; set; } = [];
}

public sealed class FilesAndFoldersSettings
{
    public bool ShowHiddenItems { get; set; }

    public bool ShowProtectedSystemItems { get; set; }

    public bool ShowDotFiles { get; set; }

    public bool ShowFileExtensions { get; set; } = true;

    /// <summary>Rows show the operating system's icon for each file type and for folders (Navigator's own icons otherwise).</summary>
    public bool UseSystemIcons { get; set; } = true;

    public bool ShowThumbnails { get; set; } = true;

    /// <summary>
    /// Thumbnails of videos, PDFs, Office documents and album art (made by the platform's thumbnailers, kept in the disk
    /// cache). Shown in icon and tile layouts only; the details and list layouts keep the type icon.
    /// </summary>
    public bool ShowMediaThumbnails { get; set; } = true;

    /// <summary>What the space bar opens for the selected item.</summary>
    public Platform.QuickLookProvider QuickLook { get; set; } = Platform.QuickLookProvider.Automatic;

    public bool ShowCheckBoxes { get; set; }

    public bool OpenItemsWithSingleClick { get; set; }

    public bool DoubleClickEmptyAreaGoesUp { get; set; } = true;

    /// <summary>Folder Options → "Hide empty drives": card readers and disc drives without media are left out.</summary>
    public bool HideEmptyDrives { get; set; } = true;

    /// <summary>Folder Options → names of encrypted files in green and of compressed (NTFS) files in blue.</summary>
    public bool ShowEncryptedOrCompressedInColor { get; set; }

    /// <summary>Folder Options → "Display the full path in the title bar" (the window title the taskbar shows).</summary>
    public bool ShowFullPathInTitleBar { get; set; }

    /// <summary>Double-clicking a ZIP archive browses it like a folder (read-only) instead of opening it in another app.</summary>
    public bool OpenZipAsFolder { get; set; } = true;

    /// <summary>Spring-loaded folders: resting a dragged item on a folder opens it (and expands it in the folder tree).</summary>
    public bool OpenFoldersOnDragHover { get; set; } = true;

    public bool CalculateFolderSizes { get; set; }

    public bool ConfirmDelete { get; set; } = true;

    public bool ShowFileTagsColumn { get; set; } = true;

    public FolderLayout DefaultLayout { get; set; } = FolderLayout.Details;

    /// <summary>Item size chosen with the layout flyout's slider, per kind of layout (see <c>LayoutSizing</c>).</summary>
    public LayoutSizeSettings LayoutSizes { get; set; } = new();

    public SortColumn DefaultSortColumn { get; set; } = SortColumn.Name;

    public SortDirection DefaultSortDirection { get; set; } = SortDirection.Ascending;

    /// <summary>False = "mixed sorting": folders sorted together with files.</summary>
    public bool ListFoldersFirst { get; set; } = true;

    public GroupBy DefaultGroupBy { get; set; } = GroupBy.None;

    public bool RememberViewPerFolder { get; set; } = true;

    /// <summary>Per-folder layout/sort preferences keyed by folder path. Bounded by <see cref="FolderViewPreferences"/>.</summary>
    public Dictionary<string, FolderViewPreference> FolderViews { get; set; } = [];

    /// <summary>"Optimize this folder for" (Properties → Customize), by folder path.</summary>
    public Dictionary<string, FolderTemplateSetting> FolderTemplates { get; set; } = [];

    public List<ColumnSetting> Columns { get; set; } =
    [
        new() { Id = "name", Width = 320, IsVisible = true },
        new() { Id = "modified", Width = 170, IsVisible = true },
        new() { Id = "type", Width = 140, IsVisible = true },
        new() { Id = "size", Width = 100, IsVisible = true },
        new() { Id = "created", Width = 170, IsVisible = false },
        new() { Id = "tags", Width = 120, IsVisible = true },
        new() { Id = "accessed", Width = 170, IsVisible = false },
        new() { Id = "attributes", Width = 90, IsVisible = false },
        new() { Id = "dimensions", Width = 110, IsVisible = false },
        new() { Id = "length", Width = 90, IsVisible = false },
        new() { Id = "authors", Width = 160, IsVisible = false },
    ];

    /// <summary>
    /// Widths and visibility of columns that plugins fill ("git.status"), by "{decorator id}.{column id}"; a column the
    /// user never touched is absent and uses the plugin's defaults. Bounded by <see cref="MaxPluginColumns"/>.
    /// </summary>
    public List<ColumnSetting> PluginColumns { get; set; } = [];

    public const int MaxPluginColumns = 64;
}

/// <summary>
/// Slider positions of the layout flyout, 0 = smallest. Details, list, cards and columns have five sizes (2 = the
/// standard one, following Settings → Appearance → Density), content three, grid four (the four icon layouts).
/// </summary>
public sealed class LayoutSizeSettings
{
    public int Details { get; set; } = 2;

    public int List { get; set; } = 2;

    public int Cards { get; set; } = 2;

    public int Content { get; set; } = 1;

    /// <summary>The icon size the Grid button opens (small, medium, large, extra large).</summary>
    public int Grid { get; set; } = 1;

    public int Columns { get; set; } = 2;
}

public sealed class FolderViewPreference
{
    public FolderLayout Layout { get; set; }

    public SortColumn SortColumn { get; set; }

    public SortDirection SortDirection { get; set; }

    public GroupBy GroupBy { get; set; }

    public DateTimeOffset LastUsed { get; set; }
}

public sealed class ColumnSetting
{
    public string Id { get; set; } = string.Empty;

    public double Width { get; set; }

    public bool IsVisible { get; set; } = true;
}

public sealed class FileOperationSettings
{
    public int MaxConcurrentOperations { get; set; } = 2;

    public bool VerifyMovedFileContents { get; set; }

    public bool ShowOperationCompletedNotification { get; set; } = true;
}

public sealed class SearchSettings
{
    public bool IncludeSubfolders { get; set; } = true;

    public bool SearchFileContents { get; set; }

    public int MaxResults { get; set; } = 5000;

    public bool KeepHistory { get; set; } = true;

    public List<string> History { get; set; } = [];

    /// <summary>Searches kept in the sidebar ("Saved searches"), in the order they were saved. At most <see cref="MaxSaved"/>.</summary>
    public List<SavedSearch> Saved { get; set; } = [];

    public const int MaxSaved = 50;
}

/// <summary>A search the user saved: its query (words and filters) run again in <see cref="Root"/> when opened.</summary>
public sealed class SavedSearch
{
    public string Name { get; set; } = string.Empty;

    public string Root { get; set; } = string.Empty;

    public string Query { get; set; } = string.Empty;
}

public sealed class PerformanceSettings
{
    public int ThumbnailMemoryCacheMegabytes { get; set; } = 128;

    public int ThumbnailDiskCacheMegabytes { get; set; } = 512;

    public int DirectoryCacheEntries { get; set; } = 32;

    public int MaxBackgroundWorkers { get; set; } = 2;
}

public sealed class UpdateSettings
{
    public bool CheckOnStartup { get; set; } = true;

    /// <summary>0 disables periodic checks.</summary>
    public int CheckIntervalHours { get; set; } = 24;

    public UpdateChannel Channel { get; set; } = UpdateChannel.Stable;

    public string? SkippedVersion { get; set; }
}

public sealed class AdvancedSettings
{
    public LogVerbosity LogLevel { get; set; } = LogVerbosity.Information;

    public bool ShowPerformanceOverlay { get; set; }
}

public sealed class TagDefinition
{
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string Color { get; set; } = "#808080";
}
