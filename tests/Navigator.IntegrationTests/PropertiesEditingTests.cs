using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Navigator.Core.Documents;
using Navigator.Core.Imaging;
using Navigator.Core.IO;
using Navigator.Core.Platform;
using Navigator.Platform;
using Navigator.Tests;

namespace Navigator.IntegrationTests;

/// <summary>Builders for the small documents and pictures the properties tests work on.</summary>
internal static class SampleFiles
{
    private const string CoreXml = """
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <cp:coreProperties xmlns:cp="http://schemas.openxmlformats.org/package/2006/metadata/core-properties" xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:dcterms="http://purl.org/dc/terms/" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"><dc:title>Quarterly plan</dc:title><dc:creator>Olena Koval</dc:creator><cp:lastModifiedBy>Ivan</cp:lastModifiedBy><cp:keywords>plan; q3</cp:keywords><dcterms:created xsi:type="dcterms:W3CDTF">2025-01-02T03:04:05Z</dcterms:created><dcterms:modified xsi:type="dcterms:W3CDTF">2025-02-03T04:05:06Z</dcterms:modified></cp:coreProperties>
        """;

    private const string AppXml = """
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <Properties xmlns="http://schemas.openxmlformats.org/officeDocument/2006/extended-properties"><Application>Microsoft Office Word</Application><Company>Contoso</Company><Manager>Petro</Manager></Properties>
        """;

    private const string ContentTypes = """
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/></Types>
        """;

    private const string Rels = """
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/></Relationships>
        """;

    public const string Body = "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p><w:r><w:t>Hello</w:t></w:r></w:p></w:body></w:document>";

    public static string Docx(TempDirectory temp, string name, bool withProperties = true)
    {
        var path = temp.Combine(name);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        Add(archive, "[Content_Types].xml", ContentTypes);
        Add(archive, "_rels/.rels", Rels);
        Add(archive, "word/document.xml", Body);
        if (withProperties)
        {
            Add(archive, "docProps/core.xml", CoreXml);
            Add(archive, "docProps/app.xml", AppXml);
        }

        return path;
    }

    public static string Part(string path, string name)
    {
        using var archive = ZipFile.OpenRead(path);
        using var reader = new StreamReader(archive.GetEntry(name)!.Open());
        return reader.ReadToEnd();
    }

    /// <summary>SOI, JFIF APP0, an EXIF APP1 (orientation and a camera model), a comment, a scan and EOI.</summary>
    public static byte[] Jpeg(ImageOrientation? orientation)
    {
        var output = new MemoryStream();
        output.Write([0xFF, 0xD8]);
        Segment(output, 0xE0, [.. "JFIF\0"u8, 1, 1, 0, 0, 1, 0, 1, 0, 0]);
        if (orientation is { } value)
        {
            var tiff = new byte[8 + 2 + 12 + 12 + 4 + 8];
            "MM\0*"u8.CopyTo(tiff);
            BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(4), 8);
            BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(8), 2);
            BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(10), 0x0112); // orientation
            BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(12), 3);
            BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(14), 1);
            BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(18), (ushort)value);
            BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(22), 0x0110); // camera model, ASCII, 8 bytes at 38
            BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(24), 2);
            BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(26), 8);
            BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(30), 38);
            "SECRET1\0"u8.CopyTo(tiff.AsSpan(38));
            Segment(output, 0xE1, [.. "Exif\0\0"u8, .. tiff]);
        }

        Segment(output, 0xFE, "taken at home"u8.ToArray());
        Segment(output, 0xDA, [1, 1, 0, 0, 63, 0]);
        output.Write([0x12, 0x34, 0x56, 0xFF, 0xD9]);
        return output.ToArray();
    }

    /// <summary>Signature, IHDR, a tEXt "Author" chunk, IDAT and IEND (CRCs are not checked by the remover).</summary>
    public static byte[] Png()
    {
        var output = new MemoryStream();
        output.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Chunk(output, "IHDR", [0, 0, 0, 1, 0, 0, 0, 1, 8, 2, 0, 0, 0]);
        Chunk(output, "tEXt", [.. "Author\0Olena"u8]);
        Chunk(output, "IDAT", [1, 2, 3]);
        Chunk(output, "IEND", []);
        return output.ToArray();
    }

    private static void Add(ZipArchive archive, string name, string content)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private static void Segment(Stream output, byte marker, byte[] data)
    {
        output.Write([0xFF, marker, (byte)((data.Length + 2) >> 8), (byte)(data.Length + 2)]);
        output.Write(data);
    }

    private static void Chunk(Stream output, string type, byte[] data)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)data.Length);
        output.Write(length);
        output.Write(Encoding.ASCII.GetBytes(type));
        output.Write(data);
        output.Write([0, 0, 0, 0]);
    }
}

[TestClass]
public sealed class DocumentPropertiesEditorTests
{
    [TestMethod]
    public void Read_GivesTheCoreProperties()
    {
        using var temp = new TempDirectory();
        var path = SampleFiles.Docx(temp, "plan.docx");

        var properties = DocumentPropertiesEditor.Read(path);

        Assert.AreEqual("Quarterly plan", properties.Title);
        Assert.AreEqual("Olena Koval", properties.Authors);
        Assert.AreEqual("plan; q3", properties.Tags);
        Assert.AreEqual(string.Empty, properties.Subject);
        Assert.IsTrue(DocumentPropertiesEditor.CanEdit(path));
        Assert.IsFalse(DocumentPropertiesEditor.CanEdit("notes.txt"));
    }

    [TestMethod]
    public void Write_RoundTrips_RemovesEmptyValues_AndKeepsTheDocument()
    {
        using var temp = new TempDirectory();
        var path = SampleFiles.Docx(temp, "plan.docx");

        DocumentPropertiesEditor.Write(path, new EditableDocumentProperties("New title", "Budget", "A; B", string.Empty, "Line one\nLine two", "Finance"));

        var properties = DocumentPropertiesEditor.Read(path);
        Assert.AreEqual(new EditableDocumentProperties("New title", "Budget", "A; B", string.Empty, "Line one\nLine two", "Finance"), properties);
        var core = SampleFiles.Part(path, "docProps/core.xml");
        Assert.IsFalse(core.Contains("keywords", StringComparison.Ordinal), "an emptied value removes its element");
        StringAssert.Contains(core, "Ivan", "properties the editor does not show are kept");
        Assert.AreEqual(SampleFiles.Body, SampleFiles.Part(path, "word/document.xml"));
        Assert.AreEqual(0, Directory.GetFiles(temp.Path, "*.navigator-partial", SearchOption.AllDirectories).Length);
    }

    [TestMethod]
    public void Write_AddsCorePropertiesToAPackageWithout()
    {
        using var temp = new TempDirectory();
        var path = SampleFiles.Docx(temp, "bare.docx", withProperties: false);
        Assert.AreEqual(EditableDocumentProperties.Empty, DocumentPropertiesEditor.Read(path));

        DocumentPropertiesEditor.Write(path, EditableDocumentProperties.Empty with { Title = "Named" });

        Assert.AreEqual("Named", DocumentPropertiesEditor.Read(path).Title);
        StringAssert.Contains(SampleFiles.Part(path, "[Content_Types].xml"), "/docProps/core.xml");
        StringAssert.Contains(SampleFiles.Part(path, "_rels/.rels"), "metadata/core-properties");
    }

    [TestMethod]
    public void NotAPackage_IsRefused_AndLeftAlone()
    {
        using var temp = new TempDirectory();
        var path = temp.CreateFile("fake.docx", "plain text");

        Assert.ThrowsExactly<InvalidDataException>(() => DocumentPropertiesEditor.Write(path, EditableDocumentProperties.Empty));
        Assert.AreEqual("plain text", File.ReadAllText(path));
    }
}

[TestClass]
public sealed class PersonalInfoRemoverTests
{
    [TestMethod]
    public void OfficeDocument_LosesEverythingButItsDates()
    {
        using var temp = new TempDirectory();
        var source = SampleFiles.Docx(temp, "plan.docx");
        var copy = temp.Combine("plan - Copy.docx");

        PersonalInfoRemover.Remove(source, copy);

        var core = SampleFiles.Part(copy, "docProps/core.xml");
        foreach (var gone in (string[])["Quarterly plan", "Olena", "Ivan", "q3"])
            Assert.IsFalse(core.Contains(gone, StringComparison.Ordinal), gone);
        StringAssert.Contains(core, "2025-01-02T03:04:05Z");
        StringAssert.Contains(core, "2025-02-03T04:05:06Z");
        var app = SampleFiles.Part(copy, "docProps/app.xml");
        Assert.IsFalse(app.Contains("Contoso", StringComparison.Ordinal));
        Assert.IsFalse(app.Contains("Petro", StringComparison.Ordinal));
        StringAssert.Contains(app, "Microsoft Office Word");
        Assert.AreEqual("Quarterly plan", DocumentPropertiesEditor.Read(source).Title, "the original is untouched");
    }

    [TestMethod]
    public void Jpeg_LosesExifAndComments_ButKeepsItsOrientation()
    {
        var stripped = PersonalInfoRemover.StripJpeg(SampleFiles.Jpeg(ImageOrientation.Rotate90));

        Assert.IsFalse(Contains(stripped, "SECRET1"u8));
        Assert.IsFalse(Contains(stripped, "taken at home"u8));
        Assert.IsTrue(Contains(stripped, "JFIF"u8));
        CollectionAssert.AreEqual(new byte[] { 0x12, 0x34, 0x56, 0xFF, 0xD9 }, stripped[^5..], "the scan is copied as is");
        using var stream = new MemoryStream(stripped);
        Assert.AreEqual(ImageOrientation.Rotate90, JpegOrientation.Read(stream));
    }

    [TestMethod]
    public void UprightJpeg_HasNoExifLeft()
    {
        var stripped = PersonalInfoRemover.StripJpeg(SampleFiles.Jpeg(ImageOrientation.Normal));

        Assert.IsFalse(Contains(stripped, "Exif"u8));
        Assert.IsFalse(Contains(stripped, "SECRET1"u8));
        Assert.ThrowsExactly<InvalidDataException>(() => PersonalInfoRemover.StripJpeg([1, 2, 3, 4]));
    }

    [TestMethod]
    public void Png_LosesTextChunks()
    {
        var stripped = PersonalInfoRemover.StripPng(SampleFiles.Png());

        Assert.IsFalse(Contains(stripped, "tEXt"u8));
        Assert.IsFalse(Contains(stripped, "Olena"u8));
        Assert.IsTrue(Contains(stripped, "IHDR"u8) && Contains(stripped, "IDAT"u8) && Contains(stripped, "IEND"u8));
        Assert.AreEqual(SampleFiles.Png().Length - (12 + "Author\0Olena".Length), stripped.Length);
    }

    [TestMethod]
    public void RemovingInPlace_ReplacesTheFile()
    {
        using var temp = new TempDirectory();
        var path = temp.Combine("photo.jpg");
        File.WriteAllBytes(path, SampleFiles.Jpeg(ImageOrientation.Normal));

        PersonalInfoRemover.Remove(path, path);

        Assert.IsFalse(Contains(File.ReadAllBytes(path), "SECRET1"u8));
        Assert.AreEqual(1, Directory.GetFiles(temp.Path).Length, "no temporary file is left");
        Assert.AreEqual(PropertyCarrier.Png, PersonalInfoRemover.Carrier("a.PNG"));
        Assert.IsFalse(PersonalInfoRemover.CanRemove("a.txt"));
    }

    private static bool Contains(byte[] data, ReadOnlySpan<byte> value) => data.AsSpan().IndexOf(value) >= 0;
}

[TestClass]
public sealed class AttributeEditingTests
{
    [TestMethod]
    public void ZoneIdentifier_DescribesInternetDownloads()
    {
        var mark = ZoneIdentifier.Parse("[ZoneTransfer]\r\nZoneId=3\r\nReferrerUrl=https://example.org/\r\nHostUrl=https://example.org/setup.exe\r\n");

        Assert.IsNotNull(mark);
        Assert.AreEqual(3, mark.ZoneId);
        Assert.AreEqual("https://example.org/setup.exe", mark.Source);
        Assert.AreEqual("https://example.org/", mark.Referrer);
        Assert.IsNull(ZoneIdentifier.Parse("[ZoneTransfer]\nZoneId=2\n"), "trusted sites are not blocked");
        Assert.IsNull(ZoneIdentifier.Parse("garbage"));
        Assert.IsNull(ZoneIdentifier.Parse(null));
        Assert.AreEqual("Safari", ZoneIdentifier.ParseQuarantine("0083;65f1a2b3;Safari;ABC")?.Source);
        Assert.IsNull(ZoneIdentifier.ParseQuarantine("  "));
    }

    [TestMethod]
    public void Common_IsMixedWhenItemsDiffer()
    {
        Assert.AreEqual(true, ItemAttributes.Common([FileAttributes.ReadOnly, FileAttributes.ReadOnly | FileAttributes.Archive], FileAttributes.ReadOnly));
        Assert.AreEqual(false, ItemAttributes.Common([FileAttributes.Normal], FileAttributes.Hidden));
        Assert.IsNull(ItemAttributes.Common([FileAttributes.ReadOnly, FileAttributes.Normal], FileAttributes.ReadOnly));
        Assert.AreEqual(false, ItemAttributes.Common([], FileAttributes.Hidden));
    }

    [TestMethod]
    public void RoundUp_FollowsTheAllocationUnit()
    {
        Assert.AreEqual(4096, ItemAttributes.RoundUp(1, 4096));
        Assert.AreEqual(4096, ItemAttributes.RoundUp(4096, 4096));
        Assert.AreEqual(8192, ItemAttributes.RoundUp(4097, 4096));
        Assert.AreEqual(0, ItemAttributes.RoundUp(0, 4096));
        Assert.AreEqual(123, ItemAttributes.RoundUp(123, 0));
    }

    [TestMethod]
    public void ReadOnly_CanBeSetAndCleared()
    {
        using var temp = new TempDirectory();
        var file = temp.CreateFile("a.txt");

        var set = ItemAttributes.Change(file, FileAttributes.ReadOnly, 0);
        Assert.IsTrue((set & FileAttributes.ReadOnly) != 0);
        Assert.IsTrue(new FileInfo(file).IsReadOnly);

        ItemAttributes.Change(file, 0, FileAttributes.ReadOnly);
        Assert.IsFalse(new FileInfo(file).IsReadOnly);
    }

    [TestMethod]
    public void FolderStatistics_CountSizeOnDisk()
    {
        using var temp = new TempDirectory();
        temp.CreateFile("d/a.txt", new string('x', 10));
        temp.CreateFile("d/b.txt", new string('x', 5000));

        var statistics = FolderStatisticsCalculator.Calculate(temp.Combine("d"), allocationUnit: 4096);

        Assert.AreEqual(5010, statistics.TotalBytes);
        Assert.AreEqual(4096 + 8192, statistics.AllocatedBytes);
        Assert.AreEqual(5010, FolderStatisticsCalculator.Calculate(temp.Combine("d"), allocationUnit: 0).AllocatedBytes);
    }

    [TestMethod]
    public async Task PlatformService_ReportsSizeOnDiskAndEditableFlags()
    {
        using var temp = new TempDirectory();
        var file = temp.CreateFile("data.bin", new string('x', 100));
        var service = PlatformServices.CreateItemAttributes();

        Assert.IsTrue(service.GetEditable(file).HasFlag(EditableAttributes.ReadOnly));
        if (await service.GetAllocatedSizeAsync(file) is { } allocated)
            Assert.IsTrue(allocated is 0 or >= 100, allocated.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (await service.GetAllocationUnitAsync(file) is { } unit)
            Assert.IsTrue(unit is >= 512 and <= 1024 * 1024);
        Assert.IsNull(await service.GetDownloadMarkAsync(file), "a file created here was not downloaded");
        Assert.IsTrue(await service.RemoveDownloadMarkAsync(file));
    }

    [TestMethod]
    [DataRow("8 512", null, 4096L)]
    [DataRow("16", 512L, 8192L)]
    [DataRow("", 512L, null)]
    [DataRow("x 512", null, null)]
    public void StatOutput_IsParsed(string output, long? blockSize, long? expected)
        => Assert.AreEqual(expected, Navigator.Platform.ItemProperties.UnixStat.ParseBlocks(output, blockSize));
}
