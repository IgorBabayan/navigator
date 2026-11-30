using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.Input;
using Navigator.Core.IO;
using Navigator.Core.Navigation;
using Navigator.Core.Platform;

namespace Navigator.Presentation.Panes;

/// <summary>"Paste shortcut" and the right-drag drop's "Create shortcuts here".</summary>
public sealed partial class PaneViewModel
{
    /// <summary>Shortcuts are written by a short-lived helper process on Windows: a few run side by side, not hundreds.</summary>
    private const int ShortcutParallelism = 4;

    /// <summary>Creates, in the shown folder, a shortcut to each item copied to the clipboard (as Explorer's "Paste shortcut").</summary>
    public IAsyncRelayCommand PasteShortcutCommand { get; private set; } = null!;

    private void InitializeShortcutCommands()
        => PasteShortcutCommand = new AsyncRelayCommand(PasteShortcutAsync, () => CanCreateItems && !IsRemote);

    private void RaiseShortcutCommandState() => PasteShortcutCommand.NotifyCanExecuteChanged();

    private async Task PasteShortcutAsync()
    {
        if (CurrentDirectory is not { } destination)
            return;

        ClipboardFileList? clipboard;
        try
        {
            clipboard = await _services.Clipboard.GetFilesAsync().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or ExternalException or TimeoutException)
        {
            await ReportPasteErrorAsync(ex).ConfigureAwait(true);
            return;
        }

        // Like Explorer: only copied items (cut items are about to move, and streamed ones have no path to link to).
        if (clipboard is not { IsCut: false, IsStreamed: false, Paths.Count: > 0 } content)
            return;
        await CreateShortcutsInAsync(content.Paths, destination).ConfigureAwait(true);
    }

    /// <summary>
    /// Creates one shortcut per item in <paramref name="destination"/>, named "item - Shortcut" (unique in the folder).
    /// Server items and server folders are skipped: a shortcut needs a local target and a local place.
    /// </summary>
    public async Task CreateShortcutsInAsync(IReadOnlyList<string> targets, string destination)
    {
        ArgumentNullException.ThrowIfNull(targets);
        if (string.IsNullOrEmpty(destination) || RemoteUri.IsRemote(destination))
            return;
        var local = targets.Where(t => !string.IsNullOrEmpty(t) && !RemoteUri.IsRemote(t)).ToList();
        if (local.Count == 0)
            return;

        var localizer = _services.Localizer;
        var launcher = _services.Launcher;
        var pattern = localizer["Item.ShortcutName"];
        var culture = localizer.Culture;
        var extension = launcher.ShortcutExtension;

        // One stat per name candidate, off the UI thread (the destination may be a slow share).
        var plan = await Task.Run(() => ShortcutNaming.Plan(local, destination, name => string.Format(culture, pattern, name), extension,
            p => File.Exists(p) || Directory.Exists(p) || Path.Exists(p))).ConfigureAwait(true);

        var results = new bool[plan.Count];
        using (var gate = new SemaphoreSlim(ShortcutParallelism))
        {
            await Task.WhenAll(plan.Select(async (shortcut, index) =>
            {
                await gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    results[index] = await launcher.CreateShortcutAsync(shortcut.Target, shortcut.ShortcutPath).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    results[index] = false;
                }
                finally
                {
                    gate.Release();
                }
            })).ConfigureAwait(true);
        }

        var created = new List<string>(plan.Count);
        var failed = new List<string>();
        for (var i = 0; i < plan.Count; i++)
        {
            if (results[i])
                created.Add(plan[i].ShortcutPath);
            else
                failed.Add(ShortcutNaming.DisplayName(plan[i].Target));
        }

        if (created.Count > 0 && PathUtil.AreEqual(destination, CurrentDirectory))
            SelectWhenAvailable([.. created]);
        if (failed.Count > 0)
        {
            await _services.Dialogs.ShowMessageAsync(localizer["Error.OperationTitle"],
                localizer.Format("Error.ShortcutFailed", string.Join(", ", failed))).ConfigureAwait(true);
        }
    }
}
