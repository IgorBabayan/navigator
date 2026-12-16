using System.Runtime.CompilerServices;
using Navigator.Core.IO;
using Navigator.Core.Navigation;
using Navigator.Core.Platform;
using Navigator.Plugins;

namespace Navigator.Plugin.CloudSync;

/// <summary>
/// Cloud sync folders: the sync folders of OneDrive, Dropbox, iCloud Drive, Google Drive and others in the sidebar's
/// Cloud group, and their items' sync state before their names and in a "Status" column. Initialization only registers
/// contributions; sync folders are looked up when the sidebar or a folder needs them.
/// </summary>
public sealed class CloudSyncPlugin : INavigatorPlugin, IDisposable
{
    internal const string SidebarPreference = "sidebar";
    internal const string BadgesPreference = "badges";

    private SyncFoldersSection? _section;

    public void Initialize(IPluginContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var text = new PluginStrings(typeof(CloudSyncPlugin).Assembly, () => context.Language);
        var preferences = new PluginPreferences(() => context.DataDirectory);
        var locator = new SyncRootLocator();
        _section = new SyncFoldersSection(context, locator, preferences, text);
        var decorator = new CloudSyncDecorator(locator, preferences, text, OperatingSystem.IsWindows() ? new ShellSyncStateReader() : null);
        context.AddSidebarSection(_section);
        context.AddFolderDecorator(decorator);
        context.SetSettingsPage(new CloudSyncSettingsPage(locator, preferences, text));
    }

    public void Dispose() => _section?.Dispose();
}

/// <summary>The sync folders, in the sidebar's Cloud group (before the cloud accounts of other plugins).</summary>
internal sealed class SyncFoldersSection : IPluginSidebarSection, IPluginSidebarGroupMember, IDisposable
{
    private readonly IPluginContext _context;
    private readonly SyncRootLocator _locator;
    private readonly PluginPreferences _preferences;
    private readonly PluginStrings _text;

    public SyncFoldersSection(IPluginContext context, SyncRootLocator locator, PluginPreferences preferences, PluginStrings text)
    {
        _context = context;
        _locator = locator;
        _preferences = preferences;
        _text = text;
        // New drives and mounts are also when sync clients tend to appear or move: cheap to look again then.
        _context.Volumes.VolumesChanged += OnVolumesChanged;
        _preferences.Changed += OnPreferencesChanged;
    }

    public string Id => "cloudsync";

    public string GroupId => PluginSidebarGroups.Cloud;

    public string Title => _text["CloudSync.Section"];

    public string IconKey => "CloudSync";

    public string? SystemIconKey => null;

    public int Order => 5;

    public bool ShowWhenEmpty => false;

    public IReadOnlyList<PluginCommand> Commands => [];

    public event EventHandler? Changed;

    public ValueTask<IReadOnlyList<PluginSidebarEntry>> GetEntriesAsync(CancellationToken cancellationToken)
    {
        if (!_preferences.GetBool(CloudSyncPlugin.SidebarPreference, true))
            return ValueTask.FromResult<IReadOnlyList<PluginSidebarEntry>>([]);
        var entries = new List<PluginSidebarEntry>();
        foreach (var root in _locator.GetRoots())
        {
            entries.Add(new PluginSidebarEntry("sync:" + root.Path, root.DisplayName, IconOf(root.Provider), Location.Folder(root.Path), root.Path,
                // The shell draws a sync root with its client's icon (OneDrive's cloud, Dropbox's box…).
                OperatingSystem.IsWindows() ? Navigator.Core.Platform.SystemIconKey.ForPath(root.Path) : null));
        }

        return ValueTask.FromResult<IReadOnlyList<PluginSidebarEntry>>(entries);
    }

    public Task ExecuteAsync(string commandId, PluginSidebarEntry? entry, CancellationToken cancellationToken) => Task.CompletedTask;

    internal static string IconOf(CloudProvider provider) => provider switch
    {
        CloudProvider.OneDrive => "MicrosoftOnedrive",
        CloudProvider.Dropbox => "Dropbox",
        CloudProvider.ICloud => "AppleIcloud",
        CloudProvider.GoogleDrive => "GoogleDrive",
        _ => "Cloud",
    };

    private void OnVolumesChanged(object? sender, EventArgs e)
    {
        _locator.Invalidate();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void OnPreferencesChanged(object? sender, EventArgs e) => Changed?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        _context.Volumes.VolumesChanged -= OnVolumesChanged;
        _preferences.Changed -= OnPreferencesChanged;
    }
}

/// <summary>Sync state of the items of a sync folder: an icon before the name and the "Status" column, like File Explorer.</summary>
internal sealed class CloudSyncDecorator : IFolderDecorator
{
    public const string StatusColumn = "status";
    private const int LongestRecheckPause = 30_000;

    private readonly ISyncStateReader? _shellStates;
    private readonly int _recheckPause;

    private readonly SyncRootLocator _locator;
    private readonly PluginPreferences _preferences;
    private readonly PluginStrings _text;

    /// <param name="shellStates">Reads the states only the shell knows; null where there is no such shell.</param>
    /// <param name="recheckPause">Milliseconds before unsettled items are asked about again for the first time.</param>
    public CloudSyncDecorator(SyncRootLocator locator, PluginPreferences preferences, PluginStrings text, ISyncStateReader? shellStates = null, int recheckPause = 2000)
    {
        _shellStates = shellStates;
        _recheckPause = recheckPause;
        _locator = locator;
        _preferences = preferences;
        _text = text;
        _preferences.Changed += (_, _) => Changed?.Invoke(this, FolderDecorationsChangedEventArgs.Everywhere);
    }

    public string Id => "cloudsync";

    public IReadOnlyList<PluginColumn> Columns => [new(StatusColumn, _text["CloudSync.Column.Status"], 190)];

    public event EventHandler<FolderDecorationsChangedEventArgs>? Changed;

    public bool AppliesTo(string folderPath) => _locator.FindRoot(folderPath) is not null;

    /// <summary>
    /// First what the listing itself tells (no I/O on Windows), then what only the shell knows: pending, syncing and failed
    /// items. Those are asked about again, less and less often, until they settle or the user navigates away: a finished
    /// sync changes nothing in the file that would announce it.
    /// </summary>
    public async IAsyncEnumerable<FolderDecoration> DecorateAsync(FolderDecorationRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.Yield(); // a folder may hold thousands of items: never on the caller's thread
        var showIcons = _preferences.GetBool(CloudSyncPlugin.BadgesPreference, true);
        var looks = new Dictionary<SyncState, ItemDecoration>(); // one decoration per state, shared by every item in it
        ItemDecoration LookOf(SyncState state)
        {
            if (looks.TryGetValue(state, out var known))
                return known;
            var text = _text["CloudSync.State." + state];
            return looks[state] = new ItemDecoration
            {
                NameIcon = showIcons ? IconOf(state, text) : null,
                Cells = new Dictionary<string, string>(1, StringComparer.Ordinal) { [StatusColumn] = text },
            };
        }

        var items = new Dictionary<string, ItemDecoration>(request.Entries.Count, StringComparer.Ordinal);
        var checkedSoFar = 0;
        foreach (var entry in request.Entries)
        {
            if ((++checkedSoFar & 255) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            items[entry.Name] = LookOf(SyncStates.Of(entry));
        }

        yield return new FolderDecoration { Items = items };
        if (_shellStates is null)
            yield break;

        var shown = new Dictionary<string, SyncState>(StringComparer.Ordinal); // only where the shell disagreed
        var asking = request.Entries;
        for (var pause = _recheckPause; asking.Count > 0; pause = Math.Min(pause * 2, LongestRecheckPause))
        {
            var started = Environment.TickCount64;
            var unsettled = new List<FileEntry>();
            await foreach (var batch in _shellStates.ReadAsync(asking, cancellationToken).ConfigureAwait(false))
            {
                Dictionary<string, ItemDecoration>? changes = null;
                foreach (var (entry, value) in batch)
                {
                    var listed = SyncStates.Of(entry);
                    var state = SyncStates.FromShellState(value) ?? listed;
                    if (SyncStates.IsUnsettled(state))
                        unsettled.Add(entry);
                    if (state == shown.GetValueOrDefault(entry.Name, listed))
                        continue;
                    shown[entry.Name] = state;
                    (changes ??= new Dictionary<string, ItemDecoration>(StringComparer.Ordinal))[entry.Name] = LookOf(state);
                }

                if (changes is not null)
                    yield return new FolderDecoration { Items = changes };
            }

            asking = unsettled;
            // Thousands of uploading files take a while to ask about: never spend more than a fifth of the time on it.
            if (asking.Count > 0)
                await Task.Delay((int)Math.Min(Math.Max(pause, (Environment.TickCount64 - started) * 4), int.MaxValue), cancellationToken).ConfigureAwait(false);
        }
    }

    public Task ExecuteAsync(string commandId, string folderPath, CancellationToken cancellationToken) => Task.CompletedTask;

    internal static PluginNameIcon? IconOf(SyncState state, string? toolTip = null) => state switch
    {
        SyncState.OnlineOnly => new("CloudOutline", Blue, toolTip),
        SyncState.Local => new("CheckCircleOutline", Green, toolTip),
        SyncState.AlwaysAvailable => new("CheckCircle", Green, toolTip),
        SyncState.Downloading or SyncState.Syncing or SyncState.SyncPending => new("Sync", Blue, toolTip),
        SyncState.Error => new("CloseCircle", "#DC2626", toolTip),
        SyncState.Warning => new("Alert", "#D97706", toolTip),
        SyncState.Excluded => new("MinusCircleOutline", "#808080", toolTip),
        _ => null,
    };

    private const string Blue = "#3B82F6";
    private const string Green = "#16A34A";
}

/// <summary>Settings → Plugins → Cloud sync folders.</summary>
internal sealed class CloudSyncSettingsPage : IPluginSettingsPage
{
    private readonly SyncRootLocator _locator;
    private readonly PluginPreferences _preferences;
    private readonly PluginStrings _text;

    public CloudSyncSettingsPage(SyncRootLocator locator, PluginPreferences preferences, PluginStrings text)
    {
        _locator = locator;
        _preferences = preferences;
        _text = text;
        _preferences.Changed += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
    }

    public event EventHandler? Changed;

    public IReadOnlyList<PluginSetting> GetSettings()
    {
        var roots = _locator.GetRoots();
        var found = roots.Count == 0 ? _text["CloudSync.Settings.NoneFound"] : string.Join(Environment.NewLine, roots.Select(r => $"{r.DisplayName} — {r.Path}"));
        return
        [
            new PluginSetting("found", PluginSettingKind.Info, _text["CloudSync.Settings.Found"], found),
            new PluginSetting(CloudSyncPlugin.SidebarPreference, PluginSettingKind.Toggle, _text["CloudSync.Settings.Sidebar"], _text["CloudSync.Settings.SidebarHint"])
            {
                IsOn = _preferences.GetBool(CloudSyncPlugin.SidebarPreference, true),
            },
            new PluginSetting(CloudSyncPlugin.BadgesPreference, PluginSettingKind.Toggle, _text["CloudSync.Settings.Badges"], _text["CloudSync.Settings.BadgesHint"])
            {
                IsOn = _preferences.GetBool(CloudSyncPlugin.BadgesPreference, true),
            },
            new PluginSetting("rescan", PluginSettingKind.Action, _text["CloudSync.Settings.Rescan"], _text["CloudSync.Settings.RescanHint"]) { ActionText = _text["CloudSync.Settings.RescanButton"] },
        ];
    }

    public Task ApplyAsync(string settingId, bool? value, CancellationToken cancellationToken)
    {
        switch (settingId)
        {
            case CloudSyncPlugin.SidebarPreference or CloudSyncPlugin.BadgesPreference when value is { } on:
                _preferences.SetBool(settingId, on);
                break;
            case "rescan":
                _locator.Invalidate();
                Changed?.Invoke(this, EventArgs.Empty);
                break;
        }

        return Task.CompletedTask;
    }
}
