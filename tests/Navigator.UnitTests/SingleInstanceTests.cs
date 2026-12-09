using Navigator.Core.Platform;
using Navigator.Tests;

namespace Navigator.UnitTests;

/// <summary>One Navigator per user: <see cref="InstanceGate"/> (lock file + activation channel).</summary>
[TestClass]
public sealed class SingleInstanceTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    [TestMethod]
    public void SecondLaunch_HandsItsFoldersToTheRunningInstanceInsteadOfStarting()
    {
        SkipWithoutUnixSockets();
        using var temp = new TempDirectory();
        var directories = Directories(temp);
        using var first = new InstanceGate(directories);
        Assert.AreEqual(InstanceClaim.Start, first.Claim([], Wait));
        Assert.IsTrue(first.IsPrimary);
        Assert.IsTrue(first.Listening.Wait(Wait) && first.Listening.Result, "listens right after claiming the lock");

        IReadOnlyList<string>? received = null;
        using var activated = new SemaphoreSlim(0);
        first.SetActivationHandler(folders =>
        {
            received = folders;
            activated.Release();
        });

        var signalled = false;
        using var second = new InstanceGate(directories);
        string[] folders = [temp.CreateDirectory("docs")];
        Assert.AreEqual(InstanceClaim.Forwarded, second.Claim(folders, Wait, () => signalled = true));
        Assert.IsFalse(second.IsPrimary);
        Assert.IsTrue(signalled, "the foreground hand-over runs before signalling");
        Assert.IsTrue(activated.Wait(Wait));
        CollectionAssert.AreEqual(folders, received!.ToArray());
    }

    [TestMethod]
    public void LaunchDuringStartup_IsKeptUntilTheAppIsReady()
    {
        SkipWithoutUnixSockets();
        using var temp = new TempDirectory();
        var directories = Directories(temp);
        using var first = new InstanceGate(directories);
        Assert.AreEqual(InstanceClaim.Start, first.Claim([], Wait));

        using (var second = new InstanceGate(directories))
            Assert.AreEqual(InstanceClaim.Forwarded, second.Claim([], Wait), "answered before any handler exists");

        var calls = new List<IReadOnlyList<string>>();
        first.SetActivationHandler(calls.Add);
        Assert.AreEqual(1, calls.Count, "the early activation is delivered once the app is ready");
        Assert.AreEqual(0, calls[0].Count);
    }

    [TestMethod]
    public void LaunchAfterTheInstanceExited_BecomesTheInstance()
    {
        SkipWithoutUnixSockets();
        using var temp = new TempDirectory();
        var directories = Directories(temp);
        using (var first = new InstanceGate(directories))
            Assert.AreEqual(InstanceClaim.Start, first.Claim([], Wait));

        using var next = new InstanceGate(directories);
        Assert.AreEqual(InstanceClaim.Start, next.Claim([], Wait));
        Assert.IsTrue(next.IsPrimary);
    }

    [TestMethod]
    public void HungInstance_NeverLetsASecondOneStart()
    {
        using var temp = new TempDirectory();
        var directories = Directories(temp);
        Directory.CreateDirectory(directories.CacheDirectory);

        // Holds the lock but never answers on the channel.
        using var held = new FileStream(Path.Combine(directories.CacheDirectory, InstanceGate.LockFileName), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None, bufferSize: 1);
        using var gate = new InstanceGate(directories);

        Assert.AreEqual(InstanceClaim.Busy, gate.Claim([], TimeSpan.FromMilliseconds(300)));
        Assert.IsFalse(gate.IsPrimary);
    }

    [TestMethod]
    public void DisposedGate_StopsListeningAndReportsIt()
    {
        SkipWithoutUnixSockets();
        using var temp = new TempDirectory();
        var directories = Directories(temp);
        using var gate = new InstanceGate(directories);
        Assert.AreEqual(InstanceClaim.Start, gate.Claim([], Wait));
        Assert.IsTrue(gate.Listening.Wait(Wait));
        gate.Dispose();

        Assert.IsFalse(ActivationChannel.TrySignal(ActivationChannel.SocketPath(directories), TimeSpan.FromMilliseconds(300)));
        Assert.ThrowsExactly<ObjectDisposedException>(() => gate.Claim([], Wait));
    }

    private static void SkipWithoutUnixSockets()
    {
        if (!System.Net.Sockets.Socket.OSSupportsUnixDomainSockets)
            Assert.Inconclusive("No Unix domain sockets.");
    }

    private static AppDirectories Directories(TempDirectory temp)
        => new(temp.Combine("config"), temp.Combine("cache"), temp.Combine("logs"));
}
