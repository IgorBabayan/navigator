using Microsoft.Extensions.Logging.Abstractions;
using Navigator.Core.Hashing;
using Navigator.Core.Operations;
using Navigator.Core.Settings;
using Navigator.Core.Versioning;
using Navigator.Presentation.Localization;
using Navigator.Presentation.Services;
using Navigator.Presentation.Settings;
using Navigator.Presentation.Updates;
using Navigator.Tests;
using Navigator.Updater;

namespace Navigator.UnitTests;

/// <summary>Settings → Updates: "Download and install" downloads, verifies, stages and installs in one step.</summary>
[TestClass]
public sealed class UpdateFlowTests
{
    private const string PackageName = "Navigator-1.1.0-linux-x64.tar.gz";
    private static readonly byte[] Payload = "update-package"u8.ToArray();

    private sealed class FakeSource(AvailableRelease release) : IReleaseSource
    {
        public Task<AvailableRelease?> FindNewerReleaseAsync(SemVersion current, bool includePrereleases, CancellationToken cancellationToken)
            => Task.FromResult<AvailableRelease?>(release);
    }

    private sealed class FakeInstaller : IUpdateInstaller
    {
        public Exception? PrepareFailure { get; init; }

        public string? Prepared { get; private set; }

        public int Started { get; private set; }

        public InstallationKind Kind => InstallationKind.LinuxPortable;

        public Task PrepareAsync(string package, CancellationToken cancellationToken)
        {
            if (PrepareFailure is { } failure)
                throw failure;
            Prepared = package;
            return Task.CompletedTask;
        }

        public void StartAndExit() => Started++;
    }

    private static async Task<(UpdateViewModel Model, SettingsService Settings, FileOperationQueue Queue)> CreateAsync(TempDirectory temp, FakeInstaller installer)
    {
        var asset = new ManifestAsset
        {
            Name = PackageName, Rid = "linux-x64", Kind = AssetKinds.Portable, Size = Payload.Length,
            Sha256 = await FileHasher.ComputeAsync(new MemoryStream(Payload), HashKind.Sha256),
        };
        var release = new AvailableRelease(SemVersion.Parse("1.1.0"), new UpdateManifest { Version = "1.1.0", Commit = "abc", Assets = [asset] },
            new Uri("https://github.com/o/r/releases/tag/v1.1.0"), "Notes", new Dictionary<string, Uri> { [PackageName] = new("https://dl/" + PackageName) }, SignatureVerified: false);
        var http = new FakeHttpHandler();
        http.Add("https://dl/" + PackageName, Payload);

        var service = new UpdateService(new UpdateConfiguration("o/r", null, SemVersion.Parse("1.0.0")), "linux-x64", InstallationKind.LinuxPortable,
            temp.Combine("downloads"), new HttpClient(http), new FakeSource(release), (_, _) => installer);
        var settings = new SettingsService(new SettingsStore(temp.Combine("settings.json")), NullLogger<SettingsService>.Instance);
        var queue = new FileOperationQueue();
        var model = new UpdateViewModel(service, settings, new Localizer(), queue, new ImmediateDispatcher(), NullLogger<UpdateViewModel>.Instance);
        return (model, settings, queue);
    }

    [TestMethod]
    public async Task DownloadAndInstall_InstallsAndRestarts_InOneStep()
    {
        using var temp = new TempDirectory();
        var installer = new FakeInstaller();
        var (model, settings, queue) = await CreateAsync(temp, installer);
        await using var _ = queue;
        using var __ = settings;
        using var ___ = model;
        var exits = 0;
        model.ExitRequested += (_, _) => exits++;

        await model.CheckAsync(userInitiated: true);
        Assert.AreEqual(UpdateState.Available, model.State);
        Assert.IsTrue(model.DownloadAndInstallCommand.CanExecute(null));

        await model.DownloadAndInstallCommand.ExecuteAsync(null);

        Assert.AreEqual(Path.Combine(temp.Combine("downloads"), "1.1.0", PackageName), installer.Prepared);
        Assert.AreEqual(1, installer.Started, "no second click on a Restart button is needed");
        Assert.AreEqual(1, exits);
        Assert.AreEqual(UpdateState.Installing, model.State);
        Assert.IsFalse(model.DownloadAndInstallCommand.CanExecute(null));
        Assert.IsFalse(model.CheckCommand.CanExecute(null));
        Assert.IsFalse(model.IsCancellable);
        Assert.AreEqual(new Localizer()["Update.Installing"], model.StatusText);
    }

    [TestMethod]
    public async Task DownloadAndInstall_StagingFailure_ReportsAndDoesNotRestart()
    {
        using var temp = new TempDirectory();
        var installer = new FakeInstaller { PrepareFailure = new InvalidDataException("broken package") };
        var (model, settings, queue) = await CreateAsync(temp, installer);
        await using var _ = queue;
        using var __ = settings;
        using var ___ = model;
        var exits = 0;
        model.ExitRequested += (_, _) => exits++;

        await model.CheckAsync(userInitiated: true);
        await model.DownloadAndInstallCommand.ExecuteAsync(null);

        Assert.AreEqual(UpdateState.Failed, model.State);
        StringAssert.Contains(model.StatusText, "broken package");
        Assert.AreEqual(0, installer.Started);
        Assert.AreEqual(0, exits);
        Assert.IsTrue(model.CheckCommand.CanExecute(null), "the user can check again");
    }
}
