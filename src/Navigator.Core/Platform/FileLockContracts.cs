namespace Navigator.Core.Platform;

public enum LockingProcessKind
{
    /// <summary>A program of the user; Navigator can ask it to close.</summary>
    Application,

    /// <summary>A background service: there is no window to ask, but its process can be ended.</summary>
    Service,

    /// <summary>Part of the system or the desktop (Explorer, session processes); never closed.</summary>
    System,
}

/// <summary>A process that has an item, or something inside it, open.</summary>
/// <param name="DisplayName">The program's own name ("VMware Workstation"), or the process name when it has none.</param>
/// <param name="StartTime">Identifies the process together with the id, which the system reuses. Null when it cannot be read.</param>
public sealed record LockingProcess(int Id, string ProcessName, string DisplayName, LockingProcessKind Kind, DateTime? StartTime)
{
    /// <summary>It can be asked to close.</summary>
    public bool CanClose => Kind == LockingProcessKind.Application && StartTime is not null;

    /// <summary>It can be ended; the desktop and system processes never are.</summary>
    public bool CanEnd => Kind != LockingProcessKind.System;
}

/// <summary>Finds and closes the programs that keep a file or folder from being moved, renamed or deleted.</summary>
public interface IFileLockInspector
{
    /// <summary>
    /// The processes using <paramref name="path"/> or, for a folder, anything below it; Navigator itself is never listed.
    /// Bounded in time: in a very large folder the result may be incomplete.
    /// </summary>
    Task<IReadOnlyList<LockingProcess>> FindAsync(string path, CancellationToken cancellationToken);

    /// <summary>
    /// Asks the programs to close (<paramref name="force"/> false: they may prompt for unsaved work) or ends them at once,
    /// with an administrator prompt from the system for those that run with higher rights.
    /// True when all of them have exited.
    /// </summary>
    Task<bool> CloseAsync(IReadOnlyList<LockingProcess> processes, bool force, CancellationToken cancellationToken);
}

/// <summary>Finds nothing, so the ordinary error dialog is shown (unsupported systems, tests).</summary>
public sealed class UnsupportedFileLockInspector : IFileLockInspector
{
    public static UnsupportedFileLockInspector Instance { get; } = new();

    public Task<IReadOnlyList<LockingProcess>> FindAsync(string path, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<LockingProcess>>([]);

    public Task<bool> CloseAsync(IReadOnlyList<LockingProcess> processes, bool force, CancellationToken cancellationToken) => Task.FromResult(false);
}
