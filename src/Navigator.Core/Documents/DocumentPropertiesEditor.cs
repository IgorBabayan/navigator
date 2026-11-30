using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Navigator.Core.Documents;

/// <summary>The document properties Explorer's Details tab lets the user edit. Empty strings mean "not set".</summary>
public sealed record EditableDocumentProperties(string Title, string Subject, string Authors, string Tags, string Comments, string Category)
{
    public static readonly EditableDocumentProperties Empty = new(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);
}

/// <summary>
/// Reads and writes the core properties of Office Open XML documents (.docx, .xlsx, .pptx and their macro and template
/// variants): docProps/core.xml in the package. Writing goes to a copy next to the file that then replaces it, so a
/// failure never leaves a half-written document; the other parts of the package are copied unchanged. A package
/// without core properties gets the part, its content type and its relationship, as Office itself writes them.
/// </summary>
public static class DocumentPropertiesEditor
{
    internal const string CorePart = "docProps/core.xml";
    internal const string AppPart = "docProps/app.xml";
    internal static readonly XNamespace Cp = "http://schemas.openxmlformats.org/package/2006/metadata/core-properties";
    internal static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    internal static readonly XNamespace DcTerms = "http://purl.org/dc/terms/";
    internal static readonly XNamespace Xsi = "http://www.w3.org/2001/XMLSchema-instance";
    private static readonly XNamespace ContentTypes = "http://schemas.openxmlformats.org/package/2006/content-types";
    private static readonly XNamespace Relationships = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string CoreContentType = "application/vnd.openxmlformats-package.core-properties+xml";
    private const string CoreRelationship = "http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties";
    private const long MaxPartBytes = 4 * 1024 * 1024;

    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".docx", ".docm", ".dotx", ".dotm", ".xlsx", ".xlsm", ".xltx", ".xltm", ".pptx", ".pptm", ".potx", ".potm",
    };

    /// <summary>Whether the file's properties can be edited (decided from the name only).</summary>
    public static bool CanEdit(string path) => Extensions.Contains(Path.GetExtension(path));

    /// <summary>The editable properties; <see cref="EditableDocumentProperties.Empty"/> when the package has none.</summary>
    public static EditableDocumentProperties Read(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        if (archive.GetEntry(CorePart) is not { } entry)
            return EditableDocumentProperties.Empty;
        var core = LoadXml(entry);
        var root = core.Root;
        string Value(XName name) => root?.Element(name)?.Value.Trim() ?? string.Empty;
        return new EditableDocumentProperties(
            Value(Dc + "title"), Value(Dc + "subject"), Value(Dc + "creator"), Value(Cp + "keywords"), Value(Dc + "description"), Value(Cp + "category"));
    }

    /// <summary>Writes the properties into the document (empty values remove the element).</summary>
    public static void Write(string path, EditableDocumentProperties properties)
    {
        ArgumentNullException.ThrowIfNull(properties);
        Rewrite(path, path, archive =>
        {
            var core = archive.GetEntry(CorePart) is { } entry ? LoadXml(entry) : NewCore(archive);
            var root = core.Root!;
            Set(root, Dc + "title", properties.Title);
            Set(root, Dc + "subject", properties.Subject);
            Set(root, Dc + "creator", properties.Authors);
            Set(root, Cp + "keywords", properties.Tags);
            Set(root, Dc + "description", properties.Comments);
            Set(root, Cp + "category", properties.Category);
            Replace(archive, CorePart, core);
        });
    }

    /// <summary>
    /// Copies the package from <paramref name="source"/> to <paramref name="destination"/> (the same path rewrites it in
    /// place, through a temporary file) letting <paramref name="change"/> edit the copy.
    /// </summary>
    internal static void Rewrite(string source, string destination, Action<ZipArchive> change)
    {
        ArgumentException.ThrowIfNullOrEmpty(source);
        ArgumentException.ThrowIfNullOrEmpty(destination);
        var inPlace = string.Equals(Path.GetFullPath(source), Path.GetFullPath(destination), StringComparison.Ordinal);
        var directory = Path.GetDirectoryName(Path.GetFullPath(destination))!;
        var working = inPlace ? Path.Combine(directory, $".{Path.GetFileName(destination)}.{Guid.NewGuid():N}.navigator-partial") : destination;
        try
        {
            File.Copy(source, working, overwrite: !inPlace);
            using (var archive = ZipFile.Open(working, ZipArchiveMode.Update))
            {
                if (archive.GetEntry("[Content_Types].xml") is null)
                    throw new InvalidDataException("Not an Office Open XML package.");
                change(archive);
            }

            if (inPlace)
                File.Replace(working, destination, destinationBackupFileName: null, ignoreMetadataErrors: true);
        }
        catch when (!inPlace)
        {
            TryDelete(destination); // a failed copy must not stay behind
            throw;
        }
        finally
        {
            if (inPlace)
                TryDelete(working);
        }
    }

    internal static XDocument LoadXml(ZipArchiveEntry entry)
    {
        if (entry.Length > MaxPartBytes)
            throw new InvalidDataException($"'{entry.FullName}' is too large.");
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, CloseInput = true };
        using var reader = XmlReader.Create(entry.Open(), settings);
        return XDocument.Load(reader, LoadOptions.PreserveWhitespace);
    }

    internal static void Replace(ZipArchive archive, string name, XDocument document)
    {
        archive.GetEntry(name)?.Delete();
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        using var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = false });
        document.Save(writer);
    }

    /// <summary>Sets an element's text; an empty value removes it.</summary>
    internal static void Set(XElement root, XName name, string? value)
    {
        var element = root.Element(name);
        var text = value?.Trim() ?? string.Empty;
        if (text.Length == 0)
        {
            element?.Remove();
            return;
        }

        if (element is null)
            root.Add(new XElement(name, text));
        else
            element.Value = text;
    }

    /// <summary>A new core properties part, registered in [Content_Types].xml and the package relationships.</summary>
    private static XDocument NewCore(ZipArchive archive)
    {
        var types = LoadXml(archive.GetEntry("[Content_Types].xml")!);
        if (!types.Root!.Elements(ContentTypes + "Override").Any(o => string.Equals((string?)o.Attribute("PartName"), "/" + CorePart, StringComparison.OrdinalIgnoreCase)))
        {
            types.Root.Add(new XElement(ContentTypes + "Override", new XAttribute("PartName", "/" + CorePart), new XAttribute("ContentType", CoreContentType)));
            Replace(archive, "[Content_Types].xml", types);
        }

        var relationships = archive.GetEntry("_rels/.rels") is { } rels
            ? LoadXml(rels)
            : new XDocument(new XElement(Relationships + "Relationships"));
        var ids = relationships.Root!.Elements(Relationships + "Relationship").Select(r => (string?)r.Attribute("Id")).ToHashSet(StringComparer.Ordinal);
        var id = Enumerable.Range(1, 1000).Select(i => "rIdCore" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)).First(candidate => !ids.Contains(candidate));
        relationships.Root.Add(new XElement(Relationships + "Relationship",
            new XAttribute("Id", id), new XAttribute("Type", CoreRelationship), new XAttribute("Target", CorePart)));
        Replace(archive, "_rels/.rels", relationships);

        return new XDocument(new XDeclaration("1.0", "UTF-8", "yes"),
            new XElement(Cp + "coreProperties",
                new XAttribute(XNamespace.Xmlns + "cp", Cp),
                new XAttribute(XNamespace.Xmlns + "dc", Dc),
                new XAttribute(XNamespace.Xmlns + "dcterms", DcTerms),
                new XAttribute(XNamespace.Xmlns + "xsi", Xsi)));
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
