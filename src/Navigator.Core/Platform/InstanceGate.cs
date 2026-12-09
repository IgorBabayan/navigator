using System.Diagnostics;

namespace Navigator.Core.Platform;

/// <summary>What a launch should do after <see cref="InstanceGate.Claim"/>.</summary>
public enum InstanceClaim
{
    /// <summary>This process is the instance (or locking is impossible here): start the app.</summary>
    Start,

    /// <summary>The running instance was brought to the front (with the folders): exit.</summary>
    Forwarded,

    /// <summary>Another instance holds the lock but never answered (still hung): exit without starting a second one.</summary>
    Busy,
}

/// <summary>
/// One Navigator per user. The first process holds an exclusive lock on <c>instance.lock</c> in the cache folder for its
/// whole life and listens on the <see cref="ActivationChannel"/> right away, before any UI exists, so a later launch is
/// answered even while the first one is still starting. Activations that arrive before the app is ready are kept and
/// handed over by <see cref="SetActivationHandler"/>.
/// <para>
/// A later launch hands its folders to the running instance and exits. While the lock is held, a second instance is
/// never started: when nobody answers within the wait (the running one is hung), the launch just ends. The OS drops the
/// lock when the process ends, even after a crash, so a launch right after an exit simply becomes the new instance.
/// </para>
/// </summary>
public sealed class InstanceGate : IDisposable
{
    public const string LockFileName = "instance.lock";

    private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(2);

    private readonly string _lockPath;
    private readonly string _socketPath;
    private readonly Lock _sync = new();
    private readonly TaskCompletionSource<bool> _listening = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private FileStream? _lock;
    private IDisposable? _listener;
    private Action<IReadOnlyList<string>>? _handler;
    private List<IReadOnlyList<string>>? _pending;
    private bool _disposed;

    public InstanceGate(AppDirectories directories)
        : this(Path.Combine(directories.CacheDirectory, LockFileName), ActivationChannel.SocketPath(directories))
    {
    }

    public InstanceGate(string lockPath, string socketPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(lockPath);
        ArgumentException.ThrowIfNullOrEmpty(socketPath);
        _lockPath = lockPath;
        _socketPath = socketPath;
    }

    /// <summary>True when this process holds the instance lock.</summary>
    public bool IsPrimary => _lock is not null;

    /// <summary>Completes with true once activations are received, false when the channel could not be opened.</summary>
    public Task<bool> Listening => _listening.Task;

    /// <summary>
    /// Takes the lock or hands <paramref name="folders"/> to the instance holding it. <paramref name="beforeSignal"/> runs
    /// once before the first hand-over attempt (Windows: let the running instance take the foreground).
    /// </summary>
    public InstanceClaim Claim(IReadOnlyList<string> folders, TimeSpan wait, Action? beforeSignal = null)
    {
        ArgumentNullException.ThrowIfNull(folders);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (TryLock() is not false)
        {
            StartListening(); // ours, or no lock possible at all (unwritable cache folder): start as before
            return InstanceClaim.Start;
        }

        beforeSignal?.Invoke();
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            if (ActivationChannel.TrySignal(_socketPath, SignalTimeout, folders))
                return InstanceClaim.Forwarded;
            if (TryLock() is not false)
            {
                StartListening(); // the other instance has just exited
                return InstanceClaim.Start;
            }

            if (Stopwatch.GetElapsedTime(started) > wait)
                return InstanceClaim.Busy;
            Thread.Sleep(50);
        }
    }

    /// <summary>
    /// Receives the folders of later launches (empty: just show a window). Runs on a thread-pool thread. Activations that
    /// arrived before are delivered now, in order, on the calling thread.
    /// </summary>
    public void SetActivationHandler(Action<IReadOnlyList<string>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        List<IReadOnlyList<string>>? pending;
        lock (_sync)
        {
            _handler = handler;
            pending = _pending;
            _pending = null;
        }

        if (pending is null)
            return;
        foreach (var folders in pending)
            handler(folders);
    }

    public void Dispose()
    {
        IDisposable? listener;
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            listener = _listener;
            _listener = null;
            _handler = null;
            _pending = null;
        }

        listener?.Dispose();
        _lock?.Dispose();
        _lock = null;
        _listening.TrySetResult(false);
    }

    /// <summary>Opens the channel on a worker thread: the first frame does not wait for it.</summary>
    private void StartListening() => _ = Task.Run(() =>
    {
        IDisposable? listener;
        try
        {
            listener = ActivationChannel.Listen(_socketPath, OnActivated);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException or PlatformNotSupportedException)
        {
            listener = null;
        }

        var listening = false;
        lock (_sync)
        {
            if (!_disposed && listener is not null)
            {
                _listener = listener;
                listener = null;
                listening = true;
            }
        }

        listener?.Dispose(); // disposed while opening
        _listening.TrySetResult(listening);
    });

    private void OnActivated(IReadOnlyList<string> folders)
    {
        Action<IReadOnlyList<string>>? handler;
        lock (_sync)
        {
            if (_disposed)
                return;
            handler = _handler;
            if (handler is null)
            {
                // The app is still starting: kept for SetActivationHandler. Bounded, a flood keeps only the latest.
                _pending ??= [];
                if (_pending.Count >= 16)
                    _pending.RemoveAt(0);
                _pending.Add(folders);
                return;
            }
        }

        handler(folders);
    }

    /// <summary>True: this process holds the lock. False: another process does. Null: locking is impossible here.</summary>
    private bool? TryLock()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_lockPath)!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        try
        {
            // FileShare.None is an exclusive share mode on Windows and an exclusive flock() on Linux and macOS.
            _lock = new FileStream(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (IOException)
        {
            return false; // sharing violation (Windows) or lock held (Unix)
        }
    }
}
