using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Navigator.Core.Platform;

namespace Navigator.Presentation.Menus;

/// <summary>
/// Brings the operating system's own context menu into a Navigator menu. "Open with" (verb <c>openas</c>) and "Send to"
/// (<c>sendto</c>) become the contents of Navigator's sub-menus of the same name, the commands of a sync client (OneDrive,
/// Dropbox…) get a sub-menu of their own, as in Windows 11's File Explorer; everything else is listed under
/// "Show more options". Entries Navigator already offers itself are filtered out by the shell query
/// (<see cref="NavigatorVerbs"/>), so nothing appears twice.
/// </summary>
public sealed class ShellMenuBridge(IShellMenu menu, Func<nint> ownerWindow, ILogger logger)
{
    public const string OpenWithVerb = "openas";
    public const string SendToVerb = "sendto";

    /// <summary>Explorer's "Share" (the Windows share sheet). Navigator shows its own "Share" entry that runs it.</summary>
    public const string ShareVerb = "Windows.ModernShare";

    /// <summary>Shell verbs that duplicate Navigator commands (open, run as, clipboard, rename, shortcut, terminal…).</summary>
    public static readonly IReadOnlySet<string> NavigatorVerbs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "open", "opennew", "opennewwindow", "opennewprocess", "opencontaining", "explore", "openinfiles",
        "runas", "runasuser", "cut", "copy", "paste", "delete", "rename", "properties", "link",
        "copyaspath", "pintohome", "extract",
        "{9F156763-7844-4DC4-B2B1-901F640F5155}", // Windows Terminal's "Open in Terminal"
    };

    /// <summary>
    /// Labels Windows gives the two availability commands of every sync folder (English and Ukrainian Windows). They carry
    /// no documented verb, and the classic menu lists them flat among the client's other commands; the separators around
    /// them delimit the client's group. In other display languages the commands stay under "Show more options".
    /// </summary>
    private static readonly Dictionary<string, string> AvailabilityGlyphs = new(StringComparer.CurrentCultureIgnoreCase)
    {
        ["Always keep on this device"] = "CloudDownloadOutline",
        ["Завжди зберігати на цьому пристрої"] = "CloudDownloadOutline",
        ["Free up space"] = "CloudOutline",
        ["Звільнити місце"] = "CloudOutline",
    };

    /// <summary>Positions of the sync client's commands in the shell menu: from Start up to, not including, End.</summary>
    private readonly (int Start, int End) _cloudGroup = FindCloudGroup(menu.Items);

    /// <summary>The sub-menu with the sync client's commands; null when the shell offered none for these items.</summary>
    public MenuEntry? CloudMenu(string fallbackTitle)
    {
        var (start, end) = _cloudGroup;
        if (start == end)
            return null;
        var group = new List<ShellMenuItem>(end - start);
        for (var i = start; i < end; i++)
        {
            if (!HasOwnPlace(menu.Items[i]))
                group.Add(menu.Items[i]);
        }

        var client = menu.CloudClientName;
        return new MenuEntry
        {
            Label = client ?? fallbackTitle,
            Glyph = client switch { "OneDrive" => "CloudOneDrive", "Google Drive" => "CloudGoogleDrive", "Dropbox" => "Dropbox", _ => "CloudOutline" },
            Scopes = MenuScope.Anywhere,
            Children = Translate(group),
        };
    }

    private static (int Start, int End) FindCloudGroup(IReadOnlyList<ShellMenuItem> items)
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].IsSeparator || items[i].HasChildren || !AvailabilityGlyphs.ContainsKey(items[i].Label))
                continue;
            int start = i, end = i + 1;
            while (start > 0 && !items[start - 1].IsSeparator)
                start--;
            while (end < items.Count && !items[end].IsSeparator)
                end++;
            return (start, end);
        }

        return (0, 0);
    }

    /// <summary>"Open with", "Send to" and "Share": shown by Navigator's entries of the same name.</summary>
    private static bool HasOwnPlace(ShellMenuItem item)
        => (item.HasChildren && (string.Equals(item.Verb, OpenWithVerb, StringComparison.OrdinalIgnoreCase)
                                 || string.Equals(item.Verb, SendToVerb, StringComparison.OrdinalIgnoreCase)))
           || string.Equals(item.Verb, ShareVerb, StringComparison.OrdinalIgnoreCase);

    /// <summary>The top-level shell entry with this verb, when the shell offered one with a sub-menu.</summary>
    public ShellMenuItem? FindSubmenu(string verb)
    {
        foreach (var item in menu.Items)
        {
            if (item.HasChildren && string.Equals(item.Verb, verb, StringComparison.OrdinalIgnoreCase))
                return item;
        }

        return null;
    }

    /// <summary>Runs the top-level shell entry with this verb; false when the shell offered none or it failed.</summary>
    public async Task<bool> InvokeVerbAsync(string verb)
    {
        foreach (var item in menu.Items)
        {
            if (!item.HasChildren && string.Equals(item.Verb, verb, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    return await menu.InvokeAsync(item, ownerWindow()).ConfigureAwait(true);
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
            }
        }

        return false;
    }

    /// <summary>Entries of a shell sub-menu, filled by the shell on first request.</summary>
    public async Task<IReadOnlyList<MenuEntry>> ChildrenOfAsync(ShellMenuItem parent, CancellationToken cancellationToken)
    {
        var children = await menu.GetChildrenAsync(parent, cancellationToken).ConfigureAwait(false);
        return Translate(children);
    }

    /// <summary>Every entry of the menu, translated (a menu that is a list on its own, such as the Open With handler's).</summary>
    public IReadOnlyList<MenuEntry> Everything() => Translate(menu.Items);

    /// <summary>Everything that belongs under "Show more options".</summary>
    public IReadOnlyList<MenuEntry> Remainder()
    {
        var rest = new List<ShellMenuItem>(menu.Items.Count);
        for (var i = 0; i < menu.Items.Count; i++)
        {
            var isCloudCommand = i >= _cloudGroup.Start && i < _cloudGroup.End;
            if (!isCloudCommand && !HasOwnPlace(menu.Items[i]))
                rest.Add(menu.Items[i]);
        }

        return Translate(rest);
    }

    private List<MenuEntry> Translate(IReadOnlyList<ShellMenuItem> items)
    {
        var entries = new List<MenuEntry>(items.Count);
        foreach (var source in items)
        {
            if (source.IsSeparator)
            {
                entries.Add(MenuEntry.Divider());
                continue;
            }

            var shellItem = source;
            entries.Add(new MenuEntry
            {
                Kind = source.IsChecked ? MenuEntryKind.Toggle : MenuEntryKind.Action,
                Label = source.Label,
                Picture = source.Icon,
                Glyph = source.Icon is null ? AvailabilityGlyphs.GetValueOrDefault(source.Label) : null,
                IsEnabled = source.IsEnabled,
                IsChecked = source.IsChecked,
                Scopes = MenuScope.Anywhere,
                Command = source.HasChildren ? null : new AsyncRelayCommand(() => RunAsync(shellItem)),
                LoadChildren = source.HasChildren ? token => ChildrenOfAsync(shellItem, token) : null,
            });
        }

        PaneMenuComposer.Tidy(entries);
        return entries;
    }

    private async Task RunAsync(ShellMenuItem item)
    {
        try
        {
            if (!await menu.InvokeAsync(item, ownerWindow()).ConfigureAwait(true) && logger.IsEnabled(LogLevel.Debug))
                logger.LogDebug("Shell menu entry {Label} reported failure (or was dismissed)", item.Label);
        }
        catch (OperationCanceledException)
        {
            // The menu was released before the entry ran (window closing); nothing to report.
            if (logger.IsEnabled(LogLevel.Debug))
                logger.LogDebug("Shell menu entry {Label} was cancelled", item.Label);
        }
    }
}

/// <summary>
/// A composed pane menu plus what it holds on to: the shell query started for it and the token that ends its lazy
/// sub-menus. Dispose when the menu closes; the shell handlers are released once any clicked entry has run.
/// </summary>
public sealed class PaneMenu : IDisposable
{
    private readonly CancellationTokenSource _lifetime;
    private readonly Task<IShellMenu?>? _shell;

    public PaneMenu(IReadOnlyList<MenuEntry> entries, CancellationTokenSource lifetime, Task<IShellMenu?>? shell, Task<IReadOnlyList<MenuEntry>>? lateEntries = null)
    {
        Entries = entries;
        _lifetime = lifetime;
        _shell = shell;
        LateEntries = lateEntries;
    }

    public IReadOnlyList<MenuEntry> Entries { get; }

    /// <summary>
    /// Entries of plugins (Windows 11 app commands, Git…), added above "Show more options" when they arrive; null for none.
    /// The task never faults: failing providers contribute nothing.
    /// </summary>
    public Task<IReadOnlyList<MenuEntry>>? LateEntries { get; }

    /// <summary>
    /// The sub-menu of the sync client the items belong to ("OneDrive"), added right above "Show more options" when the
    /// shell menu arrives; empty when there is none, null when the shell was not asked.
    /// </summary>
    public Task<IReadOnlyList<MenuEntry>>? CloudEntries { get; init; }

    public CancellationToken Lifetime => _lifetime.Token;

    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
        _shell?.ContinueWith(static query =>
        {
            if (query.IsCompletedSuccessfully)
                query.Result?.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
