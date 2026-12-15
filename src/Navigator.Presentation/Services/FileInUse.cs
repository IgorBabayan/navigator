using Navigator.Core.Operations;
using Navigator.Core.Platform;
using Navigator.Presentation.Localization;

namespace Navigator.Presentation.Services;

/// <summary>
/// The conversation about an item other programs have open: names them, asks them to close, or ends the
/// process the user picked. Nothing is closed or ended without that choice.
/// </summary>
public sealed class FileInUseResolver(IFileLockInspector locks)
{
    /// <summary>Null when no program was found to hold the item: the ordinary error dialog applies.</summary>
    /// <param name="replacedPath">The existing item being replaced, looked at when nothing holds <paramref name="path"/>.</param>
    /// <param name="ask">Shows the dialog (on the UI thread).</param>
    public async Task<ErrorChoice?> ResolveAsync(string path, string? replacedPath, bool canSkip, Func<FileInUseRequest, Task<FileInUseChoice>> ask, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ask);
        var askedToClose = new HashSet<(int, DateTime?)>();
        var acted = false;
        while (true)
        {
            var held = path;
            var processes = await locks.FindAsync(path, cancellationToken).ConfigureAwait(false);
            if (processes.Count == 0 && replacedPath is not null)
            {
                held = replacedPath;
                processes = await locks.FindAsync(replacedPath, cancellationToken).ConfigureAwait(false);
            }

            if (processes.Count == 0)
                return acted ? new ErrorChoice(ErrorResolution.Retry) : null;

            var request = new FileInUseRequest(held, processes, AskedToClose: false, canSkip);
            if (request.Closable.Count > 0 && request.Closable.All(p => askedToClose.Contains((p.Id, p.StartTime))))
                request = request with { AskedToClose = true };

            var choice = await ask(request).ConfigureAwait(false);
            switch (choice.Action)
            {
                case FileInUseAction.ClosePrograms:
                    foreach (var process in request.Closable)
                        askedToClose.Add((process.Id, process.StartTime));
                    acted = true;
                    // Whatever still holds the item is asked about again; when nothing does, the step is repeated.
                    await locks.CloseAsync(request.Closable, force: false, cancellationToken).ConfigureAwait(false);
                    break;
                case FileInUseAction.EndProcess when choice.Process is { CanEnd: true } target:
                    acted = true;
                    await locks.CloseAsync([target], force: true, cancellationToken).ConfigureAwait(false);
                    break;
                case FileInUseAction.Retry:
                    return new ErrorChoice(ErrorResolution.Retry);
                case FileInUseAction.Skip:
                    return new ErrorChoice(ErrorResolution.Skip, choice.ApplyToAll);
                default:
                    return new ErrorChoice(ErrorResolution.Cancel);
            }
        }
    }
}

/// <summary>One program of the dialog; <paramref name="CanEnd"/> shows its "End process" button.</summary>
public sealed record FileInUseProgram(LockingProcess Process, string Text, bool CanEnd);

/// <summary>The words of the "Item in use" dialog.</summary>
public sealed class FileInUseText
{
    private const int MaxListed = 6;

    public FileInUseText(FileInUseRequest request, Localizer localizer)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(localizer);
        Title = localizer["InUse.Title"];
        Message = localizer.Format(request.AskedToClose ? "InUse.StillRunning" : "InUse.Message", Path.GetFileName(request.Path));
        EndButton = localizer["InUse.EndProcess"];
        if (request.Closable.Count > 0 && !request.AskedToClose)
            CloseButton = localizer[request.Closable.Count > 1 ? "InUse.CloseMany" : "InUse.CloseOne"];

        Programs = [.. request.Processes.Take(MaxListed).Select(p =>
            new FileInUseProgram(p, localizer.Format("InUse.Process", p.DisplayName, p.ProcessName, p.Id), p.CanEnd))];
        if (request.Processes.Count > MaxListed)
            More = localizer.Format("InUse.More", request.Processes.Count - MaxListed);
        if (request.Processes.Any(p => !p.CanEnd))
            Note = localizer["InUse.SystemNote"];
    }

    public string Title { get; }

    public string Message { get; }

    public IReadOnlyList<FileInUseProgram> Programs { get; }

    /// <summary>"…and 3 more", when not every program is listed.</summary>
    public string? More { get; }

    public string EndButton { get; }

    /// <summary>Null when no program can be asked to close, or all of them were asked already.</summary>
    public string? CloseButton { get; }

    public string? Note { get; }
}
