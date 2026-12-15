using Navigator.Core.Navigation;
using Navigator.Plugin.PortableDevices;
using Navigator.Plugin.PreviewHandlers;
using Navigator.Plugin.Ratings;
using Navigator.Plugins;
using Navigator.Presentation.Details;

namespace Navigator.UnitTests;

/// <summary>
/// The decisions of the Windows plugins that can be checked anywhere: phone and camera addresses (portable devices),
/// star ratings, where preview handlers are registered, and which files the preview pane hands to a plugin.
/// </summary>
[TestClass]
public sealed class WindowsPluginTests
{
    // ── Portable devices ─────────────────────────────────────

    private const string DeviceId = @"\\?\usb#vid_18d1&pid_4ee1#0A1B2C3D#{6ac27878-a6fa-4155-ba85-f98f491d4f33}";

    [TestMethod]
    public void DeviceAddress_KeepsThePlugAndPlayIdThroughCaseFolding()
    {
        var root = DeviceAddress.Root(DeviceId);
        Assert.IsTrue(root.StartsWith("mtp://", StringComparison.Ordinal));

        // Locations lower-case the host; the device id (which is case-sensitive to WPD) must survive.
        var address = RemoteUri.Parse(Location.Remote(root + "Internal storage/DCIM").Path!);
        Assert.IsTrue(DeviceAddress.TryGetDeviceId(address, out var id));
        Assert.AreEqual(DeviceId, id);
        Assert.AreEqual("/Internal storage/DCIM", address.Path);

        Assert.IsFalse(DeviceAddress.TryGetDeviceId(RemoteUri.Parse("sftp://host/"), out _));
        Assert.IsFalse(DeviceAddress.TryGetDeviceId(RemoteUri.Parse("mtp://xyz/"), out _), "not hex");
    }

    [TestMethod]
    [DataRow("IMG_0001.JPG", "o1", "IMG_0001.JPG")]
    [DataRow("a/b", "o1", "a_b")]
    [DataRow("  Camera ", "o1", "Camera")]
    [DataRow("", "o42", "o42")]
    [DataRow(null, "o42", "o42")]
    public void DeviceNames_BecomeOnePathSegment(string? name, string objectId, string expected)
        => Assert.AreEqual(expected, DeviceAddress.Segment(name, objectId));

    [TestMethod]
    public void DevicePaths_SplitAndJoin()
    {
        Assert.AreEqual("/Internal storage", DeviceAddress.Combine("/", "Internal storage"));
        Assert.AreEqual("/Internal storage/DCIM", DeviceAddress.Combine("/Internal storage", "DCIM"));
        Assert.AreEqual("/Internal storage", DeviceAddress.Parent("/Internal storage/DCIM"));
        Assert.AreEqual("/", DeviceAddress.Parent("/Internal storage"));
        Assert.AreEqual("DCIM", DeviceAddress.Name("/Internal storage/DCIM"));
    }

    private static DeviceObject Item(string id, string name, bool folder = false) => new(id, name, folder, folder ? 0 : 10, default);

    [TestMethod]
    public void ObjectIds_AreRecordedByListingsAndForgottenOnChange()
    {
        var cache = new ObjectIdCache();
        Assert.IsTrue(cache.TryGet("/", out var device));
        Assert.AreEqual(DeviceAddress.DeviceObjectId, device);

        var shown = cache.Record("/", [Item("s1", "Internal storage", folder: true), Item("s2", "SD card", folder: true)]);
        Assert.AreEqual(2, shown.Count);
        cache.Record("/Internal storage", [Item("f1", "DCIM", folder: true), Item("f2", "photo.jpg"), Item("f3", "PHOTO.JPG")]);
        Assert.IsTrue(cache.TryGet("/Internal storage/photo.jpg", out var photo));
        Assert.AreEqual("f2", photo);
        Assert.IsFalse(cache.TryGet("/Internal storage/PHOTO.JPG", out _), "equal names: the first one is the one shown");

        cache.Record("/Internal storage/DCIM", [Item("c1", "Camera", folder: true)]);
        cache.Forget("/Internal storage/DCIM");
        Assert.IsFalse(cache.TryGet("/Internal storage/DCIM", out _));
        Assert.IsFalse(cache.TryGet("/Internal storage/DCIM/Camera", out _), "everything below a changed folder goes too");
        Assert.IsTrue(cache.TryGet("/Internal storage/photo.jpg", out _));

        // Listing a folder again drops children that are gone.
        cache.Record("/Internal storage", [Item("f1", "DCIM", folder: true)]);
        Assert.IsFalse(cache.TryGet("/Internal storage/photo.jpg", out _));
        Assert.IsTrue(cache.TryGet("/SD card", out _), "other folders are untouched");

        cache.Clear();
        Assert.IsFalse(cache.TryGet("/SD card", out _));
        Assert.IsTrue(cache.TryGet("/", out _));
    }

    [TestMethod]
    [DataRow(unchecked((int)0x80070005), RemoteErrorKind.AccessDenied)]
    [DataRow(unchecked((int)0x80070002), RemoteErrorKind.NotFound)]
    [DataRow(unchecked((int)0x800700B7), RemoteErrorKind.AlreadyExists)]
    [DataRow(unchecked((int)0x8007048F), RemoteErrorKind.ConnectionFailed)]
    [DataRow(unchecked((int)0x80004005), RemoteErrorKind.Other)]
    public void DeviceErrors_MapToRemoteErrorKinds(int result, RemoteErrorKind kind) => Assert.AreEqual(kind, WpdErrors.Kind(result));

    // ── Star ratings ─────────────────────────────────────────

    [TestMethod]
    [DataRow(0u, 0)]
    [DataRow(1u, 1)]
    [DataRow(12u, 1)]
    [DataRow(25u, 2)]
    [DataRow(50u, 3)]
    [DataRow(75u, 4)]
    [DataRow(99u, 5)]
    public void Ratings_ReadAsExplorerShowsThem(uint value, int stars) => Assert.AreEqual(stars, RatingScale.ToStars(value));

    [TestMethod]
    public void Ratings_RoundTripThroughWhatExplorerWrites()
    {
        for (var stars = 0; stars <= RatingScale.MaxStars; stars++)
            Assert.AreEqual(stars, RatingScale.ToStars(RatingScale.FromStars(stars)));
        Assert.AreEqual(99u, RatingScale.FromStars(7), "more than five is five");
    }

    [TestMethod]
    public void Ratings_AreDrawnAsStarsAndOfferedForRateableTypes()
    {
        Assert.AreEqual("★★★☆☆", RatingScale.Text(3));
        Assert.AreEqual("★★★★★", RatingScale.Text(9));
        Assert.AreEqual(string.Empty, RatingScale.Text(0));
        Assert.IsTrue(RatingScale.CanRate(@"C:\Photos\IMG_1.JPG"));
        Assert.IsTrue(RatingScale.CanRate("song.flac"));
        Assert.IsTrue(RatingScale.CanRate("report.docx"));
        Assert.IsFalse(RatingScale.CanRate("notes.txt"));
        Assert.IsFalse(RatingScale.CanRate("image.png"), "PNG has no rating property in Windows");
    }

    // ── Preview handlers ─────────────────────────────────────

    [TestMethod]
    public void PreviewHandlers_AreLookedUpFromTheMostSpecificKey()
    {
        var keys = PreviewHandlerKeys.Candidates(".msg", "Outlook.File.msg.15", "document");
        CollectionAssert.AreEqual(new[]
        {
            @".msg\ShellEx\{8895b1c6-b41f-4c1c-a562-0d564250836f}",
            @"SystemFileAssociations\.msg\ShellEx\{8895b1c6-b41f-4c1c-a562-0d564250836f}",
            @"Outlook.File.msg.15\ShellEx\{8895b1c6-b41f-4c1c-a562-0d564250836f}",
            @"SystemFileAssociations\document\ShellEx\{8895b1c6-b41f-4c1c-a562-0d564250836f}",
        }, keys.ToArray());
        Assert.AreEqual(2, PreviewHandlerKeys.Candidates(".xyz", null, " ").Count);
    }

    /// <summary>A provider that previews the given extensions (also used by the plugin host test).</summary>
    internal sealed class FakePreviews(params string[] extensions) : IPreviewProvider
    {
        public string Id => "fake";

        public int Asked { get; private set; }

        public bool CanPreview(string path)
        {
            Asked++;
            return extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
        }

        public Task<IPluginPreview?> OpenAsync(string path, nint window, int width, int height, CancellationToken cancellationToken)
            => Task.FromResult<IPluginPreview?>(null);
    }

    private sealed class Failing : IPreviewProvider
    {
        public string Id => "failing";

        public bool CanPreview(string path) => throw new InvalidOperationException("broken");

        public Task<IPluginPreview?> OpenAsync(string path, nint window, int width, int height, CancellationToken cancellationToken)
            => Task.FromResult<IPluginPreview?>(null);
    }

    [TestMethod]
    public void PreviewPane_HandsOnlyWhatItDoesNotDrawWellToPlugins()
    {
        var plugin = new FakePreviews(".msg", ".vsdx", ".jpg", ".txt", ".mp4");
        IReadOnlyList<IPreviewProvider> providers = [new Failing(), plugin];

        Assert.AreSame(plugin, PreviewViewModel.ChooseNativeProvider(providers, @"C:\mail\a.msg", ".msg"), "a failing plugin is skipped");
        Assert.AreSame(plugin, PreviewViewModel.ChooseNativeProvider(providers, @"C:\a.vsdx", ".vsdx"));
        var asked = plugin.Asked;
        Assert.IsNull(PreviewViewModel.ChooseNativeProvider(providers, @"C:\a.jpg", ".jpg"), "pictures stay Navigator's");
        Assert.IsNull(PreviewViewModel.ChooseNativeProvider(providers, @"C:\a.txt", ".txt"), "text stays Navigator's");
        Assert.IsNull(PreviewViewModel.ChooseNativeProvider(providers, @"C:\a.mp4", ".mp4"), "video stays Navigator's");
        Assert.AreEqual(asked, plugin.Asked, "plugins are not even asked for those");
        Assert.IsNull(PreviewViewModel.ChooseNativeProvider(providers, @"C:\a.zip", ".zip"));
        Assert.IsNull(PreviewViewModel.ChooseNativeProvider([], @"C:\a.msg", ".msg"));
    }

    [TestMethod]
    public void PluginApi_15_AddsPreviewProvidersWithoutBreakingOlderContexts()
    {
        Assert.IsTrue(PluginApi.IsCompatible("1.5"));
        // A context written before 1.5 (no override) still compiles and ignores previews.
        IPluginContext context = new OldContext();
        context.AddPreviewProvider(new FakePreviews(".msg"));
    }

    /// <summary>The members a 1.4 plugin context implements; AddPreviewProvider comes from the interface's default.</summary>
    private sealed class OldContext : IPluginContext
    {
        public string PluginId => "old";

        public string DataDirectory => Path.GetTempPath();

        public string Language => "en";

        public IPluginUi Ui => throw new NotSupportedException();

        public IPluginLog Log => throw new NotSupportedException();

        public Navigator.Core.Platform.IVolumeProvider Volumes => throw new NotSupportedException();

        public Navigator.Core.Platform.IPlatformInfo Platform => throw new NotSupportedException();

        public IPluginSecretStore Secrets => throw new NotSupportedException();

        public bool OpenInBrowser(Uri address) => false;

        public string GetHostString(string key) => key;

        public VolumeDisplay DescribeVolume(Navigator.Core.Platform.VolumeInfo volume) => throw new NotSupportedException();

        public void AddSidebarSection(IPluginSidebarSection section)
        {
        }

        public void AddFileSystem(IRemoteFileSystem fileSystem)
        {
        }

        public void AddFolderDecorator(IFolderDecorator decorator)
        {
        }

        public void AddMenuProvider(IItemMenuProvider provider)
        {
        }

        public void AddSearchProvider(ISearchProvider provider)
        {
        }

        public void SetSettingsPage(IPluginSettingsPage page)
        {
        }
    }
}
