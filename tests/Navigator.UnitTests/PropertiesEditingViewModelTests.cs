using System.IO.Compression;
using System.Text;
using Navigator.Core.Documents;
using Navigator.Core.Platform;
using Navigator.Presentation.Details;
using Navigator.Presentation.Localization;
using Navigator.Presentation.Services;
using Navigator.Tests;

namespace Navigator.UnitTests;

[TestClass]
public sealed class PropertiesEditingViewModelTests
{
    private static readonly Localizer Text = new();

    /// <summary>Everything editable; records compression and encryption calls; a configurable download mark.</summary>
    private sealed class FakeAttributes(DownloadMark? mark = null, long? allocated = 4096, long? unit = 4096) : IItemAttributeService
    {
        public List<string> Calls { get; } = [];

        public DownloadMark? Mark { get; private set; } = mark;

        public EditableAttributes GetEditable(string path) => (EditableAttributes)63;

        public Task<long?> GetAllocationUnitAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(unit);

        public Task<long?> GetAllocatedSizeAsync(string file, CancellationToken cancellationToken = default) => Task.FromResult(allocated);

        public Task SetCompressedAsync(string path, bool compressed, CancellationToken cancellationToken = default)
        {
            Calls.Add($"compress {compressed} {Path.GetFileName(path)}");
            return Task.CompletedTask;
        }

        public Task SetEncryptedAsync(string path, bool encrypted, CancellationToken cancellationToken = default)
        {
            Calls.Add($"encrypt {encrypted} {Path.GetFileName(path)}");
            return Task.CompletedTask;
        }

        public Task<DownloadMark?> GetDownloadMarkAsync(string file, CancellationToken cancellationToken = default) => Task.FromResult(Mark);

        public Task<bool> RemoveDownloadMarkAsync(string file, CancellationToken cancellationToken = default)
        {
            Mark = null;
            return Task.FromResult(true);
        }
    }

    private sealed class NoOwnership : IFileOwnershipProvider
    {
        public (string? Owner, string? Group) GetOwnership(string path) => (null, null);
    }

    private static PropertiesViewModel Create(IItemAttributeService attributes, params string[] paths)
    {
        var services = new PropertiesServices(Text, new NoOwnership(), NoSecurity.Instance, NoSignatures.Instance, NoCompatibility.Instance,
            NoFolderIcons.Instance, NoPreviousVersions.Instance, attributes);
        return new PropertiesViewModel(paths, services, static (_, _) => Task.FromResult<string?>(null));
    }

    [TestMethod]
    public async Task SeveralItems_ShowMixedBoxes_AndAClickSetsTheFlagOnAll()
    {
        using var temp = new TempDirectory();
        var a = temp.CreateFile("a.txt");
        var b = temp.CreateFile("b.txt");
        File.SetAttributes(a, File.GetAttributes(a) | FileAttributes.ReadOnly);
        var model = new AttributesViewModel([a, b], new FakeAttributes(), Text, CancellationToken.None);

        await model.LoadAsync();
        Assert.IsNull(model.IsReadOnly, "one is read-only, one is not");
        Assert.IsTrue(model.CanReadOnly && model.HasAdvanced && model.HasAny);

        await model.ApplyAsync(EditableAttributes.ReadOnly, on: true);
        Assert.AreEqual(true, model.IsReadOnly);
        Assert.IsTrue(new FileInfo(b).IsReadOnly);

        await model.ApplyAsync(EditableAttributes.ReadOnly, on: false);
        Assert.AreEqual(false, model.IsReadOnly);
        Assert.IsFalse(new FileInfo(a).IsReadOnly);
        Assert.IsFalse(model.HasMessage);
    }

    [TestMethod]
    public async Task CompressionAndEncryption_GoThroughThePlatform()
    {
        using var temp = new TempDirectory();
        var a = temp.CreateFile("a.txt");
        var service = new FakeAttributes();
        var model = new AttributesViewModel([a], service, Text, CancellationToken.None);
        await model.LoadAsync();

        await model.ApplyAsync(EditableAttributes.Compressed, on: true);
        await model.ApplyAsync(EditableAttributes.Encrypted, on: true);

        CollectionAssert.AreEqual(new[] { "compress True a.txt", "encrypt True a.txt" }, service.Calls);
    }

    [TestMethod]
    public async Task OnlyWhatEveryItemSupports_IsOffered()
    {
        using var temp = new TempDirectory();
        var model = new AttributesViewModel([temp.CreateFile("a.txt")], PortableItemAttributeService.Instance, Text, CancellationToken.None);

        await model.LoadAsync();

        Assert.IsTrue(model.CanReadOnly);
        Assert.IsFalse(model.CanHidden || model.HasAdvanced);
    }

    [TestMethod]
    public async Task General_ShowsSizeOnDisk()
    {
        using var temp = new TempDirectory();
        var file = temp.CreateFile("a.txt", "hello");
        using var model = Create(new FakeAttributes(allocated: 4096), file);

        await model.LoadAsync();

        var row = model.General.Single(r => r.Label == Text["Property.SizeOnDisk"]);
        StringAssert.Contains(row.Value, "4");
        Assert.IsNotNull(model.Attributes);
    }

    [TestMethod]
    public async Task UnknownSizeOnDisk_IsLeftOut()
    {
        using var temp = new TempDirectory();
        using var model = Create(new FakeAttributes(allocated: null, unit: null), temp.CreateFile("a.txt"));

        await model.LoadAsync();

        Assert.IsFalse(model.General.Any(r => r.Label == Text["Property.SizeOnDisk"]));
    }

    [TestMethod]
    public async Task DownloadedFile_CanBeUnblocked()
    {
        using var temp = new TempDirectory();
        var service = new FakeAttributes(new DownloadMark(3, "https://example.org/setup.exe", null));
        using var model = Create(service, temp.CreateFile("setup.exe"));

        await model.LoadAsync();
        Assert.IsTrue(model.IsBlocked);
        Assert.AreEqual("https://example.org/setup.exe", model.DownloadSource);

        await model.UnblockCommand.ExecuteAsync(null);

        Assert.IsFalse(model.IsBlocked);
        Assert.AreEqual(Text["Properties.Unblocked"], model.UnblockMessage);
        Assert.IsFalse(model.UnblockCommand.CanExecute(null));
    }

    [TestMethod]
    public async Task DocumentEditor_SavesIntoTheFile()
    {
        using var temp = new TempDirectory();
        var path = Docx(temp, "plan.docx");
        var editor = new DocumentPropertiesViewModel(path, Text, confirm: null, CancellationToken.None);
        var changed = 0;
        editor.FileChanged += (_, _) => changed++;

        await editor.LoadAsync();
        Assert.AreEqual("Plan", editor.Title);
        Assert.IsFalse(editor.IsDirty);
        Assert.IsFalse(editor.SaveCommand.CanExecute(null));

        editor.Title = "Budget 2026";
        editor.Tags = "finance";
        Assert.IsTrue(editor.IsDirty);
        await editor.SaveCommand.ExecuteAsync(null);

        Assert.IsFalse(editor.IsDirty);
        Assert.AreEqual(1, changed);
        Assert.AreEqual("Budget 2026", DocumentPropertiesEditor.Read(path).Title);
        Assert.AreEqual("finance", DocumentPropertiesEditor.Read(path).Tags);
        Assert.AreEqual(Text["DocumentProperties.Saved"], editor.Message);
    }

    [TestMethod]
    public async Task RemovingProperties_MakesACopy_OrAsksBeforeChangingTheFile()
    {
        using var temp = new TempDirectory();
        var path = Docx(temp, "plan.docx");
        var answer = DialogResult.Cancel;
        var asked = 0;
        var editor = new DocumentPropertiesViewModel(path, Text, _ =>
        {
            asked++;
            return Task.FromResult(new ConfirmResponse(answer, false));
        }, CancellationToken.None);
        await editor.LoadAsync();

        await editor.RemoveToCopyCommand.ExecuteAsync(null);
        var copy = temp.Combine("plan - " + Text["Item.CopySuffix"] + ".docx");
        Assert.IsTrue(File.Exists(copy));
        Assert.AreEqual(string.Empty, DocumentPropertiesEditor.Read(copy).Title);
        Assert.AreEqual("Plan", DocumentPropertiesEditor.Read(path).Title);
        Assert.AreEqual(0, asked, "a copy needs no confirmation");

        await editor.RemoveFromFileCommand.ExecuteAsync(null);
        Assert.AreEqual(1, asked);
        Assert.AreEqual("Plan", DocumentPropertiesEditor.Read(path).Title, "cancelled");

        answer = DialogResult.Primary;
        await editor.RemoveFromFileCommand.ExecuteAsync(null);
        Assert.AreEqual(string.Empty, DocumentPropertiesEditor.Read(path).Title);
        Assert.AreEqual(string.Empty, editor.Title, "the editor shows the file as it is now");
    }

    [TestMethod]
    public void DetailsTab_OffersTheEditorOnlyWhereItApplies()
    {
        Assert.IsTrue(new DetailsTabViewModel("/data/report.docx", Text, CancellationToken.None).HasEditor);
        Assert.IsTrue(new DetailsTabViewModel("/data/photo.jpg", Text, CancellationToken.None).Editor is { CanEdit: false, CanRemove: true });
        Assert.IsFalse(new DetailsTabViewModel("/data/notes.txt", Text, CancellationToken.None).HasEditor);
        Assert.IsFalse(new DocumentPropertiesViewModel("/data/photo.jpg", Text, confirm: null, CancellationToken.None).RemoveFromFileCommand.CanExecute(null),
            "without a way to ask, the file itself is never changed");
    }

    [TestMethod]
    public void NewTexts_AreTranslated()
    {
        var ukrainian = new Localizer();
        ukrainian.SetLanguage("uk");
        foreach (var key in (string[])["Property.SizeOnDisk", "Properties.Unblock", "Properties.BlockedMessage", "Attributes.Advanced", "Attributes.Compress",
            "Attributes.Encrypt", "DocumentProperties.RemoveTitle", "DocumentProperties.RemoveToCopy", "DocumentProperties.Save"])
        {
            Assert.IsTrue(Text.HasKey(key), key);
            Assert.AreNotEqual(Text[key], ukrainian[key], key);
        }
    }

    private static string Docx(TempDirectory temp, string name)
    {
        var path = temp.Combine(name);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        Add(archive, "[Content_Types].xml", "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"xml\" ContentType=\"application/xml\"/></Types>");
        Add(archive, "word/document.xml", "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"/>");
        Add(archive, "docProps/core.xml", "<cp:coreProperties xmlns:cp=\"http://schemas.openxmlformats.org/package/2006/metadata/core-properties\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\"><dc:title>Plan</dc:title><dc:creator>Olena</dc:creator></cp:coreProperties>");
        return path;

        static void Add(ZipArchive archive, string entry, string content)
        {
            using var writer = new StreamWriter(archive.CreateEntry(entry).Open(), new UTF8Encoding(false));
            writer.Write(content);
        }
    }
}
