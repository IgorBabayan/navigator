using Navigator.Core.Operations;
using Navigator.Core.Platform;
using Navigator.Presentation.Localization;

namespace Navigator.Presentation.Services;

/// <summary>
/// The conversation about an item other programs have open: names them, asks them to close, and offers to end the ones
/// that stay. A program is never ended without a second, explicit question.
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
                return askedToClose.Count > 0 ? new ErrorChoice(ErrorResolution.Retry) : null;

            // Only programs that have had their chance to save and close can be ended.
            var request = new FileInUseRequest(held, processes, Force: false, canSkip);
            if (request.Closable.Count > 0 && request.Closable.All(p => askedToClose.Contains((p.Id, p.StartTime))))
                request = request with { Force = true };

            var choice = await ask(request).ConfigureAwait(false);
            switch (choice.Action)
            {
                case FileInUseAction.ClosePrograms:
                    foreach (var process in request.Closable)
                        askedToClose.Add((process.Id, process.StartTime));
                    // Services and Explorer may still hold the item; the retried step then asks again.
                    if (await locks.CloseAsync(request.Closable, request.Force, cancellationToken).ConfigureAwait(false))
                        return new ErrorChoice(ErrorResolution.Retry);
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

/// <summary>The words of the "Item in use" dialog.</summary>
public sealed class FileInUseText
{
    private const int MaxListed = 6;

    public FileInUseText(FileInUseRequest request, Localizer localizer)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(localizer);
        var many = request.Closable.Count > 1;
        Title = localizer["InUse.Title"];
        Message = localizer.Format(request.Force ? "InUse.StillRunning" : "InUse.Message", Path.GetFileName(request.Path));
        if (request.Closable.Count > 0)
            CloseButton = localizer[(request.Force, many) switch
            {
                (true, true) => "InUse.EndMany",
                (true, false) => "InUse.EndOne",
                (false, true) => "InUse.CloseMany",
                _ => "InUse.CloseOne",
            }];
        if (request.Closable.Count < request.Processes.Count)
            Note = localizer["InUse.SystemNote"];

        var programs = new List<string>(MaxListed + 1);
        foreach (var process in request.Processes.Take(MaxListed))
            programs.Add(localizer.Format("InUse.Process", process.DisplayName, process.ProcessName, process.Id));
        if (request.Processes.Count > MaxListed)
            programs.Add(localizer.Format("InUse.More", request.Processes.Count - MaxListed));
        Programs = programs;
    }

    public string Title { get; }

    public string Message { get; }

    public IReadOnlyList<string> Programs { get; }

    /// <summary>Null when nothing in the list can be closed by Navigator.</summary>
    public string? CloseButton { get; }

    public string? Note { get; }
}
