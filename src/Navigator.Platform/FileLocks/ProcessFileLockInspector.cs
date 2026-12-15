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
        var exits = await Task.WhenAll(processes.Select(p => Task.Run(() => CloseAsync(p, force, cancellationToken), cancellationToken))).ConfigureAwait(false);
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

    /// <summary>Ends a process Navigator has no right to end itself, after the system asked for permission; false when declined.</summary>
    protected virtual Task<bool> EndElevatedAsync(int processId, CancellationToken cancellationToken) => Task.FromResult(false);

    private async Task<bool> CloseAsync(LockingProcess target, bool force, CancellationToken cancellationToken)
    {
        if (!(force ? target.CanEnd : target.CanClose) || target.Id == Environment.ProcessId)
            return false;
        try
        {
            using var process = Process.GetProcessById(target.Id);
            if (!IsSame(process, target))
                return true;
            if (!force)
                return RequestClose(process) && await WaitForExitAsync(target, cancellationToken).ConfigureAwait(false);

            try
            {
                process.Kill();
            }
            catch (Win32Exception)
            {
                if (!await EndElevatedAsync(target.Id, cancellationToken).ConfigureAwait(false))
                    return false;
            }

            return await WaitForExitAsync(target, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return true; // not running any more
        }
        catch (Exception ex) when (ex is Win32Exception or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Ids are reused: another name or start time means the program is gone and this is an unrelated one. The start
    /// time of a process with higher rights cannot be read, so there the name alone has to do.
    /// </summary>
    private static bool IsSame(Process process, LockingProcess target)
        => string.Equals(process.ProcessName, target.ProcessName, StringComparison.Ordinal)
           && (target.StartTime is null || process.StartTime == target.StartTime);

    /// <summary>Looks the process up again instead of waiting on a handle, which processes with higher rights refuse.</summary>
    private static async Task<bool> WaitForExitAsync(LockingProcess target, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                using var process = Process.GetProcessById(target.Id);
                if (!IsSame(process, target))
                    return true;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return true;
            }

            if (Stopwatch.GetElapsedTime(started) > ExitTimeout)
                return false;
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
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
                // Runs with higher rights: it cannot be asked to close, only ended with permission.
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
