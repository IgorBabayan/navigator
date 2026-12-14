using Navigator.Core.Platform;
using Navigator.Platform.Startup;
using Navigator.Plugin.DefaultFileManager;
using Navigator.Plugins;
using Navigator.Presentation.Localization;
using Navigator.Presentation.SettingsPages;
using Navigator.Tests;

namespace Navigator.UnitTests;

[TestClass]
public sealed class ApplicationMenuEntryTests
{
    private static readonly byte[] IconBytes = [0x89, (byte)'P', (byte)'N', (byte)'G', 1, 2, 3, 4];

    private static XdgApplicationMenuEntry Entry(TempDirectory temp, Func<Stream>? openIcon = null)
        => new(temp.Combine("data"), temp.Combine("config"), openIcon ?? (() => new MemoryStream(IconBytes)));

    private static AppLaunchCommand Command(string executable, params string[] prefix) => new(executable, prefix);

    // ── Launch command ───────────────────────────────────────

    [TestMethod]
    public void LaunchCommand_PrefersTheAppImage_ThenTheDotnetHost_ThenTheProcess()
    {
        static string? NoEnv(string _) => null;

        var appImage = AppLaunchCommand.Resolve(name => name == "APPIMAGE" ? "/home/u/Apps/Navigator.AppImage" : null, "/tmp/.mount_x/usr/bin/Navigator", null);
        Assert.AreEqual("/home/u/Apps/Navigator.AppImage", appImage.Executable);
        Assert.AreEqual(0, appImage.Prefix.Count);

        var dev = AppLaunchCommand.Resolve(NoEnv, "/usr/bin/dotnet", "/src/Navigator.dll");
        Assert.AreEqual("/usr/bin/dotnet", dev.Executable);
        CollectionAssert.AreEqual(new[] { "/src/Navigator.dll" }, dev.Prefix.ToArray());

        var portable = AppLaunchCommand.Resolve(NoEnv, "/opt/Navigator/Navigator", "/opt/Navigator/Navigator.dll");
        Assert.AreEqual("/opt/Navigator/Navigator", portable.Executable);
        Assert.AreEqual(0, portable.Prefix.Count);

        Assert.ThrowsExactly<InvalidOperationException>(() => AppLaunchCommand.Resolve(NoEnv, null, null));
    }

    // ── Desktop entry ────────────────────────────────────────

    [TestMethod]
    public void Build_WritesAVisibleLaunchableEntry()
    {
        var text = XdgApplicationMenuEntry.Build(Command("/home/u/My Apps/Navigator.AppImage"), hidden: false);

        Assert.IsTrue(text.StartsWith("[Desktop Entry]\n", StringComparison.Ordinal));
        StringAssert.Contains(text, "Type=Application\n");
        StringAssert.Contains(text, "Name=Navigator\n");
        StringAssert.Contains(text, "Exec=\"/home/u/My Apps/Navigator.AppImage\" %U\n");
        StringAssert.Contains(text, "TryExec=/home/u/My Apps/Navigator.AppImage\n");
        StringAssert.Contains(text, "Icon=io.github.igorbabayan.Navigator\n");
        StringAssert.Contains(text, "StartupWMClass=navigator\n");
        StringAssert.Contains(text, "MimeType=inode/directory;\n");
        StringAssert.Contains(text, XdgApplicationMenuEntry.Marker);
        Assert.IsFalse(text.Contains("NoDisplay", StringComparison.Ordinal));
        Assert.IsTrue(XdgApplicationMenuEntry.IsMenuEntry(text));

        var dev = XdgApplicationMenuEntry.Build(Command("/usr/bin/dotnet", "/src/bin/Navigator.dll"), hidden: false);
        StringAssert.Contains(dev, "Exec=/usr/bin/dotnet /src/bin/Navigator.dll %U\n");

        var hidden = XdgApplicationMenuEntry.Build(Command("/opt/Navigator/Navigator"), hidden: true);
        StringAssert.Contains(hidden, "NoDisplay=true\n");
        Assert.IsFalse(XdgApplicationMenuEntry.IsMenuEntry(hidden));
    }

    [TestMethod]
    public void Install_WritesEntryAndIcon_AndSkipsUnchangedRewrites()
    {
        using var temp = new TempDirectory();
        var entry = Entry(temp);
        Assert.IsTrue(entry.IsSupported);
        Assert.IsFalse(entry.IsInstalled);

        entry.Install(Command("/opt/Navigator/Navigator"));

        Assert.IsTrue(entry.IsInstalled);
        Assert.AreEqual(temp.Combine("data", "applications", "io.github.igorbabayan.Navigator.desktop"), entry.EntryPath);
        StringAssert.Contains(File.ReadAllText(entry.EntryPath), "Exec=/opt/Navigator/Navigator %U");
        CollectionAssert.AreEqual(IconBytes, File.ReadAllBytes(temp.Combine("data", "icons", "hicolor", "256x256", "apps", "io.github.igorbabayan.Navigator.png")));

        var entryStamp = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(entry.EntryPath, entryStamp);
        File.SetLastWriteTimeUtc(entry.IconPath, entryStamp);
        entry.Install(Command("/opt/Navigator/Navigator"));
        Assert.AreEqual(entryStamp, File.GetLastWriteTimeUtc(entry.EntryPath), "an unchanged entry is not rewritten");
        Assert.AreEqual(entryStamp, File.GetLastWriteTimeUtc(entry.IconPath), "an unchanged icon is not rewritten");
    }

    [TestMethod]
    public void Install_ReplacesTheDefaultFileManagersHiddenEntry()
    {
        using var temp = new TempDirectory();
        var entry = Entry(temp);
        temp.CreateFile(Path.Combine("data", "applications", "io.github.igorbabayan.Navigator.desktop"), LinuxDesktopEntry.For("/opt/Navigator/Navigator"));
        Assert.IsFalse(entry.IsInstalled, "the plugin's hidden entry is not a menu entry");

        entry.Install(Command("/opt/Navigator/Navigator"));

        Assert.IsTrue(entry.IsInstalled);
        Assert.IsFalse(File.ReadAllText(entry.EntryPath).Contains("NoDisplay", StringComparison.Ordinal));
    }

    [TestMethod]
    public void Refresh_FollowsAMovedProgram_OnlyWhenInstalled()
    {
        using var temp = new TempDirectory();
        var entry = Entry(temp);
        Assert.IsFalse(entry.Refresh(Command("/opt/Navigator/Navigator")), "nothing installed: nothing written");
        Assert.IsFalse(File.Exists(entry.EntryPath));

        entry.Install(Command("/home/u/Navigator-1.0.AppImage"));
        Assert.IsFalse(entry.Refresh(Command("/home/u/Navigator-1.0.AppImage")), "already current");
        Assert.IsTrue(entry.Refresh(Command("/home/u/Apps/Navigator-1.1.AppImage")));
        StringAssert.Contains(File.ReadAllText(entry.EntryPath), "Exec=/home/u/Apps/Navigator-1.1.AppImage %U");
    }

    [TestMethod]
    public void Remove_DeletesEntryAndIcon_ButNeverForeignEntries()
    {
        using var temp = new TempDirectory();
        var entry = Entry(temp);
        entry.Install(Command("/opt/Navigator/Navigator"));

        entry.Remove();

        Assert.IsFalse(entry.IsInstalled);
        Assert.IsFalse(File.Exists(entry.EntryPath));
        Assert.IsFalse(File.Exists(entry.IconPath));

        var foreign = temp.CreateFile(Path.Combine("data", "applications", "io.github.igorbabayan.Navigator.desktop"), LinuxDesktopEntry.For("/opt/Navigator/Navigator"));
        entry.Remove();
        Assert.IsTrue(File.Exists(foreign), "the Default file manager plugin's entry is left alone");
    }

    [TestMethod]
    public void Remove_KeepsAHiddenEntry_WhileNavigatorOpensFolders()
    {
        using var temp = new TempDirectory();
        var entry = Entry(temp);
        entry.Install(Command("/opt/Navigator/Navigator"));
        temp.CreateFile(Path.Combine("config", "mimeapps.list"), "[Default Applications]\ninode/directory=io.github.igorbabayan.Navigator.desktop\n");

        entry.Remove();

        Assert.IsFalse(entry.IsInstalled);
        var text = File.ReadAllText(entry.EntryPath);
        StringAssert.Contains(text, "NoDisplay=true");
        StringAssert.Contains(text, "MimeType=inode/directory;");
    }

    [TestMethod]
    public void Unsupported_DoesNothing()
    {
        var entry = UnsupportedApplicationMenuEntry.Instance;
        Assert.IsFalse(entry.IsSupported);
        Assert.IsFalse(entry.IsInstalled);
        Assert.IsFalse(entry.Refresh(Command("/x")));
        entry.Remove();
    }

    [TestMethod]
    public void DefaultFileManager_RecognizesTheMenuEntry()
    {
        Assert.IsTrue(LinuxDesktopEntry.IsApplicationMenuEntry(XdgApplicationMenuEntry.Build(Command("/opt/Navigator/Navigator"), hidden: false)));
        Assert.IsFalse(LinuxDesktopEntry.IsApplicationMenuEntry(LinuxDesktopEntry.For("/opt/Navigator/Navigator")));
        Assert.AreEqual(XdgApplicationMenuEntry.Marker, LinuxDesktopEntry.ApplicationMenuMarker);
    }

    [TestMethod]
    public async Task DefaultFileManager_DisableKeepsTheMenuEntry()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Linux only.");
            return;
        }

        using var temp = new TempDirectory();
        var home = temp.CreateDirectory("home");
        var entry = Entry(temp);
        entry.Install(Command("/opt/Navigator/Navigator"));
        var preferences = new PluginPreferences(() => temp.CreateDirectory("plugin"));
        preferences.SetBool("createdDesktopEntry", true);
        string? Environment(string name) => name switch
        {
            "XDG_DATA_HOME" => temp.Combine("data"),
            "XDG_CONFIG_HOME" => temp.Combine("config"),
            _ => null,
        };

        await new LinuxDefaultFileManager(preferences, home, Environment).DisableAsync(CancellationToken.None);

        Assert.IsTrue(entry.IsInstalled, "the user's menu entry survives turning the plugin off");
        Assert.IsFalse(preferences.GetBool("createdDesktopEntry", false));
    }

    // ── Settings view model ──────────────────────────────────

    private sealed class FakeEntry(bool supported = true) : IApplicationMenuEntryService
    {
        public bool IsSupported => supported;

        public bool IsInstalled { get; set; }

        public AppLaunchCommand? Installed { get; private set; }

        public Exception? Failure { get; set; }

        public int Refreshes { get; private set; }

        public void Install(AppLaunchCommand command)
        {
            if (Failure is { } failure)
                throw failure;
            Installed = command;
            IsInstalled = true;
        }

        public bool Refresh(AppLaunchCommand command)
        {
            Refreshes++;
            return IsInstalled;
        }

        public void Remove() => IsInstalled = false;
    }

    [TestMethod]
    public async Task ViewModel_AddsUpdatesAndRemoves()
    {
        var fake = new FakeEntry { IsInstalled = true };
        var localizer = new Localizer();
        var model = new ApplicationMenuViewModel(fake, localizer, () => Command("/opt/Navigator/Navigator"));
        await model.Loaded;

        Assert.IsTrue(model.IsSupported);
        Assert.IsTrue(model.IsInstalled);
        Assert.AreEqual(localizer["Settings.ApplicationMenuUpdate"], model.InstallText);
        Assert.AreEqual(localizer["Settings.ApplicationMenuInstalled"], model.StatusText);
        Assert.IsTrue(model.RemoveCommand.CanExecute(null));

        await model.RemoveCommand.ExecuteAsync(null);
        Assert.IsFalse(model.IsInstalled);
        Assert.IsFalse(model.RemoveCommand.CanExecute(null));
        Assert.AreEqual(localizer["Settings.ApplicationMenuAdd"], model.InstallText);
        Assert.AreEqual(localizer["Settings.ApplicationMenuMissing"], model.StatusText);

        await model.InstallCommand.ExecuteAsync(null);
        Assert.IsTrue(model.IsInstalled);
        Assert.AreEqual("/opt/Navigator/Navigator", fake.Installed?.Executable);
        Assert.IsFalse(model.HasError);

        await model.RefreshInBackgroundAsync();
        Assert.AreEqual(1, fake.Refreshes);
    }

    [TestMethod]
    public async Task ViewModel_ShowsWhyAddingFailed()
    {
        var fake = new FakeEntry { Failure = new UnauthorizedAccessException("denied") };
        var model = new ApplicationMenuViewModel(fake, new Localizer(), () => Command("/opt/Navigator/Navigator"));
        await model.Loaded;

        await model.InstallCommand.ExecuteAsync(null);

        Assert.IsFalse(model.IsInstalled);
        Assert.IsTrue(model.HasError);
        StringAssert.Contains(model.Error, "denied");
    }

    [TestMethod]
    public async Task ViewModel_Unsupported_TouchesNothing()
    {
        var fake = new FakeEntry(supported: false);
        var model = new ApplicationMenuViewModel(fake, new Localizer(), () => throw new AssertFailedException("never asked"));
        await model.Loaded;
        await model.RefreshInBackgroundAsync();

        Assert.IsFalse(model.IsSupported);
        Assert.IsFalse(model.InstallCommand.CanExecute(null));
        Assert.AreEqual(0, fake.Refreshes);
    }
}
