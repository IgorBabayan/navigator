using System.Diagnostics;
using Navigator.Core.Documents;
using Navigator.Core.Fonts;
using Navigator.Core.Formatting;
using Navigator.Core.Imaging;
using Navigator.Core.Media;
using Navigator.Core.Signatures;
using Navigator.Presentation.Localization;

namespace Navigator.Presentation.Details;

/// <summary>A titled group of rows of the Details tab ("Image", "Media", "Program", "File").</summary>
public sealed record DetailSection(string Title, IReadOnlyList<PropertyRow> Rows);

/// <summary>
/// What a file says about itself, for the Properties window's Details tab and the preview pane: picture size and
/// depth, media tags and streams, document information, font names, program version resources and the file system's
/// own data. Each reader touches headers only, and only the reader for the file's type runs.
/// </summary>
internal static class FileDetails
{
    /// <summary>Program version resources (Explorer's Details tab of a program); other types are tried first.</summary>
    private static readonly HashSet<string> ProgramExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".sys", ".ocx", ".cpl", ".scr", ".drv", ".efi", ".mui", ".winmd", ".node", ".com",
    };

    public static IReadOnlyList<DetailSection> Read(string path, Localizer localizer, CancellationToken cancellationToken)
    {
        var sections = new List<DetailSection>();
        var extension = Path.GetExtension(path).ToLowerInvariant();
        try
        {
            AddContentSections(sections, path, extension, localizer, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            // The file section below is still shown.
        }

        cancellationToken.ThrowIfCancellationRequested();
        sections.Add(new DetailSection(localizer["Details.Section.File"], FileRows(path, extension, localizer)));
        return sections;
    }

    private static void AddContentSections(List<DetailSection> sections, string path, string extension, Localizer localizer, CancellationToken cancellationToken)
    {
        if (ImageInfoReader.IsSupported(extension))
        {
            if (ImageInfoReader.Read(path) is { } image)
                sections.Add(new DetailSection(localizer["Details.Section.Image"], ImageRows(image, localizer)));
            return;
        }

        if (MediaInfoReader.IsSupported(extension))
        {
            if (MediaInfoReader.Read(path) is { } media)
                sections.Add(new DetailSection(localizer["Details.Section.Media"], MediaRows(media, localizer)));
            return;
        }

        if (extension == ".pdf")
        {
            if (PdfInfoReader.Read(path) is { } pdf)
                AddIfAny(sections, localizer["Details.Section.Description"], PdfRows(pdf, localizer));
            return;
        }

        if (OfficeDocumentReader.IsSupported(extension))
        {
            // Only the properties are needed: no text is extracted.
            if (OfficeDocumentReader.Read(path, 0, cancellationToken) is { } document)
                AddIfAny(sections, localizer["Details.Section.Description"], DocumentRows(document, localizer));
            return;
        }

        if (FontFileInfo.IsInstallable(path))
        {
            if (FontFileInfo.Read(path) is { } font)
                sections.Add(new DetailSection(localizer["Details.Section.Font"], FontRows(font, localizer)));
            return;
        }

        if (ProgramExtensions.Contains(extension) || AuthenticodeReader.IsPortableExecutable(path))
            AddIfAny(sections, localizer["Details.Section.Program"], ProgramRows(path, localizer));
    }

    internal static List<PropertyRow> ImageRows(ImageInfo image, Localizer localizer)
    {
        var culture = localizer.Culture;
        var rows = new List<PropertyRow>
        {
            new(localizer["Details.Dimensions"], string.Create(culture, $"{image.Width} × {image.Height}")),
            new(localizer["Details.Width"], localizer.Format("Details.PixelsValue", image.Width.ToString("N0", culture))),
            new(localizer["Details.Height"], localizer.Format("Details.PixelsValue", image.Height.ToString("N0", culture))),
        };
        if (image.BitDepth is { } bits)
            rows.Add(new PropertyRow(localizer["Media.BitDepth"], bits.ToString(culture)));
        if (image.Images > 1)
            rows.Add(new PropertyRow(localizer["Details.Images"], image.Images.ToString("N0", culture)));
        rows.Add(new PropertyRow(localizer["Media.Format"], image.Format));
        return rows;
    }

    internal static List<PropertyRow> PdfRows(PdfSummary pdf, Localizer localizer)
    {
        var rows = new List<PropertyRow>();
        Add(rows, localizer["Property.Title"], pdf.Title);
        Add(rows, localizer["Property.Author"], pdf.Author);
        if (pdf.PageCount is { } pages)
            rows.Add(new PropertyRow(localizer["Property.Pages"], pages.ToString("N0", localizer.Culture)));
        Add(rows, localizer["Property.PdfVersion"], pdf.Version);
        Add(rows, localizer["Property.Producer"], pdf.Producer);
        if (pdf.IsEncrypted)
            rows.Add(new PropertyRow(localizer["Property.Protection"], localizer["Property.Encrypted"]));
        return rows;
    }

    internal static List<PropertyRow> MediaRows(MediaInfo media, Localizer localizer)
    {
        var culture = localizer.Culture;
        var rows = new List<PropertyRow>();
        Add(rows, localizer["Media.Title"], media.Title);
        Add(rows, localizer["Media.Artist"], media.Artist);
        Add(rows, localizer["Media.Album"], media.Album);
        Add(rows, localizer["Media.Year"], media.Year);
        Add(rows, localizer["Media.Track"], media.Track);
        Add(rows, localizer["Media.Genre"], media.Genre);
        if (media.Duration is { } duration)
            rows.Add(new PropertyRow(localizer["Media.Duration"], PreviewViewModel.FormatDuration(duration, culture)));
        if (media.Width is { } width && media.Height is { } height)
            rows.Add(new PropertyRow(localizer["Media.Resolution"], string.Create(culture, $"{width} × {height}")));
        Add(rows, localizer["Media.VideoCodec"], media.VideoCodec);
        Add(rows, localizer["Media.AudioCodec"], media.AudioCodec);
        if (media.SampleRate is { } rate)
            rows.Add(new PropertyRow(localizer["Media.SampleRate"], (rate / 1000.0).ToString("0.#", culture) + " kHz"));
        if (media.Channels is { } channels)
            rows.Add(new PropertyRow(localizer["Media.Channels"], channels switch { 1 => localizer["Media.Mono"], 2 => localizer["Media.Stereo"], _ => localizer.Format("Media.ChannelsValue", channels) }));
        if (media.BitsPerSample is { } bits)
            rows.Add(new PropertyRow(localizer["Media.BitDepth"], localizer.Format("Media.BitsValue", bits)));
        if (media.Bitrate is { } bitrate)
            rows.Add(new PropertyRow(localizer["Media.Bitrate"], localizer.Format("Media.BitrateValue", bitrate)));
        Add(rows, localizer["Media.Format"], media.Format);
        return rows;
    }

    internal static List<PropertyRow> DocumentRows(DocumentSummary document, Localizer localizer)
    {
        var culture = localizer.Culture;
        var rows = new List<PropertyRow>();
        Add(rows, localizer["Property.Title"], document.Title);
        Add(rows, localizer["Property.Author"], document.Author);
        Add(rows, localizer["Property.LastModifiedBy"], document.LastModifiedBy);
        if (document.Pages is { } pages)
            rows.Add(new PropertyRow(localizer["Property.Pages"], pages.ToString("N0", culture)));
        if (document.Words is { } words)
            rows.Add(new PropertyRow(localizer["Property.Words"], words.ToString("N0", culture)));
        if (document.Slides is { } slides)
            rows.Add(new PropertyRow(localizer["Property.Slides"], slides.ToString("N0", culture)));
        if (document.Sheets is { } sheets)
            rows.Add(new PropertyRow(localizer["Property.Sheets"], sheets.ToString("N0", culture)));
        return rows;
    }

    private static List<PropertyRow> FontRows(FontFileInfo font, Localizer localizer)
    {
        var rows = new List<PropertyRow>();
        Add(rows, localizer["Details.FontName"], font.FullName);
        if (font.FaceCount > 1)
            rows.Add(new PropertyRow(localizer["Details.Faces"], font.FaceCount.ToString("N0", localizer.Culture)));
        rows.Add(new PropertyRow(localizer["Details.Outlines"], font.IsOpenTypeCff ? "PostScript (CFF)" : "TrueType"));
        return rows;
    }

    /// <summary>The version resource (Windows reads it from any program; elsewhere .NET reads managed assemblies).</summary>
    private static List<PropertyRow> ProgramRows(string path, Localizer localizer)
    {
        var rows = new List<PropertyRow>();
        FileVersionInfo version;
        try
        {
            version = FileVersionInfo.GetVersionInfo(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or BadImageFormatException)
        {
            return rows;
        }

        Add(rows, localizer["Details.FileDescription"], version.FileDescription);
        Add(rows, localizer["Details.FileVersion"], version.FileVersion);
        Add(rows, localizer["Details.ProductName"], version.ProductName);
        Add(rows, localizer["Details.ProductVersion"], version.ProductVersion);
        Add(rows, localizer["Details.Copyright"], version.LegalCopyright);
        Add(rows, localizer["Details.Company"], version.CompanyName);
        Add(rows, localizer["Details.OriginalFilename"], version.OriginalFilename);
        Add(rows, localizer["Details.Language"], version.Language);
        return rows;
    }

    private static List<PropertyRow> FileRows(string path, string extension, Localizer localizer)
    {
        var culture = localizer.Culture;
        var info = new FileInfo(path);
        var rows = new List<PropertyRow>
        {
            new(localizer["Property.Name"], info.Name),
            new(localizer["Property.Type"], extension.Length <= 1 ? localizer["Item.FileType"] : localizer.Format("Item.ExtensionFileType", extension[1..].ToUpperInvariant())),
            new(localizer["Details.Folder"], info.DirectoryName ?? string.Empty),
        };
        try
        {
            rows.Add(new PropertyRow(localizer["Property.Size"], ByteSize.Format(info.Length, culture)));
            rows.Add(new PropertyRow(localizer["Property.Created"], info.CreationTime.ToString("g", culture)));
            rows.Add(new PropertyRow(localizer["Property.Modified"], info.LastWriteTime.ToString("g", culture)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Removed while the tab was opening: name and folder only.
        }

        return rows;
    }

    private static void AddIfAny(List<DetailSection> sections, string title, List<PropertyRow> rows)
    {
        if (rows.Count > 0)
            sections.Add(new DetailSection(title, rows));
    }

    private static void Add(List<PropertyRow> rows, string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            rows.Add(new PropertyRow(label, value.Trim()));
    }
}
