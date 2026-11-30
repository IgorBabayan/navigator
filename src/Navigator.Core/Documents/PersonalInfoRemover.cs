using System.Buffers.Binary;
using System.Xml.Linq;
using Navigator.Core.Imaging;

namespace Navigator.Core.Documents;

/// <summary>Kinds of file whose properties <see cref="PersonalInfoRemover"/> can remove.</summary>
public enum PropertyCarrier
{
    None,
    OfficeDocument,
    Jpeg,
    Png,
}

/// <summary>
/// Explorer's "Remove properties and personal information" for the formats Navigator reads itself:
/// <list type="bullet">
/// <item>Office Open XML documents: every core property (title, subject, authors, tags, comments, category, last saved
/// by, last printed, revision…) except the created and modified dates, plus Company and Manager in the application
/// properties. The document's content is untouched.</item>
/// <item>JPEG: EXIF (camera, GPS position, dates), XMP, IPTC and comments. A rotated photo keeps a minimal EXIF block
/// holding only its orientation, so it still shows the right way up.</item>
/// <item>PNG: text chunks (tEXt, zTXt, iTXt), EXIF (eXIf) and the modification time (tIME).</item>
/// </list>
/// Pixels and everything else are copied byte for byte. The result goes to a new file or, through a temporary file,
/// replaces the original.
/// </summary>
public static class PersonalInfoRemover
{
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly HashSet<string> PngMetadataChunks = new(StringComparer.Ordinal) { "tEXt", "zTXt", "iTXt", "eXIf", "tIME" };
    private static readonly XName[] KeptCoreProperties = [DocumentPropertiesEditor.DcTerms + "created", DocumentPropertiesEditor.DcTerms + "modified"];
    private static readonly XNamespace ExtendedProperties = "http://schemas.openxmlformats.org/officeDocument/2006/extended-properties";

    public static PropertyCarrier Carrier(string path)
    {
        if (DocumentPropertiesEditor.CanEdit(path))
            return PropertyCarrier.OfficeDocument;
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" or ".jpe" or ".jfif" => PropertyCarrier.Jpeg,
            ".png" => PropertyCarrier.Png,
            _ => PropertyCarrier.None,
        };
    }

    public static bool CanRemove(string path) => Carrier(path) != PropertyCarrier.None;

    /// <summary>Writes <paramref name="source"/> without its properties to <paramref name="destination"/> (may be the same path).</summary>
    public static void Remove(string source, string destination)
    {
        switch (Carrier(source))
        {
            case PropertyCarrier.OfficeDocument:
                DocumentPropertiesEditor.Rewrite(source, destination, StripPackage);
                return;
            case PropertyCarrier.Jpeg:
                WriteReplacing(destination, StripJpeg(File.ReadAllBytes(source)));
                return;
            case PropertyCarrier.Png:
                WriteReplacing(destination, StripPng(File.ReadAllBytes(source)));
                return;
            default:
                throw new NotSupportedException($"'{Path.GetFileName(source)}' has no properties Navigator can remove.");
        }
    }

    private static void StripPackage(System.IO.Compression.ZipArchive archive)
    {
        if (archive.GetEntry(DocumentPropertiesEditor.CorePart) is { } core)
        {
            var document = DocumentPropertiesEditor.LoadXml(core);
            foreach (var element in document.Root?.Elements().Where(e => !KeptCoreProperties.Contains(e.Name)).ToList() ?? [])
                element.Remove();
            DocumentPropertiesEditor.Replace(archive, DocumentPropertiesEditor.CorePart, document);
        }

        if (archive.GetEntry(DocumentPropertiesEditor.AppPart) is { } app)
        {
            var document = DocumentPropertiesEditor.LoadXml(app);
            if (document.Root is { } root)
            {
                DocumentPropertiesEditor.Set(root, ExtendedProperties + "Company", null);
                DocumentPropertiesEditor.Set(root, ExtendedProperties + "Manager", null);
                DocumentPropertiesEditor.Replace(archive, DocumentPropertiesEditor.AppPart, document);
            }
        }
    }

    /// <summary>
    /// JPEG without APP1 (EXIF, XMP), APP12, APP13 (IPTC) and comment segments; JFIF, ICC profiles and Adobe color
    /// information stay. The orientation survives in a minimal EXIF block when the photo was rotated.
    /// </summary>
    internal static byte[] StripJpeg(byte[] jpeg)
    {
        if (jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8)
            throw new InvalidDataException("Not a JPEG image.");

        ImageOrientation orientation;
        using (var probe = new MemoryStream(jpeg, writable: false))
            orientation = JpegOrientation.Read(probe);

        using var output = new MemoryStream(jpeg.Length);
        output.Write(jpeg, 0, 2);
        var at = 2;
        while (at < jpeg.Length)
        {
            if (jpeg[at] != 0xFF)
                throw new InvalidDataException("Damaged JPEG header.");
            var start = at;
            while (at < jpeg.Length && jpeg[at] == 0xFF)
                at++; // fill bytes
            if (at >= jpeg.Length)
                break;
            var marker = jpeg[at++];

            // Start of scan or end of image: the image data follows; copied as is.
            if (marker is 0xDA or 0xD9)
            {
                output.Write(jpeg, start, jpeg.Length - start);
                break;
            }

            if (marker is 0x01 or (>= 0xD0 and <= 0xD7))
            {
                output.Write(jpeg, start, at - start);
                continue;
            }

            if (at + 2 > jpeg.Length)
                throw new InvalidDataException("Damaged JPEG header.");
            var length = BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(at));
            var end = at + length;
            if (length < 2 || end > jpeg.Length)
                throw new InvalidDataException("Damaged JPEG header.");
            var metadata = marker is 0xE1 or 0xEC or 0xED or 0xFE;
            if (!metadata)
                output.Write(jpeg, start, end - start);
            at = end;
        }

        var stripped = output.ToArray();
        return orientation == ImageOrientation.Normal ? stripped : JpegOrientation.WithOrientation(stripped, orientation);
    }

    /// <summary>PNG without text, EXIF and time chunks; every other chunk is copied with its CRC.</summary>
    internal static byte[] StripPng(byte[] png)
    {
        if (png.Length < PngSignature.Length || !png.AsSpan(0, PngSignature.Length).SequenceEqual(PngSignature))
            throw new InvalidDataException("Not a PNG image.");

        using var output = new MemoryStream(png.Length);
        output.Write(PngSignature);
        var at = PngSignature.Length;
        while (at + 12 <= png.Length)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(at));
            if (length > int.MaxValue - 12 || at + 12 + (long)length > png.Length)
                throw new InvalidDataException("Damaged PNG chunk.");
            var type = System.Text.Encoding.ASCII.GetString(png, at + 4, 4);
            var size = 12 + (int)length;
            if (!PngMetadataChunks.Contains(type))
                output.Write(png, at, size);
            at += size;
            if (type == "IEND")
                break;
        }

        return output.ToArray();
    }

    private static void WriteReplacing(string destination, byte[] content)
    {
        if (!File.Exists(destination))
        {
            File.WriteAllBytes(destination, content);
            return;
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(destination))!;
        var temporary = Path.Combine(directory, $".{Path.GetFileName(destination)}.{Guid.NewGuid():N}.navigator-partial");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            File.Replace(temporary, destination, destinationBackupFileName: null, ignoreMetadataErrors: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }
}
