using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Navigator.Core.Platform;

namespace Navigator.Platform.FileLocks;

/// <summary>The part every OS shares: describing the processes found and closing them. Runs off the UI thread.</summary>
internal abstract class ProcessFileLockInspector : IFileLockInspector
{
    /// <summary>The scan gives up here: the user is waiting for the dialog, and a partial answer is better than a late one.</summary>
    private static readonly TimeSpan ScanBudget = TimeSpan.FromSeconds(3);

    /// <summary>How long programs get to close; one that asks about unsaved work simply stays in the list afterwards.</summary>
    private static readonly TimeSpan ExitTimeout = TimeSpan.FromSeconds(5);

    public Task<IReadOnlyList<LockingProcess>> FindAsync(string path, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        return Task.Run<IReadOnlyList<LockingProcess>>(() =>
        {
            var found = new HashSet<int>();
            using (var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                budget.CancelAfter(ScanBudget);
                FindProcessIds(path, found, budget.Token);
            }

            cancellationToken.ThrowIfCancellationRequested();
            found.Remove(Environment.ProcessId);

            var processes = new List<LockingProcess>(found.Count);
            foreach (var id in found)
            {
                if (Describe(id) is { } process)
                    processes.Add(process);
            }

            processes.Sort(static (a, b) => a.CanClose != b.CanClose
                ? b.CanClose.CompareTo(a.CanClose)
                : string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase));
            return processes;
        }, cancellationToken);
    }

    public async Task<bool> CloseAsync(IReadOnlyList<LockingProcess> processes, bool force, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(processes);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ExitTimeout);
        var exits = await Task.WhenAll(processes.Select(p => Task.Run(() => CloseAsync(p, force, timeout.Token), cancellationToken))).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return Array.TrueForAll(exits, static exited => exited);
    }

    /// <summary>Adds the ids of the processes using the item or anything below it; returns early (no exception) when the token fires.</summary>
    protected abstract void FindProcessIds(string path, HashSet<int> found, CancellationToken cancellationToken);

    protected abstract LockingProcessKind KindOf(Process process);

    /// <summary>The program's friendly name, or null.</summary>
    protected virtual string? DisplayNameOf(Process process) => null;

    /// <summary>Asks the program to close; false when there is no way to ask (no window).</summary>
    protected abstract bool RequestClose(Process process);

    private async Task<bool> CloseAsync(LockingProcess target, bool force, CancellationToken cancellationToken)
    {
        if (!target.CanClose || target.Id == Environment.ProcessId)
            return false;
        try
        {
            using var process = Process.GetProcessById(target.Id);
            // Ids are reused: a different start time means the program is gone and this is an unrelated one.
            if (process.StartTime != target.StartTime)
                return true;
            if (force)
                process.Kill();
            else if (!RequestClose(process))
                return false;
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (ArgumentException)
        {
            return true; // not running any more
        }
        catch (InvalidOperationException)
        {
            return true; // exited while it was being asked
        }
        catch (Exception ex) when (ex is Win32Exception or OperationCanceledException or NotSupportedException)
        {
            return false; // runs with higher rights, or did not close in time
        }
    }

    private LockingProcess? Describe(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            var name = process.ProcessName;
            DateTime? started = null;
            try
            {
                started = process.StartTime;
            }
            catch (Exception ex) when (ex is Win32Exception or NotSupportedException)
            {
                // A protected process: listed, but it cannot be closed from here.
            }

            var display = DisplayNameOf(process);
            return new LockingProcess(id, name, string.IsNullOrWhiteSpace(display) ? name : display.Trim(), KindOf(process), started);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or ExternalException)
        {
            return null; // exited meanwhile
        }
    }
}
