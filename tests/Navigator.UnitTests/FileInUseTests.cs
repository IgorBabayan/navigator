using System.Diagnostics;
using Navigator.Core.IO;
using Navigator.Core.Monitoring;
using Navigator.Core.Operations;
using Navigator.Core.Platform;
using Navigator.Platform;
using Navigator.Platform.FileLocks;
using Navigator.Presentation.Localization;
using Navigator.Presentation.Panes;
using Navigator.Presentation.Services;
using Navigator.Tests;

namespace Navigator.UnitTests;

[TestClass]
public sealed class FileInUseTests
{
    private static readonly DateTime Started = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Local);

    private static LockingProcess App(int id = 10, string name = "vmware") => new(id, name, name + " app", LockingProcessKind.Application, Started);

    private static LockingProcess Explorer() => new(4242, "explorer", "Windows Explorer", LockingProcessKind.System, Started);

    // Classification ---------------------------------------------------------------------------------------------------

    [TestMethod]
    [DataRow(0x80070005u, FileOperationErrorKind.AccessDenied)]
    [DataRow(0x80070010u, FileOperationErrorKind.FileInUse)]
    [DataRow(0x80070020u, FileOperationErrorKind.FileInUse)]
    [DataRow(0x80070021u, FileOperationErrorKind.FileInUse)]
    [DataRow(0x800700AAu, FileOperationErrorKind.FileInUse)]
    [DataRow(0x800704C8u, FileOperationErrorKind.FileInUse)]
    [DataRow(0x80070070u, FileOperationErrorKind.DiskFull)]
    [DataRow(0x80131620u, FileOperationErrorKind.Unknown)]
    public void WindowsErrors_AreClassified(uint hresult, FileOperationErrorKind expected)
        => Assert.AreEqual(expected, IoErrorClassifier.ClassifyWindows(unchecked((int)hresult)));

    [TestMethod]
    public void AccessDenied_MayMeanInUse_OnWindowsOnly()
    {
        Assert.IsTrue(IoErrorClassifier.MayBeInUse(FileOperationErrorKind.AccessDenied, windows: true));
        Assert.IsFalse(IoErrorClassifier.MayBeInUse(FileOperationErrorKind.AccessDenied, windows: false));
        Assert.IsTrue(IoErrorClassifier.MayBeInUse(FileOperationErrorKind.FileInUse, windows: false));
        Assert.IsFalse(IoErrorClassifier.MayBeInUse(FileOperationErrorKind.DiskFull, windows: true));
    }

    [TestMethod]
    public void RecycleErrors_KeepTheirMeaning()
    {
        Assert.AreEqual(FileOperationErrorKind.FileInUse, IoErrorClassifier.ClassifyWindows(IoErrorClassifier.ShellErrorToHResult(32)));
        Assert.AreEqual(FileOperationErrorKind.AccessDenied, IoErrorClassifier.ClassifyWindows(IoErrorClassifier.ShellErrorToHResult(0x78)));
        Assert.AreEqual(FileOperationErrorKind.Unknown, IoErrorClassifier.ClassifyWindows(IoErrorClassifier.ShellErrorToHResult(0x7C)));
    }

    /// <summary>Directory.Delete drops the error code of "access denied": the dialog said "Unexpected error" and named no program.</summary>
    [TestMethod]
    public void RefusedFolderRemoval_IsAccessDenied()
    {
        var refused = new IOException("Access to the path is denied.");
        FolderRemoval.SupplyReason(refused);
        Assert.AreEqual(FileOperationErrorKind.AccessDenied, IoErrorClassifier.ClassifyWindows(refused.HResult));

        var inUse = new IOException("in use", unchecked((int)0x80070020));
        FolderRemoval.SupplyReason(inUse);
        Assert.AreEqual(FileOperationErrorKind.FileInUse, IoErrorClassifier.ClassifyWindows(inUse.HResult), "a known reason is kept");
    }

    [TestMethod]
    public async Task ReadOnlyFolder_IsMovedToAnotherDrive_AndDeleted()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Inconclusive("Only Windows refuses to remove read-only folders.");
        using var temp = new TempDirectory();
        temp.CreateFile("Virtual Machines/desktop.ini", "[.ShellClassInfo]");
        var folder = temp.Combine("Virtual Machines");
        var destination = temp.CreateDirectory("other drive");
        await using var queue = new FileOperationQueue();
        var service = new FileOperationService(queue, new FolderTrash(temp.Combine(".trash")), new FakeVolumeLocator(sameVolume: false));

        File.SetAttributes(folder, File.GetAttributes(folder) | FileAttributes.ReadOnly);
        var move = service.Move([folder], destination, PolicyInteraction.SkipConflictsAndErrors);
        await move.Completion;
        Assert.AreEqual(FileOperationState.Completed, move.State);
        Assert.IsFalse(Directory.Exists(folder));

        var moved = Path.Combine(destination, "Virtual Machines");
        Assert.IsTrue(File.Exists(Path.Combine(moved, "desktop.ini")));
        File.SetAttributes(moved, File.GetAttributes(moved) | FileAttributes.ReadOnly);
        var delete = service.Delete([moved], permanently: true, PolicyInteraction.SkipConflictsAndErrors);
        await delete.Completion;
        Assert.AreEqual(FileOperationState.Completed, delete.State);
        Assert.IsFalse(Directory.Exists(moved));
    }

    [TestMethod]
    public void FolderRemoval_RefusesAFolderWithContent_AndKeepsItsAttributes()
    {
        using var temp = new TempDirectory();
        temp.CreateFile("full/a.txt");
        var folder = temp.Combine("full");
        if (OperatingSystem.IsWindows())
            File.SetAttributes(folder, File.GetAttributes(folder) | FileAttributes.ReadOnly);
        var before = File.GetAttributes(folder);

        Assert.ThrowsExactly<IOException>(() => FolderRemoval.Delete(folder));
        Assert.AreEqual(before, File.GetAttributes(folder));
        if (OperatingSystem.IsWindows())
            File.SetAttributes(folder, before & ~FileAttributes.ReadOnly);
    }

    // Engine -----------------------------------------------------------------------------------------------------------

    [TestMethod]
    public async Task InUseFailure_AsksTheInUseQuestion_AndRetries()
    {
        var interaction = new RecordingInteraction();
        await using var queue = new FileOperationQueue();
        var attempts = 0;
        var operation = queue.Enqueue(FileOperationKind.Move, [], null, new PlannedConflictInteraction([], interaction), async context =>
            await context.RunWithRecoveryAsync("/a", () => ++attempts == 1
                ? throw new OperationStepException(FileOperationErrorKind.FileInUse, "busy")
                : ValueTask.CompletedTask, "/b"));
        await operation.Completion;

        Assert.AreEqual(FileOperationState.Completed, operation.State);
        Assert.AreEqual(2, attempts);
        CollectionAssert.AreEqual(new[] { "in use /a /b" }, interaction.Questions);
    }

    [TestMethod]
    public async Task OtherFailure_AsksTheOrdinaryQuestion()
    {
        var interaction = new RecordingInteraction { Answer = ErrorResolution.Skip };
        await using var queue = new FileOperationQueue();
        var operation = queue.Enqueue(FileOperationKind.Move, [], null, interaction, async context =>
            await context.RunWithRecoveryAsync("/a", () => throw new OperationStepException(FileOperationErrorKind.DiskFull, "full")));
        await operation.Completion;

        CollectionAssert.AreEqual(new[] { "error /a" }, interaction.Questions);
    }

    [TestMethod]
    public async Task OwnFolderWatches_AreReleased_BeforeAnyoneIsAsked()
    {
        using var temp = new TempDirectory();
        var below = temp.CreateDirectory("vm/disk");
        var beside = temp.CreateDirectory("other");
        using var watcher = new FileSystemWatcher(below) { EnableRaisingEvents = true };
        using var unrelated = new FileSystemWatcher(beside) { EnableRaisingEvents = true };
        var resumed = 0;
        using var tracking = FolderWatches.Track(watcher, () => resumed++);
        using var unrelatedTracking = FolderWatches.Track(unrelated, () => Assert.Fail("not below the moved folder"));

        var interaction = new RecordingInteraction();
        await using var queue = new FileOperationQueue();
        var operation = queue.Enqueue(FileOperationKind.Move, [], null, interaction, async context =>
            await context.RunWithRecoveryAsync(temp.Combine("vm"), () =>
            {
                if (watcher.EnableRaisingEvents)
                    throw new OperationStepException(FileOperationErrorKind.FileInUse, "held by Navigator");
                Assert.IsTrue(unrelated.EnableRaisingEvents);
                return ValueTask.CompletedTask;
            }));
        await operation.Completion;

        Assert.AreEqual(FileOperationState.Completed, operation.State);
        Assert.AreEqual(0, interaction.Questions.Count);
        Assert.IsTrue(watcher.EnableRaisingEvents, "watching again afterwards");
        Assert.AreEqual(1, resumed);
    }

    [TestMethod]
    public async Task DirectoryMonitor_AfterSuspension_ReloadsOrReportsRemoval()
    {
        using var temp = new TempDirectory();
        var folder = temp.CreateDirectory("watched");
        var batches = new System.Collections.Concurrent.BlockingCollection<DirectoryChangeBatch>();
        using var monitor = new DirectoryMonitor(folder, batches.Add, TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(50));

        FolderWatches.Suspend(folder)!.Dispose();
        var reload = await Task.Run(() => batches.TryTake(out var b, 5000) ? b : null);
        Assert.IsTrue(reload is { ResetRequired: true, DirectoryRemoved: false });

        using (FolderWatches.Suspend(temp.Path))
            Directory.Move(folder, temp.Combine("moved"));
        var removed = await Task.Run(() => batches.TryTake(out var b, 5000) ? b : null);
        Assert.IsTrue(removed is { DirectoryRemoved: true });
    }

    [TestMethod]
    public void DisposedWatch_IsNotStartedAgain()
    {
        using var temp = new TempDirectory();
        var watcher = new FileSystemWatcher(temp.Path) { EnableRaisingEvents = true };
        var tracking = FolderWatches.Track(watcher, () => Assert.Fail("the owner is gone"));
        var suspension = FolderWatches.Suspend(temp.Path);
        tracking.Dispose();
        watcher.Dispose();
        suspension!.Dispose();
        Assert.IsNull(FolderWatches.Suspend(temp.Path));
    }

    // Conversation -----------------------------------------------------------------------------------------------------

    [TestMethod]
    public async Task NoProgramFound_LeavesTheOrdinaryDialog()
    {
        var locks = new FakeLocks();
        Assert.IsNull(await Resolve(locks, _ => throw new AssertFailedException("nothing to ask")));
    }

    [TestMethod]
    public async Task ClosingPrograms_RetriesTheStep()
    {
        var locks = new FakeLocks { Running = { App(), App(11, "notepad") } };
        var choice = await Resolve(locks, request =>
        {
            Assert.IsFalse(request.AskedToClose);
            return new FileInUseChoice(FileInUseAction.ClosePrograms);
        });

        Assert.AreEqual(ErrorResolution.Retry, choice!.Value.Resolution);
        CollectionAssert.AreEqual(new[] { "close 10", "close 11" }, locks.Calls);
    }

    [TestMethod]
    public async Task EndingAProcess_IsPossibleAtOnce_AndAsksAboutTheRest()
    {
        var service = new LockingProcess(5768, "vmware-authd", "VMware Authorization Service", LockingProcessKind.Service, null);
        var locks = new FakeLocks { Running = { App(), service } };
        var asked = 0;
        var choice = await Resolve(locks, request =>
        {
            asked++;
            return new FileInUseChoice(FileInUseAction.EndProcess, Process: request.Processes[0]);
        });

        Assert.AreEqual(ErrorResolution.Retry, choice!.Value.Resolution);
        Assert.AreEqual(2, asked, "only the chosen process is ended");
        CollectionAssert.AreEqual(new[] { "end 10", "end 5768" }, locks.Calls);
    }

    [TestMethod]
    public async Task SystemProcess_IsNeverEnded()
    {
        var locks = new FakeLocks { Running = { Explorer() } };
        var choice = await Resolve(locks, request => new FileInUseChoice(FileInUseAction.EndProcess, Process: request.Processes[0]));
        Assert.AreEqual(ErrorResolution.Cancel, choice!.Value.Resolution);
        Assert.AreEqual(0, locks.Calls.Count);
    }

    [TestMethod]
    public async Task ProgramThatStays_IsAskedAboutAgain()
    {
        var locks = new FakeLocks { Running = { App() }, IgnoresClose = true };
        var states = new List<bool>();
        var choice = await Resolve(locks, request =>
        {
            states.Add(request.AskedToClose);
            return request.AskedToClose
                ? new FileInUseChoice(FileInUseAction.EndProcess, Process: request.Processes[0])
                : new FileInUseChoice(FileInUseAction.ClosePrograms);
        });

        Assert.AreEqual(ErrorResolution.Retry, choice!.Value.Resolution);
        CollectionAssert.AreEqual(new[] { false, true }, states);
        CollectionAssert.AreEqual(new[] { "close 10", "end 10" }, locks.Calls);
    }

    [TestMethod]
    public async Task ReplacedItem_IsExamined_WhenTheSourceIsFree()
    {
        var locks = new FakeLocks { Running = { App() }, HeldPath = "/dst/report.docx" };
        FileInUseRequest? asked = null;
        var choice = await new FileInUseResolver(locks).ResolveAsync("/src/report.docx", "/dst/report.docx", canSkip: true, request =>
        {
            asked = request;
            return Task.FromResult(new FileInUseChoice(FileInUseAction.Skip, ApplyToAll: true));
        }, CancellationToken.None);

        Assert.AreEqual("/dst/report.docx", asked!.Path);
        Assert.AreEqual(new ErrorChoice(ErrorResolution.Skip, ApplyToAll: true), choice);
    }

    [TestMethod]
    public void DialogText_NamesProgramsAndOffersWhatIsPossible()
    {
        var localizer = new Localizer();
        localizer.SetLanguage("en");

        var one = new FileInUseText(new FileInUseRequest("/x/Virtual Machines", [App()], AskedToClose: false, CanSkip: true), localizer);
        StringAssert.Contains(one.Message, "Virtual Machines");
        StringAssert.Contains(one.Message, "Unsaved work");
        Assert.AreEqual("vmware app (vmware, PID 10)", one.Programs.Single().Text);
        Assert.IsTrue(one.Programs.Single().CanEnd);
        Assert.AreEqual("End process", one.EndButton);
        Assert.AreEqual("Close program", one.CloseButton);
        Assert.IsNull(one.Note);

        var asked = new FileInUseText(new FileInUseRequest("/x/y", [App(), App(11)], AskedToClose: true, CanSkip: true), localizer);
        Assert.IsNull(asked.CloseButton);
        Assert.IsTrue(asked.Programs.All(p => p.CanEnd));

        var system = new FileInUseText(new FileInUseRequest("/x/y", [Explorer()], AskedToClose: false, CanSkip: true), localizer);
        Assert.IsNull(system.CloseButton);
        Assert.IsFalse(system.Programs.Single().CanEnd);
        Assert.IsNotNull(system.Note);

        var crowd = new FileInUseText(new FileInUseRequest("/x/y", [.. Enumerable.Range(1, 9).Select(i => App(i))], AskedToClose: false, CanSkip: true), localizer);
        Assert.AreEqual(6, crowd.Programs.Count);
        Assert.AreEqual("…and 3 more", crowd.More);
    }

    // Platform ---------------------------------------------------------------------------------------------------------

    [TestMethod]
    public void WindowsProcesses_AreClassified()
    {
        Assert.AreEqual(LockingProcessKind.Application, WindowsProcessLists.KindOf("vmware-vmx", 1));
        Assert.AreEqual(LockingProcessKind.Service, WindowsProcessLists.KindOf("vmware-authd", 0));
        Assert.AreEqual(LockingProcessKind.System, WindowsProcessLists.KindOf("Explorer", 1));
        Assert.AreEqual(LockingProcessKind.System, WindowsProcessLists.KindOf("svchost", 1));
        var elevated = App() with { StartTime = null };
        Assert.IsFalse(elevated.CanClose);
        Assert.IsTrue(elevated.CanEnd, "with the administrator prompt");
        Assert.IsFalse(Explorer().CanEnd);
    }

    [TestMethod]
    public void WindowsProcessLists_AreParsed()
    {
        var infos = new byte[WindowsProcessLists.ProcessInfoSize * 3];
        BitConverter.TryWriteBytes(infos.AsSpan(0), 17812);
        BitConverter.TryWriteBytes(infos.AsSpan(WindowsProcessLists.ProcessInfoSize), 5752);
        var found = new HashSet<int>();
        WindowsProcessLists.ReadRestartManagerList(infos, 2, found);
        Assert.IsTrue(found.SetEquals([17812, 5752]));

        found.Clear();
        WindowsProcessLists.ReadFileUsers((nint[])[2, 100, 200, 300], found);
        Assert.IsTrue(found.SetEquals([100, 200]));
        WindowsProcessLists.ReadFileUsers((nint[])[9, 100], found);
        Assert.IsTrue(found.SetEquals([100, 200]), "a count larger than the buffer is not trusted");
    }

    /// <summary>The reported case: a program whose current folder is inside the folder being moved.</summary>
    [TestMethod]
    public async Task RealProcess_HoldingAFolder_IsFoundAndEnded()
    {
        SkipWhereUnsupported();
        using var temp = new TempDirectory();
        var folder = temp.CreateDirectory("Virtual Machines/arch");
        using var holder = StartSleeper(folder, null);
        var inspector = PlatformServices.CreateFileLockInspector();

        var process = await WaitForHolderAsync(inspector, temp.Combine("Virtual Machines"), holder.Id);
        Assert.IsNotNull(process.StartTime);
        Assert.AreEqual(0, (await inspector.FindAsync(temp.CreateDirectory("unrelated"), CancellationToken.None)).Count(p => p.Id == holder.Id));

        // A CI agent may run in the services session, where nothing counts as a closable application.
        var target = process with { Kind = LockingProcessKind.Application };
        Assert.IsTrue(await inspector.CloseAsync([target with { StartTime = Started }], force: true, CancellationToken.None));
        Assert.IsFalse(holder.HasExited, "another start time means another process: it is left alone");

        Assert.IsTrue(await inspector.CloseAsync([target], force: true, CancellationToken.None));
        Assert.IsTrue(holder.WaitForExit(5000));
        Directory.Move(temp.Combine("Virtual Machines"), temp.Combine("moved"));
    }

    [TestMethod]
    public async Task RealProcess_HoldingAFile_IsFound()
    {
        SkipWhereUnsupported();
        using var temp = new TempDirectory();
        var file = temp.CreateFile("data/held.txt");
        using var holder = StartSleeper(Path.GetTempPath(), file);
        var inspector = PlatformServices.CreateFileLockInspector();
        try
        {
            await WaitForHolderAsync(inspector, file, holder.Id);
            await WaitForHolderAsync(inspector, temp.Combine("data"), holder.Id);
        }
        finally
        {
            holder.Kill(entireProcessTree: true);
            holder.WaitForExit(5000);
        }
    }

    [TestMethod]
    public async Task RealProcess_ClosesWhenAsked_OnLinux()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("On Windows a program without a window cannot be asked.");
        using var temp = new TempDirectory();
        using var holder = StartSleeper(temp.Path, null);
        var inspector = PlatformServices.CreateFileLockInspector();
        var process = await WaitForHolderAsync(inspector, temp.Path, holder.Id);
        Assert.IsTrue(await inspector.CloseAsync([process], force: false, CancellationToken.None));
    }

    [TestMethod]
    public async Task NavigatorItself_IsNeverListed()
    {
        SkipWhereUnsupported();
        using var temp = new TempDirectory();
        await using var own = new FileStream(temp.Combine("own.txt"), FileMode.Create);
        var found = await PlatformServices.CreateFileLockInspector().FindAsync(temp.Path, CancellationToken.None);
        Assert.IsFalse(found.Any(p => p.Id == Environment.ProcessId));
    }

    private static void SkipWhereUnsupported()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
            Assert.Inconclusive("No lock inspector on this platform.");
    }

    private static Process StartSleeper(string workingDirectory, string? openFile)
    {
        ProcessStartInfo start;
        if (OperatingSystem.IsWindows())
        {
            start = openFile is null
                ? new ProcessStartInfo("ping", "-n 60 127.0.0.1")
                : new ProcessStartInfo("cmd.exe", $"/d /c ping -n 60 127.0.0.1 > \"{openFile}\"");
        }
        else
        {
            start = new ProcessStartInfo("/bin/sh");
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(openFile is null ? "exec sleep 60" : $"exec sleep 60 3< '{openFile}'");
        }

        start.WorkingDirectory = workingDirectory;
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        return Process.Start(start)!;
    }

    /// <summary>On Windows the file is opened by cmd for ping, so the holder may be a child: any hit counts there.</summary>
    private static async Task<LockingProcess> WaitForHolderAsync(IFileLockInspector inspector, string path, int id)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var found = await inspector.FindAsync(path, CancellationToken.None);
            if ((found.FirstOrDefault(p => p.Id == id) ?? (OperatingSystem.IsWindows() ? found.FirstOrDefault(p => p.ProcessName.Equals("ping", StringComparison.OrdinalIgnoreCase)) : null)) is { } holder)
                return holder;
            await Task.Delay(100);
        }

        throw new AssertFailedException($"The process holding '{path}' was not found.");
    }

    private static Task<ErrorChoice?> Resolve(FakeLocks locks, Func<FileInUseRequest, FileInUseChoice> answer)
        => new FileInUseResolver(locks).ResolveAsync("/vm", null, canSkip: true, request => Task.FromResult(answer(request)), CancellationToken.None);

    private sealed class FakeLocks : IFileLockInspector
    {
        public List<LockingProcess> Running { get; } = [];

        public string HeldPath { get; init; } = "/vm";

        public bool IgnoresClose { get; init; }

        public List<string> Calls { get; } = [];

        public Task<IReadOnlyList<LockingProcess>> FindAsync(string path, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<LockingProcess>>(path == HeldPath ? [.. Running] : []);

        public Task<bool> CloseAsync(IReadOnlyList<LockingProcess> processes, bool force, CancellationToken cancellationToken)
        {
            foreach (var process in processes)
            {
                Calls.Add((force ? "end " : "close ") + process.Id);
                if (force || !IgnoresClose)
                    Running.Remove(process);
            }

            return Task.FromResult(force || !IgnoresClose);
        }
    }

    private sealed class RecordingInteraction : IFileOperationInteraction
    {
        public List<string> Questions { get; } = [];

        public ErrorResolution Answer { get; init; } = ErrorResolution.Retry;

        public ValueTask<ConflictChoice> ResolveConflictAsync(ConflictInfo conflict, CancellationToken cancellationToken) => throw new NotSupportedException();

        public ValueTask<ErrorChoice> ResolveErrorAsync(string path, FileOperationErrorKind kind, string message, bool canRetry, CancellationToken cancellationToken)
        {
            Questions.Add("error " + path);
            return ValueTask.FromResult(new ErrorChoice(Answer));
        }

        public ValueTask<ErrorChoice> ResolveInUseAsync(string path, string? replacedPath, FileOperationErrorKind kind, string message, CancellationToken cancellationToken)
        {
            Questions.Add($"in use {path} {replacedPath}");
            return ValueTask.FromResult(new ErrorChoice(Answer));
        }
    }
}
