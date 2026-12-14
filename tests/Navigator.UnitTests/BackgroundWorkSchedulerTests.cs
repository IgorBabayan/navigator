using System.Runtime.CompilerServices;
using Navigator.Core.Scheduling;

namespace Navigator.UnitTests;

[TestClass]
public sealed class BackgroundWorkSchedulerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [TestMethod]
    public async Task ScheduleAsync_ReturnsTheResultOfTheWork()
    {
        await using var scheduler = new BackgroundWorkScheduler(2);

        var result = await scheduler.ScheduleAsync(WorkPriority.Visible, _ => ValueTask.FromResult(42)).WaitAsync(Timeout);

        Assert.AreEqual(42, result);
    }

    [TestMethod]
    public async Task ScheduleAsync_PropagatesTheWorkException()
    {
        await using var scheduler = new BackgroundWorkScheduler(1);

        var task = scheduler.ScheduleAsync<int>(WorkPriority.Normal, _ => throw new InvalidOperationException("broken"));

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => task.WaitAsync(Timeout));
    }

    [TestMethod]
    public async Task ScheduleAsync_WithACancelledToken_IsCancelledWithoutRunning()
    {
        await using var scheduler = new BackgroundWorkScheduler(1);
        var ran = false;

        var task = scheduler.ScheduleAsync(WorkPriority.Visible, _ =>
        {
            ran = true;
            return ValueTask.FromResult(1);
        }, new CancellationToken(canceled: true));

        Assert.IsTrue(task.IsCanceled);
        await scheduler.ScheduleAsync(WorkPriority.Background, _ => ValueTask.FromResult(0)).WaitAsync(Timeout);
        Assert.IsFalse(ran);
    }

    [TestMethod]
    public async Task ScheduleAsync_CancelledWhileQueued_IsCancelledAndNeverRuns()
    {
        await using var scheduler = new BackgroundWorkScheduler(1);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = scheduler.ScheduleAsync(WorkPriority.Visible, async _ =>
        {
            await gate.Task.ConfigureAwait(false);
            return 0;
        });

        using var request = new CancellationTokenSource();
        var ran = false;
        var queued = scheduler.ScheduleAsync(WorkPriority.Visible, _ =>
        {
            ran = true;
            return ValueTask.FromResult(1);
        }, request.Token);

        await request.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => queued.WaitAsync(Timeout));

        gate.SetResult();
        await blocker.WaitAsync(Timeout);
        await scheduler.ScheduleAsync(WorkPriority.Background, _ => ValueTask.FromResult(0)).WaitAsync(Timeout);
        Assert.IsFalse(ran);
    }

    [TestMethod]
    public async Task ScheduleAsync_AfterDispose_IsCancelledInsteadOfHanging()
    {
        var scheduler = new BackgroundWorkScheduler(1);
        await scheduler.DisposeAsync();

        var task = scheduler.ScheduleAsync(WorkPriority.Visible, _ => ValueTask.FromResult(1));

        await Assert.ThrowsAsync<OperationCanceledException>(() => task.WaitAsync(Timeout));
    }

    [TestMethod]
    public async Task DisposeAsync_CancelsRequestsThatNeverRan()
    {
        var scheduler = new BackgroundWorkScheduler(1);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = scheduler.ScheduleAsync(WorkPriority.Visible, async token =>
        {
            await gate.Task.WaitAsync(token).ConfigureAwait(false);
            return 0;
        });
        var queued = scheduler.ScheduleAsync(WorkPriority.Background, _ => ValueTask.FromResult(1));

        await scheduler.DisposeAsync().AsTask().WaitAsync(Timeout);

        await Assert.ThrowsAsync<OperationCanceledException>(() => blocker.WaitAsync(Timeout));
        await Assert.ThrowsAsync<OperationCanceledException>(() => queued.WaitAsync(Timeout));
    }

    [TestMethod]
    public async Task ScheduleAsync_DoesNotKeepResultsAliveThroughALongLivedToken()
    {
        await using var scheduler = new BackgroundWorkScheduler(1);
        using var lifetime = new CancellationTokenSource();

        var result = RunAndForgetResult(scheduler, lifetime.Token);
        // The single worker remembers the item it ran last until it runs the next one.
        await scheduler.ScheduleAsync(WorkPriority.Visible, _ => ValueTask.FromResult(0)).WaitAsync(Timeout);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.IsFalse(result.IsAlive, "a finished request must not stay registered on the caller's token");
        GC.KeepAlive(lifetime);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference RunAndForgetResult(BackgroundWorkScheduler scheduler, CancellationToken token)
    {
        var task = scheduler.ScheduleAsync(WorkPriority.Visible, _ => ValueTask.FromResult(new byte[1024 * 1024]), token);
        Assert.IsTrue(task.Wait(Timeout, token));
        return new WeakReference(task.Result);
    }
}
