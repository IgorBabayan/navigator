using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.Versioning;
using System.Text;
using Navigator.Core.Archives;
using Navigator.Core.Archives.BZip2;
using Navigator.Core.Hashing;
using Navigator.Core.IO;
using Navigator.Core.Monitoring;
using Navigator.Core.Operations;
using Navigator.Core.Search;
using Navigator.Core.Settings;
using Navigator.Platform.Trash;
using Navigator.Tests;

namespace Navigator.IntegrationTests;

[TestClass]
public sealed class EnumerationTests
{
    [TestMethod]
    public async Task Batches_ContainEveryEntry_FirstBatchIsSmall()
    {
        using var temp = new TempDirectory();
        for (var i = 0; i < 5000; i++)
            temp.CreateFile($"f{i}.txt", string.Empty);
        var batches = new List<IReadOnlyList<FileEntry>>();
        await foreach (var batch in DirectoryEnumerator.EnumerateBatchesAsync(temp.Path, EnumerationFilter.All))
            batches.Add(batch);
        Assert.AreEqual(5000, batches.Sum(b => b.Count));
        Assert.IsTrue(batches[0].Count <= DirectoryEnumerator.FirstBatchSize);
    }

    [TestMethod]
    public void HiddenFilter_HidesDotFilesUnlessAsked()
    {
        using var temp = new TempDirectory();
        temp.CreateFile(".secret");
        temp.CreateFile("visible");
        Assert.AreEqual(1, DirectoryEnumerator.List(temp.Path, EnumerationFilter.Default).Count);
        Assert.AreEqual(2, DirectoryEnumerator.List(temp.Path, EnumerationFilter.All).Count);
    }

    [TestMethod]
    public async Task MissingFolder_ReportsNotFound()
    {
        var error = await Assert.ThrowsExactlyAsync<DirectoryEnumerationException>(async () =>
        {
            await foreach (var _ in DirectoryEnumerator.EnumerateBatchesAsync(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), EnumerationFilter.All))
            {
            }
        });
        Assert.AreEqual(EnumerationErrorKind.NotFound, error.Kind);
    }

    [TestMethod]
    public async Task Cancellation_StopsEnumeration()
    {
        using var temp = new TempDirectory();
        for (var i = 0; i < 3000; i++)
            temp.CreateFile($"f{i}", string.Empty);
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in DirectoryEnumerator.EnumerateBatchesAsync(temp.Path, EnumerationFilter.All, cancel.Token))
                cancel.Cancel();
        });
    }

    [TestMethod]
    public void FolderStatistics_DoNotFollowLinks()
    {
        using var temp = new TempDirectory();
        temp.CreateFile("d/a.bin", new string('x', 100));
        temp.CreateFile("d/sub/b.bin", new string('y', 50));
        try
        {
            Directory.CreateSymbolicLink(temp.Combine("d", "loop"), temp.Combine("d"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        var statistics = FolderStatisticsCalculator.Calculate(temp.Combine("d"));
        Assert.AreEqual(150, statistics.TotalBytes);
        Assert.AreEqual(2, statistics.FileCount);
    }
}

[TestClass]
public sealed class MonitorTests
{
    [TestMethod]
    public async Task ReportsCoalescedChanges()
    {
        using var temp = new TempDirectory();
        var batches = new List<DirectoryChangeBatch>();
        var signal = new SemaphoreSlim(0);
        using var monitor = new DirectoryMonitor(temp.Path, b =>
        {
            lock (batches)
                batches.Add(b);
            signal.Release();
        }, TimeSpan.FromMilliseconds(50));

        temp.CreateFile("new.txt");
        var deleted = temp.CreateFile("temp.txt");
        File.Delete(deleted);
        Assert.IsTrue(await signal.WaitAsync(TimeSpan.FromSeconds(5)), "a batch arrives");
        await Task.Delay(300);

        List<string> created;
        lock (batches)
            created = [.. batches.SelectMany(b => b.Created)];
        CollectionAssert.Contains(created, "new.txt");
    }

    [TestMethod]
    public async Task EmptyingTheFolder_ReportsEveryDeletion_NotARemovedFolder()
    {
        using var temp = new TempDirectory();
        var files = Enumerable.Range(0, 150).Select(i => temp.CreateFile($"f{i:000}.txt")).ToList();
        var folders = Enumerable.Range(0, 20).Select(i => temp.CreateDirectory($"d{i:00}")).ToList();
        var batches = new List<DirectoryChangeBatch>();
        using var monitor = new DirectoryMonitor(temp.Path, b =>
        {
            lock (batches)
                batches.Add(b);
        }, TimeSpan.FromMilliseconds(50));

        foreach (var file in files)
            File.Delete(file);
        foreach (var folder in folders)
            Directory.Delete(folder);

        var expected = files.Concat(folders).Select(p => Path.GetFileName(p)!).ToHashSet(StringComparer.Ordinal);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        HashSet<string> deleted;
        bool reset;
        while (true)
        {
            lock (batches)
            {
                deleted = [.. batches.SelectMany(b => b.Deleted)];
                reset = batches.Any(b => b.ResetRequired);
                Assert.IsFalse(batches.Any(b => b.DirectoryRemoved), "the watched folder itself still exists");
            }

            if (reset || expected.IsSubsetOf(deleted) || DateTime.UtcNow > deadline)
                break;
            await Task.Delay(50);
        }

        // Either every name arrives as a deletion, or the OS dropped events and the view is told to reload.
        Assert.IsTrue(reset || expected.IsSubsetOf(deleted), "every deleted item is reported");
    }

    [TestMethod]
    public async Task SteadyStreamOfChanges_IsFlushedWithinTheMaximumDelay()
    {
        // Events keep arriving faster than the quiet period: the batch must still be delivered once the maximum delay
        // passes (the quiet-period timer is re-armed per wake-up, never pushed past the maximum).
        using var temp = new TempDirectory();
        var batches = new List<(long At, DirectoryChangeBatch Batch)>();
        var clock = Stopwatch.StartNew();
        using var monitor = new DirectoryMonitor(temp.Path, b =>
        {
            lock (batches)
                batches.Add((clock.ElapsedMilliseconds, b));
        }, quietPeriod: TimeSpan.FromMilliseconds(250), maxDelay: TimeSpan.FromMilliseconds(400));

        var firstWrite = clock.ElapsedMilliseconds;
        for (var i = 0; i < 40; i++)
        {
            temp.CreateFile($"stream{i:00}.txt");
            await Task.Delay(50);
        }

        var deadline = DateTime.UtcNow.AddSeconds(10);
        HashSet<string> created;
        while (true)
        {
            lock (batches)
                created = [.. batches.SelectMany(b => b.Batch.Created)];
            if (created.Count == 40 || DateTime.UtcNow > deadline)
                break;
            await Task.Delay(50);
        }

        List<long> times;
        lock (batches)
            times = [.. batches.Select(b => b.At)];
        Assert.IsTrue(created.Count == 40 || batches.Any(b => b.Batch.ResetRequired), "every created file is reported");
        Assert.IsTrue(times.Count >= 2, "a continuous stream is split into several batches");
        Assert.IsTrue(times[0] - firstWrite < 1500, $"the first batch waits for the maximum delay, not for the stream to end ({times[0] - firstWrite} ms)");
    }

    [TestMethod]
    public void Coalescing_Rules()
    {
        var pending = new Dictionary<string, ChangeKind>();
        DirectoryMonitor.Coalesce(pending, ChangeKind.Created, "a");
        DirectoryMonitor.Coalesce(pending, ChangeKind.Changed, "a");
        Assert.AreEqual(ChangeKind.Created, pending["a"]);
        DirectoryMonitor.Coalesce(pending, ChangeKind.Deleted, "a");
        Assert.IsFalse(pending.ContainsKey("a"));
        DirectoryMonitor.Coalesce(pending, ChangeKind.Deleted, "b");
        DirectoryMonitor.Coalesce(pending, ChangeKind.Created, "b");
        Assert.AreEqual(ChangeKind.Changed, pending["b"]);
    }
}

[TestClass]
public sealed class SearchTests
{
    private static async Task<List<string>> Run(SearchQuery query, CancellationToken token = default)
    {
        var names = new List<string>();
        await foreach (var batch in FileSearchEngine.SearchAsync(query, token))
            names.AddRange(batch.Select(e => e.Name));
        return names;
    }

    [TestMethod]
    public async Task FindsByNamePatternExtensionAndContent()
    {
        using var temp = new TempDirectory();
        temp.CreateFile("docs/Report-2026.docx");
        temp.CreateFile("docs/deep/report-old.txt", "contains the NEEDLE text");
        temp.CreateFile("img/photo.jpg");
        temp.CreateFile(".hidden/report.txt");

        CollectionAssert.AreEquivalent(new[] { "Report-2026.docx", "report-old.txt" }, await Run(new SearchQuery { Root = temp.Path, Text = "report" }));
        CollectionAssert.AreEquivalent(new[] { "photo.jpg" }, await Run(new SearchQuery { Root = temp.Path, Text = "*.JPG" }));
        CollectionAssert.AreEquivalent(new[] { "report-old.txt" }, await Run(new SearchQuery { Root = temp.Path, Extensions = new HashSet<string>([".txt"], StringComparer.OrdinalIgnoreCase) }));
        CollectionAssert.AreEquivalent(new[] { "report-old.txt" }, await Run(new SearchQuery { Root = temp.Path, ContentText = "needle" }));
        Assert.AreEqual(0, (await Run(new SearchQuery { Root = temp.Path, Text = "report", Recursive = false })).Count);
        Assert.AreEqual(3, (await Run(new SearchQuery { Root = temp.Path, Text = "report", IncludeHidden = true })).Count);
    }

    [TestMethod]
    public async Task ContentSearch_FindsMatchAcrossBufferBoundary()
    {
        using var temp = new TempDirectory();
        var text = new string('a', (64 * 1024) - 3) + "boundary" + new string('b', 100);
        temp.CreateFile("big.txt", text);
        CollectionAssert.AreEquivalent(new[] { "big.txt" }, await Run(new SearchQuery { Root = temp.Path, ContentText = "boundary" }));
    }

    [TestMethod]
    public async Task RespectsMaxResultsAndCancellation()
    {
        using var temp = new TempDirectory();
        for (var i = 0; i < 300; i++)
            temp.CreateFile($"match{i}.txt", string.Empty);
        Assert.AreEqual(50, (await Run(new SearchQuery { Root = temp.Path, Text = "match", MaxResults = 50 })).Count);

        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => Run(new SearchQuery { Root = temp.Path }, cancel.Token));
    }
}

[TestClass]
public sealed class ArchiveTests
{
    [TestMethod]
    public async Task Zip_CreateAndExtract_RoundTrips()
    {
        using var temp = new TempDirectory();
        temp.CreateFile("src/a.txt", "alpha");
        temp.CreateFile("src/sub/b.txt", "beta");
        var zip = temp.Combine("out.zip");

        await OperationContextHarness.Run(c => ArchiveService.CreateZipAsync([temp.Combine("src")], zip, CompressionLevel.Fastest, c));
        Assert.IsTrue(File.Exists(zip));

        var destination = ArchiveService.ChooseSmartDestination(zip, temp.Path);
        Assert.IsTrue(PathUtil.AreEqual(temp.Path, destination), "single top-level folder extracts in place");
        var extractTo = temp.CreateDirectory("extracted");
        await OperationContextHarness.Run(c => ArchiveService.ExtractAsync(zip, extractTo, c));
        Assert.AreEqual("beta", File.ReadAllText(Path.Combine(extractTo, "src", "sub", "b.txt")));
    }

    [TestMethod]
    public async Task Zip_PathTraversalIsBlocked()
    {
        using var temp = new TempDirectory();
        var zip = temp.Combine("evil.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            await using (var stream = archive.CreateEntry("../../escaped.txt").Open())
                await stream.WriteAsync(Encoding.UTF8.GetBytes("pwned"));
            await using (var ok = archive.CreateEntry("fine.txt").Open())
                await ok.WriteAsync(Encoding.UTF8.GetBytes("ok"));
        }

        var destination = temp.CreateDirectory("x/y");
        var operation = await OperationContextHarness.Run(c => ArchiveService.ExtractAsync(zip, destination, c));
        Assert.IsFalse(File.Exists(temp.Combine("escaped.txt")));
        Assert.IsFalse(File.Exists(temp.Combine("x", "escaped.txt")));
        Assert.IsTrue(File.Exists(Path.Combine(destination, "fine.txt")));
        Assert.AreEqual(FileOperationErrorKind.InvalidName, operation.Errors.Single().Kind);
    }

    [TestMethod]
    public void SmartDestination_MultipleRootsGetAFolder()
    {
        using var temp = new TempDirectory();
        var zip = temp.Combine("pack.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            archive.CreateEntry("a.txt");
            archive.CreateEntry("b.txt");
        }

        Assert.AreEqual(temp.Combine("pack"), ArchiveService.ChooseSmartDestination(zip, temp.Path));
    }

    [TestMethod]
    public async Task TarBz2_CreateAndExtract_RoundTrips()
    {
        using var temp = new TempDirectory();
        temp.CreateFile("src/a.txt", "alpha");
        temp.CreateFile("src/sub/b.txt", "beta");
        temp.CreateDirectory("src/empty");
        var big = new byte[300_000]; // three 100 kB blocks at "Fast"
        new Random(1).NextBytes(big);
        File.WriteAllBytes(temp.Combine("src", "sub", "big.bin"), big);
        var archive = temp.Combine("out.tar.bz2");

        await OperationContextHarness.Run(c => ArchiveCreation.CreateAsync([temp.Combine("src")], archive, ArchiveFormat.TarBz2, CompressionLevel.Fastest, c));
        Assert.IsTrue(BZip2Stream.HasSignature(File.ReadAllBytes(archive)));
        Assert.IsFalse(File.Exists(archive + ".navigator-partial"));
        Assert.IsTrue(PathUtil.AreEqual(temp.Path, ArchiveService.ChooseSmartDestination(archive, temp.Path)), "single top-level folder extracts in place");

        var extractTo = temp.CreateDirectory("extracted");
        await OperationContextHarness.Run(c => ArchiveService.ExtractAsync(archive, extractTo, c));
        Assert.AreEqual("alpha", File.ReadAllText(Path.Combine(extractTo, "src", "a.txt")));
        Assert.AreEqual("beta", File.ReadAllText(Path.Combine(extractTo, "src", "sub", "b.txt")));
        Assert.IsTrue(Directory.Exists(Path.Combine(extractTo, "src", "empty")));
        CollectionAssert.AreEqual(big, File.ReadAllBytes(Path.Combine(extractTo, "src", "sub", "big.bin")));
    }

    [TestMethod]
    public async Task TarBz2_PathTraversalIsBlocked()
    {
        using var temp = new TempDirectory();
        var archive = temp.Combine("evil.tbz2");
        await using (var file = File.Create(archive))
        await using (var compressor = new BZip2Stream(file, CompressionMode.Compress))
        await using (var tar = new TarWriter(compressor, TarEntryFormat.Pax))
        {
            await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, "../../escaped.txt") { DataStream = new MemoryStream("pwned"u8.ToArray()) });
            await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, "fine.txt") { DataStream = new MemoryStream("ok"u8.ToArray()) });
        }

        var destination = temp.CreateDirectory("x/y");
        var operation = await OperationContextHarness.Run(c => ArchiveService.ExtractAsync(archive, destination, c));
        Assert.IsFalse(File.Exists(temp.Combine("escaped.txt")));
        Assert.IsFalse(File.Exists(temp.Combine("x", "escaped.txt")));
        Assert.AreEqual("ok", File.ReadAllText(Path.Combine(destination, "fine.txt")));
        Assert.AreEqual(FileOperationErrorKind.InvalidName, operation.Errors.Single().Kind);
    }

    [TestMethod]
    public async Task TarBz2_CorruptArchiveFailsTheOperation()
    {
        using var temp = new TempDirectory();
        temp.CreateFile("src/log.txt", string.Concat(Enumerable.Range(0, 20_000).Select(i => $"entry {i}\n")));
        var archive = temp.Combine("broken.tar.bz2");
        await OperationContextHarness.Run(c => ArchiveCreation.CreateAsync([temp.Combine("src")], archive, ArchiveFormat.TarBz2, CompressionLevel.Optimal, c));
        var bytes = File.ReadAllBytes(archive);
        bytes[bytes.Length / 2] ^= 0x5A;
        File.WriteAllBytes(archive, bytes);

        var destination = temp.CreateDirectory("out");
        await using var queue = new FileOperationQueue();
        var operation = queue.Enqueue(FileOperationKind.ExtractArchive, [archive], destination, PolicyInteraction.SkipConflictsAndErrors,
            c => ArchiveService.ExtractAsync(archive, destination, c));
        await operation.Completion;
        Assert.IsNotNull(operation.Failure, "damaged bzip2 data is never extracted silently");
        Assert.AreEqual(0, Directory.GetFiles(destination, "*.navigator-partial", SearchOption.AllDirectories).Length);
    }

    [TestMethod]
    public async Task TarBz2_InteroperatesWithTheSystemTar()
    {
        if (OperatingSystem.IsWindows() || SevenZipTool.OnPath("tar") is not { } tar || SevenZipTool.OnPath("bzip2") is null)
        {
            Assert.Inconclusive("Needs tar and bzip2 on PATH.");
            return;
        }

        using var temp = new TempDirectory();
        temp.CreateFile("src/a.txt", "alpha");
        temp.CreateFile("src/sub/b.txt", string.Concat(Enumerable.Repeat("beta ", 50_000)));

        // Written by tar + bzip2, read by Navigator.
        var theirs = temp.Combine("theirs.tar.bz2");
        Assert.AreEqual(0, Run(tar, "-cjf", theirs, "-C", temp.Path, "src"));
        var extractTo = temp.CreateDirectory("from-theirs");
        await OperationContextHarness.Run(c => ArchiveService.ExtractAsync(theirs, extractTo, c));
        Assert.AreEqual(File.ReadAllText(temp.Combine("src", "sub", "b.txt")), File.ReadAllText(Path.Combine(extractTo, "src", "sub", "b.txt")));

        // Written by Navigator, read by tar + bzip2.
        var ours = temp.Combine("ours.tar.bz2");
        await OperationContextHarness.Run(c => ArchiveCreation.CreateAsync([temp.Combine("src")], ours, ArchiveFormat.TarBz2, CompressionLevel.Optimal, c));
        var checkDirectory = temp.CreateDirectory("from-ours");
        Assert.AreEqual(0, Run(tar, "-xjf", ours, "-C", checkDirectory));
        Assert.AreEqual("alpha", File.ReadAllText(Path.Combine(checkDirectory, "src", "a.txt")));
        Assert.AreEqual(File.ReadAllText(temp.Combine("src", "sub", "b.txt")), File.ReadAllText(Path.Combine(checkDirectory, "src", "sub", "b.txt")));
    }

    private static int Run(string program, params string[] arguments)
    {
        var start = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode;
    }

    /// <summary>Runs an operation body through a real queue so contexts, progress and errors behave as in the app.</summary>
    private static class OperationContextHarness
    {
        public static async Task<FileOperation> Run(Func<OperationContext, Task> body)
        {
            await using var queue = new FileOperationQueue();
            var operation = queue.Enqueue(FileOperationKind.ExtractArchive, [], null, PolicyInteraction.SkipConflictsAndErrors, body);
            await operation.Completion;
            if (operation.Failure is { } failure)
                throw new AssertFailedException(failure.ToString());
            return operation;
        }
    }
}

[TestClass]
public sealed class StorageTests
{
    [TestMethod]
    public async Task Hashes_MatchKnownVectors()
    {
        var data = new MemoryStream("abc"u8.ToArray());
        Assert.AreEqual("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", await FileHasher.ComputeAsync(data, HashKind.Sha256));
        data.Position = 0;
        Assert.AreEqual("900150983cd24fb0d6963f7d28e17f72", await FileHasher.ComputeAsync(data, HashKind.Md5));
        Assert.IsTrue(FileHasher.DigestsEqual("ABCD", "abcd"));
        Assert.IsFalse(FileHasher.DigestsEqual("abcd", "abce"));
    }

    [TestMethod]
    public void AtomicFile_KeepsBackupAndLeavesNoTemporaries()
    {
        using var temp = new TempDirectory();
        var path = temp.Combine("s.json");
        AtomicFile.WriteAllText(path, "one");
        AtomicFile.WriteAllText(path, "two");
        Assert.AreEqual("two", File.ReadAllText(path));
        Assert.AreEqual("one", File.ReadAllText(path + ".bak"));
        Assert.AreEqual(2, Directory.GetFiles(temp.Path).Length);
    }

    [TestMethod]
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("freebsd")]
    public async Task FreedesktopTrash_TrashListRestoreDelete()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsFreeBSD())
        {
            Assert.Inconclusive("Freedesktop trash is Linux/BSD-only.");
            return;
        }

        using var temp = new TempDirectory();
        var trashRoot = temp.Combine("home", ".local", "share", "Trash");
        var trash = new FreedesktopTrash(trashRoot, 1000, new FakeVolumeLocator(sameVolume: true), () => []);
        var file = temp.CreateFile("work/My Report.txt", "hello");
        var duplicate = temp.CreateFile("other/My Report.txt", "second");
        Assert.IsFalse(await trash.HasItemsAsync(), "a trash that does not exist yet is empty");

        var first = await trash.MoveToTrashAsync(file);
        var second = await trash.MoveToTrashAsync(duplicate);
        Assert.IsFalse(File.Exists(file));
        Assert.IsTrue(File.Exists(Path.Combine(trashRoot, "info", "My Report.txt.trashinfo")));
        Assert.AreNotEqual(first!.StoragePath, second!.StoragePath, "name collisions inside the trash get unique names");

        Assert.IsTrue(await trash.HasItemsAsync());

        var items = await trash.ListAsync();
        Assert.AreEqual(2, items.Count);
        Assert.IsTrue(items.Any(i => PathUtil.AreEqual(i.OriginalPath, file)));

        await trash.RestoreAsync(items.First(i => PathUtil.AreEqual(i.OriginalPath, file)));
        Assert.AreEqual("hello", File.ReadAllText(file));

        temp.CreateFile("other/My Report.txt", "occupied");
        await Assert.ThrowsExactlyAsync<IOException>(() => trash.RestoreAsync(second));

        await trash.EmptyAsync();
        Assert.AreEqual(0, (await trash.ListAsync()).Count);
        Assert.AreEqual(0, Directory.GetFiles(Path.Combine(trashRoot, "files")).Length);
        Assert.IsFalse(await trash.HasItemsAsync(), "an emptied trash disables \"Empty trash\"");
    }
}
