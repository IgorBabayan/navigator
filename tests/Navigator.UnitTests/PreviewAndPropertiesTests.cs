using System.Buffers.Binary;
using System.Formats.Asn1;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Navigator.Core.Customization;
using Navigator.Core.Documents;
using Navigator.Core.Imaging;
using Navigator.Core.IO;
using Navigator.Core.Media;
using Navigator.Core.Platform;
using Navigator.Core.Settings;
using Navigator.Core.Signatures;
using Navigator.Platform.Preview;
using Navigator.Presentation.Details;
using Navigator.Presentation.Localization;
using Navigator.Tests;

namespace Navigator.UnitTests;

[TestClass]
public sealed class MediaInfoTests
{
    [TestMethod]
    public void Wav_ReadsFormatDurationAndInfoTags()
    {
        using var stream = new MemoryStream();
        var data = new byte[44100 * 2 * 2]; // one second, 16-bit stereo
        var info = Chunk("INAM", "Morning\0"u8.ToArray());
        var list = Concat("INFO"u8.ToArray(), info);
        var fmt = new byte[16];
        BinaryPrimitives.WriteUInt16LittleEndian(fmt, 1);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(2), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(4), 44100);
        BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(8), 44100 * 4);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(12), 4);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(14), 16);
        var body = Concat("WAVE"u8.ToArray(), Chunk("fmt ", fmt), Chunk("LIST", list), Chunk("data", data));
        stream.Write(Chunk("RIFF", body));

        var media = MediaInfoReader.Read(stream)!;
        Assert.AreEqual("WAV", media.Format);
        Assert.AreEqual(44100, media.SampleRate);
        Assert.AreEqual(2, media.Channels);
        Assert.AreEqual(16, media.BitsPerSample);
        Assert.AreEqual("PCM", media.AudioCodec);
        Assert.AreEqual(1.0, media.Duration!.Value.TotalSeconds, 0.001);
        Assert.AreEqual("Morning", media.Title);
    }

    [TestMethod]
    public void Mp3_ReadsId3TagsCoverAndXingDuration()
    {
        var cover = JpegStub();
        var frames = Concat(
            Id3Frame("TIT2", [3, .. "Song"u8.ToArray()]),
            Id3Frame("TPE1", [1, 0xFF, 0xFE, .. Encoding.Unicode.GetBytes("Артист")]),
            Id3Frame("APIC", [0, .. "image/jpeg"u8.ToArray(), 0, 3, 0, .. cover]));
        var header = new byte[10];
        "ID3"u8.CopyTo(header);
        header[3] = 3;
        WriteSyncsafe(header.AsSpan(6), frames.Length);

        // MPEG-1 Layer III, 128 kbit/s, 44.1 kHz, stereo, with a Xing header of 1000 frames.
        var frame = new byte[417];
        frame[0] = 0xFF;
        frame[1] = 0xFB;
        frame[2] = 0x90;
        frame[3] = 0x00;
        "Xing"u8.CopyTo(frame.AsSpan(36));
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(40), 1);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(44), 1000);
        using var stream = new MemoryStream(Concat(header, frames, frame, new byte[4096]));

        var media = MediaInfoReader.Read(stream, includeCoverArt: true)!;
        Assert.AreEqual("MP3", media.Format);
        Assert.AreEqual("Song", media.Title);
        Assert.AreEqual("Артист", media.Artist);
        Assert.AreEqual(44100, media.SampleRate);
        Assert.AreEqual(2, media.Channels);
        Assert.AreEqual(1000 * 1152 / 44100.0, media.Duration!.Value.TotalSeconds, 0.01);
        CollectionAssert.AreEqual(cover, media.CoverArt);

        stream.Position = 0;
        Assert.IsNull(MediaInfoReader.Read(stream)!.CoverArt, "pictures are only read when asked for");
    }

    [TestMethod]
    public void Flac_ReadsStreamInfoAndComments()
    {
        var streamInfo = new byte[34];
        // 48 kHz, 2 channels, 24 bits, 96000 samples (two seconds).
        var rate = 48000;
        streamInfo[10] = (byte)(rate >> 12);
        streamInfo[11] = (byte)(rate >> 4);
        streamInfo[12] = (byte)(((rate & 0xF) << 4) | ((2 - 1) << 1) | ((24 - 1) >> 4));
        streamInfo[13] = (byte)(((24 - 1) & 0xF) << 4);
        BinaryPrimitives.WriteUInt32BigEndian(streamInfo.AsSpan(14), 96000);
        var comments = VorbisComments("TITLE=Live", "ARTIST=Band", "DATE=2021-05-01");
        var flac = Concat("fLaC"u8.ToArray(), FlacBlock(0, streamInfo, last: false), FlacBlock(4, comments, last: true), new byte[1000]);

        var media = MediaInfoReader.Read(new MemoryStream(flac))!;
        Assert.AreEqual("FLAC", media.Format);
        Assert.AreEqual(48000, media.SampleRate);
        Assert.AreEqual(2, media.Channels);
        Assert.AreEqual(24, media.BitsPerSample);
        Assert.AreEqual(2.0, media.Duration!.Value.TotalSeconds, 0.001);
        Assert.AreEqual("Live", media.Title);
        Assert.AreEqual("Band", media.Artist);
        Assert.AreEqual("2021-05-01", media.Year);
    }

    [TestMethod]
    public void Mp4_ReadsDurationTracksAndTags()
    {
        var mvhd = new byte[100];
        BinaryPrimitives.WriteUInt32BigEndian(mvhd.AsSpan(12), 1000);
        BinaryPrimitives.WriteUInt32BigEndian(mvhd.AsSpan(16), 90_500);
        var tkhd = new byte[84];
        BinaryPrimitives.WriteUInt32BigEndian(tkhd.AsSpan(76), 1920u << 16);
        BinaryPrimitives.WriteUInt32BigEndian(tkhd.AsSpan(80), 1080u << 16);
        var hdlr = new byte[24];
        "vide"u8.CopyTo(hdlr.AsSpan(8));
        var stsd = new byte[8 + 86];
        BinaryPrimitives.WriteUInt32BigEndian(stsd.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(stsd.AsSpan(8), 86);
        "avc1"u8.CopyTo(stsd.AsSpan(12));
        var video = Atom("trak", Atom("tkhd", tkhd), Atom("mdia", Atom("hdlr", hdlr), Atom("minf", Atom("stbl", Atom("stsd", stsd)))));

        var title = Concat([0, 0, 0, 1, 0, 0, 0, 0], "Holiday"u8.ToArray());
        var ilst = Atom("ilst", Atom("\u00A9nam", Atom("data", title)));
        var meta = Atom("meta", [0, 0, 0, 0], Atom("hdlr", new byte[24]), ilst);
        var moov = Atom("moov", Atom("mvhd", mvhd), video, Atom("udta", meta));
        var ftyp = Atom("ftyp", "isom"u8.ToArray(), new byte[4]);
        var file = Concat(ftyp, Atom("mdat", new byte[2048]), moov); // moov at the end, as cameras write it

        var media = MediaInfoReader.Read(new MemoryStream(file))!;
        Assert.AreEqual("MPEG-4", media.Format);
        Assert.IsTrue(media.HasVideo);
        Assert.AreEqual(1920, media.Width);
        Assert.AreEqual(1080, media.Height);
        Assert.AreEqual("H.264", media.VideoCodec);
        Assert.AreEqual(90.5, media.Duration!.Value.TotalSeconds, 0.001);
        Assert.AreEqual("Holiday", media.Title);
    }

    [TestMethod]
    public void Matroska_ReadsInfoAndTracks()
    {
        var info = Ebml(0x1549A966, Concat(Ebml(0x2AD7B1, [0x0F, 0x42, 0x40]), Ebml(0x4489, DoubleBytes(12_000)), Ebml(0x7BA9, "Clip"u8.ToArray())));
        var video = Ebml(0xAE, Concat(Ebml(0x83, [1]), Ebml(0x86, "V_VP9"u8.ToArray()), Ebml(0xE0, Concat(Ebml(0xB0, [0x05, 0x00]), Ebml(0xBA, [0x02, 0xD0])))));
        var audio = Ebml(0xAE, Concat(Ebml(0x83, [2]), Ebml(0x86, "A_OPUS"u8.ToArray()), Ebml(0xE1, Concat(Ebml(0xB5, DoubleBytes(48000)), Ebml(0x9F, [2])))));
        var tracks = Ebml(0x1654AE6B, Concat(video, audio));
        var file = Concat(Ebml(0x1A45DFA3, Ebml(0x4282, "webm"u8.ToArray())), Ebml(0x18538067, Concat(info, tracks, Ebml(0x1F43B675, new byte[16]))));

        var media = MediaInfoReader.Read(new MemoryStream(file))!;
        Assert.AreEqual("WebM", media.Format);
        Assert.AreEqual("VP9", media.VideoCodec);
        Assert.AreEqual(1280, media.Width);
        Assert.AreEqual(720, media.Height);
        Assert.AreEqual("Opus", media.AudioCodec);
        Assert.AreEqual(48000, media.SampleRate);
        Assert.AreEqual(12.0, media.Duration!.Value.TotalSeconds, 0.001);
        Assert.AreEqual("Clip", media.Title);
    }

    [TestMethod]
    public void Ogg_ReadsVorbisHeadersAndDuration()
    {
        var identification = new byte[30];
        "\x01vorbis"u8.CopyTo(identification);
        identification[11] = 2;
        BinaryPrimitives.WriteUInt32LittleEndian(identification.AsSpan(12), 44100);
        var comments = Concat("\x03vorbis"u8.ToArray(), VorbisComments("TITLE=Rain"));
        var first = OggPage(serial: 7, granule: 0, identification, comments);
        var last = OggPage(serial: 7, granule: 44100 * 3, new byte[10]);

        var media = MediaInfoReader.Read(new MemoryStream(Concat(first, new byte[500], last)))!;
        Assert.AreEqual("Ogg Vorbis", media.Format);
        Assert.AreEqual(44100, media.SampleRate);
        Assert.AreEqual(2, media.Channels);
        Assert.AreEqual("Rain", media.Title);
        Assert.AreEqual(3.0, media.Duration!.Value.TotalSeconds, 0.001);
    }

    [TestMethod]
    public void Garbage_IsNotRecognizedAndTruncatedHeadersDoNotThrow()
    {
        Assert.IsNull(MediaInfoReader.Read(new MemoryStream(Encoding.ASCII.GetBytes("just some text, not media"))));
        var truncated = Concat("fLaC"u8.ToArray(), [0x00, 0x00, 0x00, 0x22], new byte[8]);
        Assert.AreEqual("FLAC", MediaInfoReader.Read(new MemoryStream(truncated))!.Format);
        var hostile = Atom("moov", Atom("trak", Atom("mdia", Atom("hdlr", [1, 2]))));
        Assert.IsNotNull(MediaInfoReader.Read(new MemoryStream(Concat(Atom("ftyp", new byte[8]), hostile))));
    }

    internal static byte[] JpegStub() => [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4, 0xFF, 0xD9];

    private static byte[] Chunk(string id, byte[] data)
    {
        var chunk = new byte[8 + data.Length + (data.Length & 1)];
        Encoding.ASCII.GetBytes(id).CopyTo(chunk, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(4), (uint)data.Length);
        data.CopyTo(chunk, 8);
        return chunk;
    }

    private static byte[] Id3Frame(string id, byte[] data)
    {
        var frame = new byte[10 + data.Length];
        Encoding.ASCII.GetBytes(id).CopyTo(frame, 0);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4), data.Length);
        data.CopyTo(frame, 10);
        return frame;
    }

    private static void WriteSyncsafe(Span<byte> target, int value)
    {
        target[0] = (byte)((value >> 21) & 0x7F);
        target[1] = (byte)((value >> 14) & 0x7F);
        target[2] = (byte)((value >> 7) & 0x7F);
        target[3] = (byte)(value & 0x7F);
    }

    private static byte[] FlacBlock(int type, byte[] data, bool last)
        => Concat([(byte)((last ? 0x80 : 0) | type), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length], data);

    private static byte[] VorbisComments(params string[] comments)
    {
        using var stream = new MemoryStream();
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(number, 4);
        stream.Write(number);
        stream.Write("test"u8);
        BinaryPrimitives.WriteUInt32LittleEndian(number, (uint)comments.Length);
        stream.Write(number);
        foreach (var comment in comments)
        {
            var bytes = Encoding.UTF8.GetBytes(comment);
            BinaryPrimitives.WriteUInt32LittleEndian(number, (uint)bytes.Length);
            stream.Write(number);
            stream.Write(bytes);
        }

        return stream.ToArray();
    }

    private static byte[] Atom(string type, params byte[][] children)
    {
        var body = Concat(children);
        var atom = new byte[8 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(atom, (uint)atom.Length);
        Encoding.Latin1.GetBytes(type).CopyTo(atom, 4);
        body.CopyTo(atom, 8);
        return atom;
    }

    private static byte[] Ebml(long id, byte[] data)
    {
        var idBytes = id > 0xFFFFFF ? 4 : id > 0xFFFF ? 3 : id > 0xFF ? 2 : 1;
        var element = new List<byte>();
        for (var i = idBytes - 1; i >= 0; i--)
            element.Add((byte)(id >> (8 * i)));
        element.Add(0x01); // 8-byte size: marker byte, then 7 bytes
        Span<byte> size = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(size, data.Length);
        element.AddRange(size[1..].ToArray());
        element.AddRange(data);
        return [.. element];
    }

    private static byte[] DoubleBytes(double value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteDoubleBigEndian(bytes, value);
        return bytes;
    }

    private static byte[] OggPage(uint serial, long granule, params byte[][] packets)
    {
        var lacing = new List<byte>();
        foreach (var packet in packets)
        {
            var remaining = packet.Length;
            while (remaining >= 255)
            {
                lacing.Add(255);
                remaining -= 255;
            }

            lacing.Add((byte)remaining);
        }

        var header = new byte[27];
        "OggS"u8.CopyTo(header);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(6), granule);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(14), serial);
        header[26] = (byte)lacing.Count;
        return Concat([header, [.. lacing], .. packets]);
    }

    internal static byte[] Concat(params byte[][] parts)
    {
        var result = new byte[parts.Sum(p => p.Length)];
        var offset = 0;
        foreach (var part in parts)
        {
            part.CopyTo(result, offset);
            offset += part.Length;
        }

        return result;
    }
}

[TestClass]
public sealed class DocumentReaderTests
{
    [TestMethod]
    public void Docx_ReadsParagraphsAndProperties()
    {
        using var temp = new TempDirectory();
        var path = temp.Combine("report.docx");
        WriteZip(path,
            ("word/document.xml", """
                <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body>
                <w:p><w:r><w:t>Quarterly</w:t></w:r><w:r><w:t xml:space="preserve"> report</w:t></w:r></w:p>
                <w:p><w:r><w:t>Second</w:t><w:tab/><w:t>line</w:t></w:r></w:p>
                </w:body></w:document>
                """),
            ("docProps/core.xml", """
                <cp:coreProperties xmlns:cp="http://schemas.openxmlformats.org/package/2006/metadata/core-properties" xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:dcterms="http://purl.org/dc/terms/">
                <dc:title>Q3</dc:title><dc:creator>Ann</dc:creator><cp:lastModifiedBy>Bob</cp:lastModifiedBy><dcterms:modified>2026-01-02T03:04:05Z</dcterms:modified></cp:coreProperties>
                """),
            ("docProps/app.xml", """<Properties xmlns="http://schemas.openxmlformats.org/officeDocument/2006/extended-properties"><Pages>4</Pages><Words>1234</Words></Properties>"""));

        var document = OfficeDocumentReader.Read(path)!;
        Assert.AreEqual("Quarterly report\nSecond\tline", document.Text);
        Assert.AreEqual("Q3", document.Title);
        Assert.AreEqual("Ann", document.Author);
        Assert.AreEqual("Bob", document.LastModifiedBy);
        Assert.AreEqual(4, document.Pages);
        Assert.AreEqual(1234, document.Words);
        Assert.AreEqual(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), document.Modified);
        Assert.IsFalse(document.IsTruncated);
    }

    [TestMethod]
    public void Xlsx_ReadsSharedStringsOfTheFirstSheet()
    {
        using var temp = new TempDirectory();
        var path = temp.Combine("book.xlsx");
        WriteZip(path,
            ("xl/sharedStrings.xml", """<sst xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><si><t>Name</t></si><si><r><t>Ag</t></r><r><t>e</t></r></si><si><t>Ann</t></si></sst>"""),
            ("xl/worksheets/sheet1.xml", """
                <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData>
                <row><c t="s"><v>0</v></c><c t="s"><v>1</v></c></row>
                <row><c t="s"><v>2</v></c><c><v>42</v></c></row>
                </sheetData></worksheet>
                """),
            ("xl/worksheets/sheet2.xml", "<worksheet/>"));

        var document = OfficeDocumentReader.Read(path)!;
        Assert.AreEqual("Name\tAge\nAnn\t42", document.Text);
        Assert.AreEqual(2, document.Sheets);
    }

    [TestMethod]
    public void Pptx_ReadsSlidesInOrder()
    {
        using var temp = new TempDirectory();
        var path = temp.Combine("deck.pptx");
        const string Slide = """<p:sld xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main"><a:p><a:r><a:t>{0}</a:t></a:r></a:p></p:sld>""";
        WriteZip(path, ("ppt/slides/slide10.xml", string.Format(CultureInfo.InvariantCulture, Slide, "Ten")), ("ppt/slides/slide2.xml", string.Format(CultureInfo.InvariantCulture, Slide, "Two")));

        var document = OfficeDocumentReader.Read(path)!;
        Assert.AreEqual(2, document.Slides);
        Assert.IsTrue(document.Text.IndexOf("Two", StringComparison.Ordinal) < document.Text.IndexOf("Ten", StringComparison.Ordinal), document.Text);
    }

    [TestMethod]
    public void Odt_ReadsTextMetaAndThumbnail()
    {
        using var temp = new TempDirectory();
        var path = temp.Combine("letter.odt");
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3 };
        WriteZip(path,
            ("content.xml", """
                <office:document-content xmlns:office="urn:oasis:names:tc:opendocument:xmlns:office:1.0" xmlns:text="urn:oasis:names:tc:opendocument:xmlns:text:1.0"><office:body><office:text>
                <text:h>Dear Ann</text:h><text:p>Two<text:s text:c="2"/>spaces</text:p></office:text></office:body></office:document-content>
                """),
            ("meta.xml", """
                <office:document-meta xmlns:office="urn:oasis:names:tc:opendocument:xmlns:office:1.0" xmlns:meta="urn:oasis:names:tc:opendocument:xmlns:meta:1.0" xmlns:dc="http://purl.org/dc/elements/1.1/"><office:meta>
                <dc:title>Letter</dc:title><meta:initial-creator>Ivan</meta:initial-creator><meta:document-statistic meta:page-count="1" meta:word-count="4"/></office:meta></office:document-meta>
                """));
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            using var stream = archive.CreateEntry("Thumbnails/thumbnail.png").Open();
            stream.Write(png);
        }

        var document = OfficeDocumentReader.Read(path)!;
        Assert.AreEqual("Dear Ann\nTwo  spaces", document.Text);
        Assert.AreEqual("Letter", document.Title);
        Assert.AreEqual("Ivan", document.Author);
        Assert.AreEqual(1, document.Pages);
        Assert.AreEqual(4, document.Words);
        CollectionAssert.AreEqual(png, OfficeDocumentReader.ReadThumbnail(path));
    }

    [TestMethod]
    public void Document_RefusesDtdsAndStopsAtTheLimit()
    {
        using var temp = new TempDirectory();
        var hostile = temp.Combine("bomb.docx");
        WriteZip(hostile, ("word/document.xml", """<!DOCTYPE x [<!ENTITY a "aaaa">]><w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:t>&a;</w:t></w:document>"""));
        Assert.IsNull(OfficeDocumentReader.Read(hostile));

        var large = temp.Combine("long.docx");
        var paragraphs = string.Concat(Enumerable.Repeat("<w:p><w:r><w:t>0123456789</w:t></w:r></w:p>", 1000));
        WriteZip(large, ("word/document.xml", $"""<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body>{paragraphs}</w:body></w:document>"""));
        var document = OfficeDocumentReader.Read(large, maxCharacters: 100)!;
        Assert.IsTrue(document.IsTruncated);
        Assert.IsTrue(document.Text.Length <= 100);

        File.WriteAllText(temp.Combine("plain.docx"), "not a zip");
        Assert.IsNull(OfficeDocumentReader.Read(temp.Combine("plain.docx")));
    }

    [TestMethod]
    public void Pdf_ReadsVersionPagesAndInformation()
    {
        var pdf = """
            %PDF-1.7
            1 0 obj << /Type /Catalog /Pages 2 0 R /Outlines 9 0 R >> endobj
            2 0 obj << /Type /Pages /Kids [3 0 R 4 0 R 6 0 R] /Count 3 >> endobj
            3 0 obj << /Type /Page /Parent 2 0 R >> endobj
            9 0 obj << /Title (Chapter one) /Count 1 >> endobj
            5 0 obj << /Title (Hello \(World\) \101) /Author <FEFF0041006E006E> /Producer (Writer) >> endobj
            trailer << /Root 1 0 R /Info 5 0 R >>
            %%EOF
            """;
        var summary = PdfInfoReader.Read(new MemoryStream(Encoding.Latin1.GetBytes(pdf)))!;
        Assert.AreEqual("1.7", summary.Version);
        Assert.AreEqual(3, summary.PageCount);
        Assert.AreEqual("Hello (World) A", summary.Title);
        Assert.AreEqual("Ann", summary.Author);
        Assert.AreEqual("Writer", summary.Producer);
        Assert.IsFalse(summary.IsEncrypted);
        Assert.IsNull(PdfInfoReader.Read(new MemoryStream("hello"u8.ToArray())));
    }

    internal static void WriteZip(string path, params (string Name, string Content)[] entries)
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            using var writer = new StreamWriter(archive.CreateEntry(name).Open(), new UTF8Encoding(false));
            writer.Write(content);
        }
    }
}

[TestClass]
public sealed class SignatureReaderTests
{
    [TestMethod]
    public void Authenticode_ReadsSignerDigestAndTimeFromAPeFile()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Contoso Software, O=Contoso", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var signingTime = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);
        var pkcs7 = SignedData(certificate, signingTime);

        using var temp = new TempDirectory();
        var path = temp.Combine("app.exe");
        File.WriteAllBytes(path, PeWithCertificate(pkcs7));

        Assert.IsTrue(AuthenticodeReader.IsPortableExecutable(path));
        var signature = AuthenticodeReader.ReadEmbedded(path)!;
        Assert.AreEqual("Contoso Software", signature.Signer.DisplayName);
        Assert.AreEqual("Contoso Software", signature.Signer.IssuerDisplayName);
        Assert.AreEqual(certificate.Thumbprint, signature.Signer.Thumbprint);
        Assert.AreEqual("SHA-256", signature.DigestAlgorithm);
        Assert.AreEqual(signingTime.UtcDateTime, signature.SigningTime);
        Assert.AreEqual(1, signature.Chain.Count);

        var unsigned = temp.Combine("plain.exe");
        File.WriteAllBytes(unsigned, PeWithCertificate(null));
        Assert.IsTrue(AuthenticodeReader.IsPortableExecutable(unsigned));
        Assert.IsNull(AuthenticodeReader.ReadEmbedded(unsigned));
        Assert.IsNull(AuthenticodeReader.Decode([1, 2, 3]));
        Assert.IsFalse(AuthenticodeReader.IsPortableExecutable(temp.CreateFile("text.exe", "MZ but nothing else")));
    }

    [TestMethod]
    public async Task SignatureProbe_FindsSignedProgramsByContentWhateverTheirName()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Contoso Software", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var signed = PeWithCertificate(SignedData(certificate, new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero)));

        using var temp = new TempDirectory();
        var renamed = temp.Combine("app.ico");
        File.WriteAllBytes(renamed, signed);
        var unsigned = temp.Combine("plain.exe");
        File.WriteAllBytes(unsigned, PeWithCertificate(null));
        var text = temp.CreateFile("notes.txt", "MZ but not a program");

        Assert.IsTrue(AuthenticodeReader.HasEmbeddedSignature(renamed));
        Assert.IsFalse(AuthenticodeReader.HasEmbeddedSignature(unsigned));
        Assert.IsFalse(AuthenticodeReader.HasEmbeddedSignature(text));
        Assert.IsFalse(AuthenticodeReader.HasEmbeddedSignature(temp.Combine("missing.exe")));

        // The tab follows the content, as Explorer's does: an unsigned program has none, a renamed signed one has it.
        var verifier = new Navigator.Platform.ItemProperties.DecodingSignatureVerifier();
        Assert.IsTrue(await verifier.HasSignatureAsync(renamed));
        Assert.IsFalse(await verifier.HasSignatureAsync(unsigned));
        Assert.IsFalse(await verifier.HasSignatureAsync(text));
        Assert.AreEqual("Contoso Software", (await verifier.VerifyAsync(renamed)).Signature?.Signer.DisplayName);
    }

    private static byte[] SignedData(X509Certificate2 certificate, DateTimeOffset signingTime)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            writer.WriteObjectIdentifier("1.2.840.113549.1.7.2");
            using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0)))
            using (writer.PushSequence())
            {
                writer.WriteInteger(1);
                using (writer.PushSetOf())
                using (writer.PushSequence())
                    writer.WriteObjectIdentifier("2.16.840.1.101.3.4.2.1");
                using (writer.PushSequence())
                    writer.WriteObjectIdentifier("1.3.6.1.4.1.311.2.1.4");
                using (writer.PushSetOf(new Asn1Tag(TagClass.ContextSpecific, 0)))
                    writer.WriteEncodedValue(certificate.RawData);
                using (writer.PushSetOf())
                using (writer.PushSequence())
                {
                    writer.WriteInteger(1);
                    using (writer.PushSequence())
                    {
                        writer.WriteEncodedValue(certificate.IssuerName.RawData);
                        writer.WriteInteger(certificate.SerialNumberBytes.Span);
                    }

                    using (writer.PushSequence())
                        writer.WriteObjectIdentifier("2.16.840.1.101.3.4.2.1");
                    using (writer.PushSetOf(new Asn1Tag(TagClass.ContextSpecific, 0)))
                    using (writer.PushSequence())
                    {
                        writer.WriteObjectIdentifier("1.2.840.113549.1.9.5");
                        using (writer.PushSetOf())
                            writer.WriteUtcTime(signingTime);
                    }

                    using (writer.PushSequence())
                        writer.WriteObjectIdentifier("1.2.840.113549.1.1.1");
                    writer.WriteOctetString(new byte[256]);
                }
            }
        }

        return writer.Encode();
    }

    /// <summary>A PE32+ header whose certificate table points at a WIN_CERTIFICATE appended to the file.</summary>
    private static byte[] PeWithCertificate(byte[]? pkcs7)
    {
        var image = new byte[0x200];
        image[0] = (byte)'M';
        image[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(0x3C), 0x80);
        "PE\0\0"u8.CopyTo(image.AsSpan(0x80));
        var optional = 0x80 + 24;
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(optional), 0x20B);
        if (pkcs7 is null)
            return image;

        var certificate = new byte[8 + pkcs7.Length];
        BinaryPrimitives.WriteInt32LittleEndian(certificate, certificate.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(certificate.AsSpan(4), 0x0200);
        BinaryPrimitives.WriteUInt16LittleEndian(certificate.AsSpan(6), 2);
        pkcs7.CopyTo(certificate, 8);
        var directory = optional + 112 + (4 * 8);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(directory), (uint)image.Length);
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(directory + 4), certificate.Length);
        return MediaInfoTests.Concat(image, certificate);
    }
}

[TestClass]
public sealed class CustomizationTests
{
    [TestMethod]
    public void CompatibilityLayers_RoundTripAndKeepUnknownLayers()
    {
        var (settings, other) = CompatibilityLayers.Parse("~ WIN7RTM RUNASADMIN GDIDPISCALING DPIUNAWARE ELEVATECREATEPROCESS");
        Assert.AreEqual(CompatibilityMode.Windows7, settings.Mode);
        Assert.IsTrue(settings.RunAsAdministrator);
        Assert.AreEqual(DpiScalingOverride.SystemEnhanced, settings.DpiOverride);
        CollectionAssert.AreEqual(new[] { "ELEVATECREATEPROCESS" }, other.ToArray());

        var changed = settings with { RunAsAdministrator = false, ReducedColor = ReducedColorMode.Colors16Bit, DisableFullscreenOptimizations = true };
        Assert.AreEqual("~ WIN7RTM 16BITCOLOR DISABLEDXMAXIMIZEDWINDOWEDMODE GDIDPISCALING DPIUNAWARE ELEVATECREATEPROCESS", CompatibilityLayers.Format(changed, other));
        Assert.IsNull(CompatibilityLayers.Format(CompatibilitySettings.Default, []));
        Assert.AreEqual(DpiScalingOverride.System, CompatibilityLayers.Parse("DPIUNAWARE").Settings.DpiOverride);
        Assert.IsTrue(CompatibilityLayers.Parse(null).Settings.IsDefault);
    }

    [TestMethod]
    public void IniText_EditsOneKeyAndKeepsTheRest()
    {
        const string DesktopIni = "[.ShellClassInfo]\r\nLocalizedResourceName=@shell32.dll,-21770\r\nIconFile=old.ico\r\n\r\n[ViewState]\r\nMode=4\r\n";
        var text = IniText.SetValue(DesktopIni, ".ShellClassInfo", "IconResource", @"C:\Icons\a.ico,0");
        text = IniText.SetValue(text, ".ShellClassInfo", "IconFile", null);
        Assert.AreEqual(@"C:\Icons\a.ico,0", IniText.GetValue(text, ".shellclassinfo", "iconresource"));
        Assert.IsNull(IniText.GetValue(text, ".ShellClassInfo", "IconFile"));
        Assert.AreEqual("4", IniText.GetValue(text, "ViewState", "Mode"));
        Assert.IsTrue(text.Contains("LocalizedResourceName=@shell32.dll,-21770\r\nIconResource=", StringComparison.Ordinal), text);

        var created = IniText.SetValue(string.Empty, "Desktop Entry", "Icon", "/icons/folder.png");
        Assert.AreEqual("[Desktop Entry]\r\nIcon=/icons/folder.png\r\n", created);
        var removed = IniText.SetValue(created, "Desktop Entry", "Icon", null);
        Assert.IsTrue(IniText.HasNoKeys(removed));
        Assert.IsTrue(IniText.IsSectionEmpty(removed, "Desktop Entry"));
        Assert.IsFalse(IniText.HasNoKeys(DesktopIni));
    }

    [TestMethod]
    public void Settings_QuickLookDefaultsAndIsSanitized()
    {
        var settings = new AppSettings();
        Assert.AreEqual(QuickLookProvider.Automatic, settings.FilesAndFolders.QuickLook);
        Assert.IsTrue(settings.FilesAndFolders.ShowMediaThumbnails);
        settings.FilesAndFolders.QuickLook = (QuickLookProvider)99;
        SettingsStore.Sanitize(settings);
        Assert.AreEqual(QuickLookProvider.Automatic, settings.FilesAndFolders.QuickLook);
    }

    [TestMethod]
    public void FreedesktopThumbnail_ReadsTheModificationTimeTextChunk()
    {
        var text = MediaInfoTests.Concat(Encoding.Latin1.GetBytes("Thumb::MTime"), [0], "1700000000"u8.ToArray());
        var chunk = new byte[12 + text.Length];
        BinaryPrimitives.WriteUInt32BigEndian(chunk, (uint)text.Length);
        "tEXt"u8.CopyTo(chunk.AsSpan(4));
        text.CopyTo(chunk, 8);
        var png = MediaInfoTests.Concat([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], chunk, new byte[12]);
        Assert.AreEqual("1700000000", FreedesktopThumbnailer.PngTextValue(png, "Thumb::MTime"));
        Assert.IsNull(FreedesktopThumbnailer.PngTextValue(png, "Thumb::URI"));
    }
}

[TestClass]
public sealed class MarkdownTests
{
    [TestMethod]
    public void Parse_RecognizesBlocks()
    {
        var blocks = MarkdownParser.Parse("""
            # Title
            Intro line one
            continues here.

            Setext
            ------

            - first
              continued
            - [x] done
            2. second

            > quoted
            > text

            ```cs
            var x = 1;
            ```

            | Name | Size |
            |------|-----:|
            | a    | 1    |

            ***
            """);

        var kinds = blocks.Select(b => b.Kind).ToArray();
        CollectionAssert.AreEqual(new[]
        {
            MarkdownBlockKind.Heading, MarkdownBlockKind.Paragraph, MarkdownBlockKind.Heading, MarkdownBlockKind.ListItem, MarkdownBlockKind.ListItem,
            MarkdownBlockKind.ListItem, MarkdownBlockKind.Quote, MarkdownBlockKind.Code, MarkdownBlockKind.Table, MarkdownBlockKind.Rule,
        }, kinds);
        Assert.AreEqual(1, blocks[0].Level);
        Assert.AreEqual("Intro line one continues here.", Plain(blocks[1]));
        Assert.AreEqual(2, blocks[2].Level);
        Assert.AreEqual("first continued", Plain(blocks[3]));
        Assert.AreEqual("☑", blocks[4].Marker);
        Assert.AreEqual("2.", blocks[5].Marker);
        Assert.AreEqual("quoted text", Plain(blocks[6]));
        Assert.AreEqual("var x = 1;", blocks[7].Code);
        Assert.AreEqual("cs", blocks[7].Language);
        Assert.AreEqual(2, blocks[8].Rows!.Count);
        Assert.AreEqual("Size", blocks[8].Rows![0][1][0].Text);
    }

    [TestMethod]
    public void ParseInline_AppliesStylesAndLinks()
    {
        var spans = MarkdownParser.ParseInline("a **bold** *it* `co*de` ~~old~~ [site](https://x.org \"t\") snake_case_name \\*lit\\*");
        Assert.AreEqual(MarkdownStyle.Bold, spans.First(s => s.Text == "bold").Style);
        Assert.AreEqual(MarkdownStyle.Italic, spans.First(s => s.Text == "it").Style);
        Assert.AreEqual(MarkdownStyle.Code, spans.First(s => s.Text == "co*de").Style);
        Assert.AreEqual(MarkdownStyle.Strikethrough, spans.First(s => s.Text == "old").Style);
        var link = spans.First(s => s.Text == "site");
        Assert.AreEqual(MarkdownStyle.Link, link.Style);
        Assert.AreEqual("https://x.org", link.Url);
        var plain = string.Concat(spans.Select(s => s.Text));
        Assert.IsTrue(plain.Contains("snake_case_name", StringComparison.Ordinal), plain);
        Assert.IsTrue(plain.EndsWith("*lit*", StringComparison.Ordinal), plain);
    }

    [TestMethod]
    public void Duration_IsFormattedLikeAPlayer()
    {
        Assert.AreEqual("3:07", PreviewViewModel.FormatDuration(TimeSpan.FromSeconds(187), CultureInfo.InvariantCulture));
        Assert.AreEqual("1:02:03", PreviewViewModel.FormatDuration(new TimeSpan(1, 2, 3), CultureInfo.InvariantCulture));
    }

    private static string Plain(MarkdownBlock block) => string.Concat(block.Spans.Select(s => s.Text));
}

[TestClass]
public sealed class ImageInfoTests
{
    [TestMethod]
    public void ReadsDimensionsAndDepthFromHeaders()
    {
        var png = new byte[33];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(png, 0);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(8), 13);
        "IHDR"u8.CopyTo(png.AsSpan(12));
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16), 640);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(20), 480);
        png[24] = 8;
        png[25] = 6; // RGBA
        Assert.AreEqual(new ImageInfo("PNG", 640, 480, 32), Read(png));

        var gif = MediaInfoTests.Concat("GIF89a"u8.ToArray(), [0x40, 0x01, 0xF0, 0x00, 0xF7, 0, 0]);
        Assert.AreEqual(new ImageInfo("GIF", 320, 240, 8), Read(gif));

        var bmp = new byte[54];
        "BM"u8.CopyTo(bmp);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18), 100);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22), -50); // top-down
        BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(28), 24);
        Assert.AreEqual(new ImageInfo("BMP", 100, 50, 24), Read(bmp));

        // SOI, an APP0 segment to skip, then SOF0: precision 8, 600 × 800, 3 components.
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x04, 0x4A, 0x46, 0xFF, 0xC0, 0x00, 0x11, 0x08, 0x03, 0x20, 0x02, 0x58, 0x03, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        Assert.AreEqual(new ImageInfo("JPEG", 600, 800, 24), Read(jpeg));

        // Icon directory with 16 × 16 and 256 × 256 (stored as 0) pictures: the largest is described.
        var ico = new byte[6 + 32];
        BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(4), 2);
        ico[6] = 16;
        ico[7] = 16;
        BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(6 + 6), 8);
        BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(22 + 6), 32);
        Assert.AreEqual(new ImageInfo("ICO", 256, 256, 32, 2), Read(ico));

        var webpLossless = MediaInfoTests.Concat("RIFF\0\0\0\0WEBPVP8L"u8.ToArray(), new byte[4], [0x2F], LittleEndian((1023u) | (767u << 14) | (1u << 28)), new byte[8]);
        Assert.AreEqual(new ImageInfo("WebP", 1024, 768, 32), Read(webpLossless));

        var webpExtended = MediaInfoTests.Concat("RIFF\0\0\0\0WEBPVP8X"u8.ToArray(), new byte[4], [0, 0, 0, 0, 0x7F, 0x07, 0x00, 0x37, 0x04, 0x00], new byte[4]);
        Assert.AreEqual(new ImageInfo("WebP", 1920, 1080, 24), Read(webpExtended));

        Assert.IsNull(Read("plain text, not a picture"u8.ToArray()));
        Assert.IsNull(Read([0x89, 0x50]));
        Assert.IsTrue(ImageInfoReader.IsSupported(".JPG"));
        Assert.IsFalse(ImageInfoReader.IsSupported(".txt"));
    }

    private static ImageInfo? Read(byte[] data)
    {
        using var stream = new MemoryStream(data);
        return ImageInfoReader.Read(stream);
    }

    private static byte[] LittleEndian(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        return bytes;
    }
}

[TestClass]
public sealed class ShortcutFileTests
{
    [TestMethod]
    public void Lnk_ReadsTargetArgumentsFolderKeyWindowCommentAndIcon()
    {
        var info = ShortcutFileReader.ParseLink(BuildLink(@"C:\Tools\app.exe"))!;
        Assert.IsFalse(info.IsUrl);
        Assert.AreEqual(@"C:\Tools\app.exe", info.Target);
        Assert.AreEqual("--fast", info.Arguments);
        Assert.AreEqual(@"C:\Tools", info.WorkingDirectory);
        Assert.AreEqual("My tool", info.Comment);
        Assert.AreEqual(@"C:\Tools\app.exe,2", info.IconLocation);
        Assert.AreEqual(ShortcutWindow.Maximized, info.Window);
        Assert.AreEqual("Ctrl + Alt + K", ShortcutFileReader.FormatHotKey(info.HotKey));

        Assert.IsNull(ShortcutFileReader.FormatHotKey(0));
        Assert.AreEqual("Shift + F5", ShortcutFileReader.FormatHotKey((1 << 8) | 0x74));
        Assert.IsNull(ShortcutFileReader.ParseLink("not a shortcut"u8));
        Assert.IsNull(ShortcutFileReader.ParseLink(BuildLink(@"C:\x.exe").AsSpan(0, 0x60)));
    }

    [TestMethod]
    public void Url_ReadsAddressAndIcon()
    {
        var info = ShortcutFileReader.ParseUrl("[{000214A0-0000-0000-C000-000000000046}]\r\nProp3=19,11\r\n[InternetShortcut]\r\nIDList=\r\nURL=https://example.com/\r\nIconFile=C:\\icons\\web.ico\r\nIconIndex=1\r\n")!;
        Assert.IsTrue(info.IsUrl);
        Assert.AreEqual("https://example.com/", info.Target);
        Assert.AreEqual(@"C:\icons\web.ico,1", info.IconLocation);
        Assert.IsNull(ShortcutFileReader.ParseUrl("[InternetShortcut]\r\nIconFile=a.ico\r\n"));
        Assert.IsTrue(ShortcutFileReader.IsSupported("site.URL"));
        Assert.IsFalse(ShortcutFileReader.IsSupported("app.exe"));
    }

    [TestMethod]
    public async Task ShortcutTab_ShowsTheRowsExplorerShows()
    {
        using var temp = new TempDirectory();
        var link = temp.Combine("tool.lnk");
        File.WriteAllBytes(link, BuildLink(@"C:\Tools\app.exe"));
        var localizer = new Localizer();
        var tab = new ShortcutTabViewModel(link, localizer, CancellationToken.None);
        Assert.IsFalse(tab.IsUrl);
        Assert.AreEqual(localizer["Properties.Shortcut"], tab.Header);
        await tab.EnsureLoadedAsync();
        var rows = tab.Rows.ToDictionary(r => r.Label, r => r.Value);
        Assert.AreEqual(@"C:\Tools\app.exe", rows[localizer["ShortcutTab.Target"]]);
        Assert.AreEqual(@"C:\Tools", rows[localizer["ShortcutTab.StartIn"]]);
        Assert.AreEqual("Ctrl + Alt + K", rows[localizer["ShortcutTab.HotKey"]]);
        Assert.AreEqual(localizer["ShortcutTab.Run.Maximized"], rows[localizer["ShortcutTab.Run"]]);
        Assert.IsTrue(tab.HasRows);

        var url = temp.CreateFile("site.url", "[InternetShortcut]\r\nURL=https://example.com/\r\n");
        var web = new ShortcutTabViewModel(url, localizer, CancellationToken.None);
        Assert.AreEqual(localizer["Properties.WebDocument"], web.Header);
        await web.EnsureLoadedAsync();
        Assert.AreEqual("https://example.com/", web.Rows.Single().Value);

        var broken = new ShortcutTabViewModel(temp.CreateFile("broken.lnk", "garbage"), localizer, CancellationToken.None);
        await broken.EnsureLoadedAsync();
        Assert.IsFalse(broken.HasRows);
        Assert.AreEqual(localizer["ShortcutTab.Unreadable"], broken.Message);
    }

    /// <summary>A Shell Link with LinkInfo (local path) and Unicode string data, as Explorer writes it.</summary>
    internal static byte[] BuildLink(string target)
    {
        var header = new byte[0x4C];
        BinaryPrimitives.WriteInt32LittleEndian(header, 0x4C);
        new byte[] { 0x01, 0x14, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46 }.CopyTo(header, 4);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x14), 0x2 | 0x4 | 0x10 | 0x20 | 0x40 | 0x80);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0x38), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0x3C), 3);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(0x40), (ushort)(((2 | 4) << 8) | 'K'));

        var volume = new byte[0x14];
        BinaryPrimitives.WriteInt32LittleEndian(volume, 0x14);
        var path = MediaInfoTests.Concat(Encoding.Latin1.GetBytes(target), [0]);
        var info = new byte[0x1C];
        var size = 0x1C + volume.Length + path.Length + 1;
        BinaryPrimitives.WriteInt32LittleEndian(info, size);
        BinaryPrimitives.WriteInt32LittleEndian(info.AsSpan(4), 0x1C);
        BinaryPrimitives.WriteInt32LittleEndian(info.AsSpan(8), 1);
        BinaryPrimitives.WriteInt32LittleEndian(info.AsSpan(12), 0x1C);
        BinaryPrimitives.WriteInt32LittleEndian(info.AsSpan(16), 0x1C + volume.Length);
        BinaryPrimitives.WriteInt32LittleEndian(info.AsSpan(24), size - 1);
        var linkInfo = MediaInfoTests.Concat(info, volume, path, [0]);

        return MediaInfoTests.Concat(header, linkInfo, Text("My tool"), Text(@"C:\Tools"), Text("--fast"), Text(@"C:\Tools\app.exe"), new byte[4]);
    }

    private static byte[] Text(string value)
    {
        var bytes = new byte[2 + (value.Length * 2)];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)value.Length);
        Encoding.Unicode.GetBytes(value).CopyTo(bytes, 2);
        return bytes;
    }
}

[TestClass]
public sealed class PreviousVersionTests
{
    [TestMethod]
    public void ShadowCopyDevicesAndPathsAreRecognised()
    {
        Assert.IsTrue(PreviousVersionPaths.IsShadowCopyDevice("HarddiskVolumeShadowCopy12"));
        Assert.IsFalse(PreviousVersionPaths.IsShadowCopyDevice("HarddiskVolumeShadowCopy"));
        Assert.IsFalse(PreviousVersionPaths.IsShadowCopyDevice("HarddiskVolume3"));
        Assert.IsFalse(PreviousVersionPaths.IsShadowCopyDevice("HarddiskVolumeShadowCopy1x"));

        const string Snapshot = @"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy3\";
        Assert.AreEqual(@"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy3\Users\a\report.docx", PreviousVersionPaths.MapIntoSnapshot(Snapshot, @"C:\", @"C:\Users\a\report.docx"));
        Assert.AreEqual(@"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy3\docs", PreviousVersionPaths.MapIntoSnapshot(Snapshot, @"C:\Mount\Data\", @"c:\mount\data\docs"));
        Assert.AreEqual(@"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy3\", PreviousVersionPaths.MapIntoSnapshot(Snapshot, @"C:\", @"C:\"));
        Assert.IsNull(PreviousVersionPaths.MapIntoSnapshot(Snapshot, @"D:\", @"C:\Users\a.txt"));
        Assert.IsNull(PreviousVersionPaths.MapIntoSnapshot(Snapshot, @"C:\Mount\Data\", @"C:\Mount\Database\a.txt"));
    }

    [TestMethod]
    public void Versions_AreNewestFirstDistinctAndDifferFromTheCurrentItem()
    {
        var current = new DateTime(2026, 11, 30, 10, 0, 0, DateTimeKind.Utc);
        var older = new DateTime(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc);
        var newer = new DateTime(2026, 11, 20, 9, 0, 0, DateTimeKind.Utc);
        var versions = PreviousVersionPaths.Distinct(
            [new("s1", older, false), new("s2", newer, false), new("s3", newer, false), new("s4", current, false)],
            current);
        CollectionAssert.AreEqual(new[] { "s2", "s1" }, versions.Select(v => v.Path).ToArray());
    }

    [TestMethod]
    public void RestoredCopy_IsNamedAfterTheVersionAndNeverOverwrites()
    {
        var modified = new DateTime(2026, 11, 30, 11, 17, 0);
        var taken = new HashSet<string>();
        var first = PreviousVersionPaths.RestoredCopyPath(Path.Combine("docs", "report.docx"), modified, isDirectory: false, taken.Contains);
        Assert.AreEqual(Path.Combine("docs", "report (2026-11-30 11-17).docx"), first);
        taken.Add(first);
        Assert.AreEqual(Path.Combine("docs", "report (2026-11-30 11-17) (2).docx"), PreviousVersionPaths.RestoredCopyPath(Path.Combine("docs", "report.docx"), modified, false, taken.Contains));
        Assert.AreEqual(Path.Combine("docs", "my.folder (2026-11-30 11-17)"), PreviousVersionPaths.RestoredCopyPath(Path.Combine("docs", "my.folder"), modified, isDirectory: true, _ => false));
    }

    [TestMethod]
    public async Task Tab_ListsVersionsAndRestoresAFileAsACopy()
    {
        using var temp = new TempDirectory();
        var file = temp.CreateFile("report.txt", "current");
        var snapshot = temp.CreateFile("snapshot/report.txt", "old");
        var modified = new DateTime(2026, 11, 2, 8, 30, 0, DateTimeKind.Utc);
        var provider = new FakePreviousVersions(true, [new PreviousVersion(snapshot, modified, false)]);
        var localizer = new Localizer();
        var tab = new PreviousVersionsTabViewModel(file, isFolder: false, provider, localizer, CancellationToken.None);
        Assert.IsFalse(tab.IsEmpty);

        await tab.EnsureLoadedAsync();
        Assert.IsTrue(tab.HasVersions);
        Assert.IsTrue(tab.CanRestoreCopy);
        var row = tab.Versions.Single();
        Assert.AreEqual("report.txt", row.Name);

        await tab.RestoreCopyCommand.ExecuteAsync(row);
        var restored = PreviousVersionPaths.RestoredCopyPath(file, modified.ToLocalTime(), false, _ => false);
        Assert.AreEqual("old", File.ReadAllText(restored));
        Assert.AreEqual("current", File.ReadAllText(file));
        Assert.IsTrue(tab.Message!.Contains(Path.GetFileName(restored), StringComparison.Ordinal), tab.Message);

        var empty = new PreviousVersionsTabViewModel(temp.Path, isFolder: true, new FakePreviousVersions(true, []), localizer, CancellationToken.None);
        await empty.EnsureLoadedAsync();
        Assert.IsTrue(empty.IsEmpty);
        Assert.IsFalse(empty.CanRestoreCopy);
    }
}

[TestClass]
public sealed class PropertiesTabsTests
{
    [TestMethod]
    public async Task File_ShowsSecurityDetailsAndVersionsWhereTheyApply()
    {
        using var temp = new TempDirectory();
        var file = temp.CreateFile("notes.txt", "hello");
        using var model = Create(file, signed: false, permissions: true, versions: true);
        Assert.IsTrue(model.HasDetails);
        Assert.IsFalse(model.HasShortcut);
        Assert.IsFalse(model.HasFolderIcon);

        await model.LoadAsync();
        Assert.IsTrue(model.HasSecurity);
        Assert.IsTrue(model.HasPreviousVersions);
        Assert.IsFalse(model.HasSignatures, "Explorer shows Digital signatures only for signed files");
    }

    [TestMethod]
    public async Task SignedFile_ShowsDigitalSignatures_FatVolume_HidesSecurity()
    {
        using var temp = new TempDirectory();
        var file = temp.CreateFile("app.ico", "data");
        using var model = Create(file, signed: true, permissions: false, versions: false);
        await model.LoadAsync();
        Assert.IsTrue(model.HasSignatures);
        Assert.IsFalse(model.HasSecurity);
        Assert.IsFalse(model.HasPreviousVersions);
    }

    [TestMethod]
    public async Task Folder_HasNoDetailsOrSignatures()
    {
        using var temp = new TempDirectory();
        using var model = Create(temp.Path, signed: true, permissions: true, versions: true);
        Assert.IsFalse(model.HasDetails);
        Assert.IsFalse(model.HasShortcut);
        await model.LoadAsync();
        Assert.IsFalse(model.HasSignatures);
        Assert.IsTrue(model.HasSecurity);
        Assert.IsTrue(model.HasPreviousVersions);
        Assert.IsNotNull(model.PreviousVersions);
    }

    [TestMethod]
    public async Task Shortcuts_HaveAShortcutTab_SeveralItems_OnlyGeneral()
    {
        using var temp = new TempDirectory();
        var link = temp.Combine("tool.lnk");
        File.WriteAllBytes(link, ShortcutFileTests.BuildLink(@"C:\Tools\app.exe"));
        using var model = Create(link, signed: false, permissions: true, versions: false);
        Assert.IsTrue(model.HasShortcut);
        Assert.AreEqual(new Localizer()["Properties.Shortcut"], model.ShortcutHeader);

        using var several = Create(temp.CreateFile("a.txt"), signed: true, permissions: true, versions: true, temp.CreateFile("b.txt"));
        await several.LoadAsync();
        Assert.IsFalse(several.HasSecurity || several.HasSignatures || several.HasPreviousVersions || several.HasDetails || several.HasShortcut);
    }

    [TestMethod]
    public async Task DefaultServices_ShowGeneralOnly()
    {
        using var temp = new TempDirectory();
        using var model = new PropertiesViewModel([temp.CreateFile("a.txt")], new Localizer(), new NoOwnership());
        await model.LoadAsync();
        Assert.IsFalse(model.HasSecurity || model.HasSignatures || model.HasPreviousVersions);
        Assert.IsTrue(model.HasDetails);
    }

    [TestMethod]
    public async Task DetailsTab_DescribesPicturesAndTheFile()
    {
        using var temp = new TempDirectory();
        var png = new byte[33];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(png, 0);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(8), 13);
        "IHDR"u8.CopyTo(png.AsSpan(12));
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16), 64);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(20), 32);
        png[24] = 8;
        png[25] = 2; // RGB
        var path = temp.Combine("photo.png");
        File.WriteAllBytes(path, png);

        var localizer = new Localizer();
        var tab = new DetailsTabViewModel(path, localizer, CancellationToken.None);
        await tab.EnsureLoadedAsync();
        Assert.AreEqual(2, tab.Sections.Count);
        var image = tab.Sections[0];
        Assert.AreEqual(localizer["Details.Section.Image"], image.Title);
        var rows = image.Rows.ToDictionary(r => r.Label, r => r.Value);
        Assert.AreEqual("64 × 32", rows[localizer["Details.Dimensions"]]);
        Assert.AreEqual("24", rows[localizer["Media.BitDepth"]]);
        Assert.AreEqual("PNG", rows[localizer["Media.Format"]]);
        var file = tab.Sections[1];
        Assert.AreEqual(localizer["Details.Section.File"], file.Title);
        Assert.AreEqual("photo.png", file.Rows[0].Value);

        // Anything else: the file section only, even when the content is not what the name says.
        var fake = temp.CreateFile("broken.jpg", "not a jpeg");
        var other = new DetailsTabViewModel(fake, localizer, CancellationToken.None);
        await other.EnsureLoadedAsync();
        Assert.AreEqual(localizer["Details.Section.File"], other.Sections.Single().Title);
    }

    private static PropertiesViewModel Create(string path, bool signed, bool permissions, bool versions, params string[] more)
    {
        var services = new PropertiesServices(
            new Localizer(),
            new NoOwnership(),
            new FakeSecurity(permissions),
            new FakeSignatures(signed),
            new Navigator.Platform.ItemProperties.UnsupportedAppCompatibilityStore(),
            new Navigator.Platform.ItemProperties.UnsupportedFolderIconService(),
            new FakePreviousVersions(versions, []));
        return new PropertiesViewModel([path, .. more], services, static (_, _) => Task.FromResult<string?>(null));
    }

    private sealed class NoOwnership : IFileOwnershipProvider
    {
        public (string? Owner, string? Group) GetOwnership(string path) => (null, null);
    }

    private sealed class FakeSecurity(bool supported) : ISecurityInfoProvider
    {
        public bool IsSupported(string path) => supported;

        public Task<SecurityInfo> GetAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(new SecurityInfo(null, null, [], null, []));

        public bool HasAdvancedEditor => false;

        public bool OpenAdvancedEditor(string path) => false;
    }

    private sealed class FakeSignatures(bool signed) : ISignatureVerifier
    {
        public Task<bool> HasSignatureAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(signed);

        public Task<SignatureVerification> VerifyAsync(string path, CancellationToken cancellationToken = default)
            => Task.FromResult(new SignatureVerification(SignatureStatus.NotSigned, SignatureSource.Embedded, null));
    }
}

internal sealed class FakePreviousVersions(bool supported, IReadOnlyList<PreviousVersion> versions) : IPreviousVersionsProvider
{
    public bool IsSupported(string path) => supported;

    public Task<IReadOnlyList<PreviousVersion>> GetAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(versions);

    public bool HasSystemPage => false;

    public bool OpenSystemPage(string path) => false;
}
