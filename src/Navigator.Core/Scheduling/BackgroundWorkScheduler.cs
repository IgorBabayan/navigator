using System.Threading.Channels;

namespace Navigator.Core.Scheduling;

/// <summary>Lower value = runs first.</summary>
public enum WorkPriority
{
    /// <summary>Data for items currently on screen (icons, thumbnails of visible rows).</summary>
    Visible = 0,

    /// <summary>Data the user will probably need soon (preview of selection, folder size in details pane).</summary>
    Normal = 1,

    /// <summary>Opportunistic work (cache maintenance, prefetch, off-screen thumbnails).</summary>
    Background = 2,
}

/// <summary>
/// Small fixed pool of workers that always drains higher priorities first. Keeps thumbnail generation,
/// metadata extraction and cache maintenance from competing with each other or flooding the thread pool.
/// User-initiated file operations do not use this pool (they have <see cref="Operations.FileOperationQueue"/>).
/// </summary>
public sealed class BackgroundWorkScheduler : IAsyncDisposable
{
    private readonly Channel<WorkItem>[] _queues;
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task[] _workers;

    public BackgroundWorkScheduler(int workerCount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(workerCount, 1);
        _queues = [.. Enumerable.Range(0, 3).Select(_ => Channel.CreateUnbounded<WorkItem>(new UnboundedChannelOptions { SingleReader = false }))];
        _workers = [.. Enumerable.Range(0, workerCount).Select(_ => Task.Run(WorkerLoopAsync))];
    }

    public event EventHandler<Exception>? WorkFailed;

    /// <summary>Queues work. Items whose token is already cancelled when dequeued are dropped without running.</summary>
    public void Schedule(WorkPriority priority, Func<CancellationToken, ValueTask> work, CancellationToken cancellationToken = default)
        => TrySchedule(priority, work, cancellationToken, abandon: null);

    /// <summary>
    /// Runs <paramref name="work"/> on a worker. The returned task is cancelled when <paramref name="cancellationToken"/> is
    /// cancelled first (even before the item is dequeued) or when the scheduler has been shut down.
    /// </summary>
    public Task<T> ScheduleAsync<T>(WorkPriority priority, Func<CancellationToken, ValueTask<T>> work, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<T>(cancellationToken);

        var request = new Request<T>(work);
        if (cancellationToken.CanBeCanceled)
        {
            // Released as soon as the request completes: a long-lived token would otherwise keep every finished request
            // (and its result, e.g. a decoded thumbnail) reachable through its callback list until it is cancelled or disposed.
            request.Registration = cancellationToken.UnsafeRegister(static state => ((Request<T>)state!).Completion.TrySetCanceled(), request);
        }

        if (!TrySchedule(priority, request.RunAsync, cancellationToken, request))
            request.Abandon(); // shut down: never leave the caller waiting forever

        return request.Completion.Task;
    }

    private bool TrySchedule(WorkPriority priority, Func<CancellationToken, ValueTask> work, CancellationToken cancellationToken, IAbandonable? abandon)
    {
        if (_shutdown.IsCancellationRequested)
            return false;
        if (!_queues[(int)priority].Writer.TryWrite(new WorkItem(work, cancellationToken, abandon)))
            return false;
        _signal.Release();
        return true;
    }

    private async Task WorkerLoopAsync()
    {
        var shutdown = _shutdown.Token;
        try
        {
            while (true)
            {
                await _signal.WaitAsync(shutdown).ConfigureAwait(false);
                if (!TryDequeue(out var item))
                    continue;
                if (item.CancellationToken.IsCancellationRequested)
                    continue;

                try
                {
                    // Most work comes with a token of its own; only then is a linked source (two registrations) needed.
                    if (item.CancellationToken.CanBeCanceled)
                    {
                        using var linked = CancellationTokenSource.CreateLinkedTokenSource(shutdown, item.CancellationToken);
                        await item.Work(linked.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        await item.Work(shutdown).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    WorkFailed?.Invoke(this, ex);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private bool TryDequeue(out WorkItem item)
    {
        foreach (var queue in _queues)
        {
            if (queue.Reader.TryRead(out item))
                return true;
        }

        item = default;
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        await _shutdown.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(_workers).ConfigureAwait(false);

        // Work still queued never runs: its awaiters are cancelled instead of waiting forever.
        while (TryDequeue(out var item))
            item.Abandon?.Abandon();

        _shutdown.Dispose();
        _signal.Dispose();
    }

    private interface IAbandonable
    {
        /// <summary>The work will never run (scheduler shut down): cancel whoever waits for it.</summary>
        void Abandon();
    }

    /// <summary>One <see cref="ScheduleAsync{T}"/> call: the work, its completion and the caller's token registration.</summary>
    private sealed class Request<T>(Func<CancellationToken, ValueTask<T>> work) : IAbandonable
    {
        public TaskCompletionSource<T> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationTokenRegistration Registration { get; set; }

        public async ValueTask RunAsync(CancellationToken token)
        {
            try
            {
                Completion.TrySetResult(await work(token).ConfigureAwait(false));
            }
            catch (OperationCanceledException)
            {
                Completion.TrySetCanceled(token);
            }
            catch (Exception ex)
            {
                Completion.TrySetException(ex);
            }
            finally
            {
                Registration.Dispose();
            }
        }

        public void Abandon()
        {
            Completion.TrySetCanceled();
            Registration.Dispose();
        }
    }

    private readonly record struct WorkItem(Func<CancellationToken, ValueTask> Work, CancellationToken CancellationToken, IAbandonable? Abandon);
}
