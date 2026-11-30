using System.Globalization;
using System.Text;
using Navigator.Core.Documents;
using Navigator.Core.Imaging;
using Navigator.Core.Media;

namespace Navigator.Core.IO;

/// <summary>Values read from inside a file for the details columns; each is null when the file has none.</summary>
public sealed record ItemPropertyValues(int? Width, int? Height, TimeSpan? Length, string? Authors)
{
    public static readonly ItemPropertyValues None = new(null, null, null, null);
}

/// <summary>Which in-file values a view needs (only the visible columns are read).</summary>
[Flags]
public enum ItemPropertyKinds
{
    None = 0,
    Dimensions = 1,
    Length = 2,
    Authors = 4,
}

/// <summary>
/// Reads the "Dimensions", "Length" and "Authors" columns from file headers with Navigator's own readers (pictures,
/// audio and video, PDF and office documents). Only formats a reader understands are opened, and only for the kinds
/// asked for, so a column nobody shows costs nothing; every reader stops after the headers.
/// </summary>
public static class ItemPropertyReader
{
    /// <summary>Whether any requested value can exist for this extension (decided from the name only, no I/O).</summary>
    public static bool CanRead(string extension, ItemPropertyKinds wanted)
    {
        if (string.IsNullOrEmpty(extension) || wanted == ItemPropertyKinds.None)
            return false;
        var media = MediaInfoReader.IsSupported(extension);
        if ((wanted & ItemPropertyKinds.Dimensions) != 0 && (ImageInfoReader.IsSupported(extension) || media))
            return true;
        if ((wanted & ItemPropertyKinds.Length) != 0 && media)
            return true;
        return (wanted & ItemPropertyKinds.Authors) != 0
            && (media || OfficeDocumentReader.IsSupported(extension) || string.Equals(extension, ".pdf", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Reads what was asked for; files that cannot be read (locked, damaged, gone) give <see cref="ItemPropertyValues.None"/>.</summary>
    public static ItemPropertyValues Read(string path, ItemPropertyKinds wanted, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var extension = Path.GetExtension(path);
        if (!CanRead(extension, wanted))
            return ItemPropertyValues.None;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ImageInfoReader.IsSupported(extension))
            {
                var image = (wanted & ItemPropertyKinds.Dimensions) != 0 ? ImageInfoReader.Read(path) : null;
                return image is null ? ItemPropertyValues.None : new ItemPropertyValues(image.Width, image.Height, null, null);
            }

            if (MediaInfoReader.IsSupported(extension))
            {
                var media = MediaInfoReader.Read(path);
                if (media is null)
                    return ItemPropertyValues.None;
                var dimensions = (wanted & ItemPropertyKinds.Dimensions) != 0 && media.HasVideo;
                return new ItemPropertyValues(
                    dimensions ? media.Width : null,
                    dimensions ? media.Height : null,
                    (wanted & ItemPropertyKinds.Length) != 0 ? media.Duration : null,
                    (wanted & ItemPropertyKinds.Authors) != 0 ? Blank(media.Artist) : null);
            }

            if ((wanted & ItemPropertyKinds.Authors) == 0)
                return ItemPropertyValues.None;
            if (string.Equals(extension, ".pdf", StringComparison.OrdinalIgnoreCase))
                return new ItemPropertyValues(null, null, null, Blank(PdfInfoReader.Read(path)?.Author));
            // Properties only: no document text is collected.
            return new ItemPropertyValues(null, null, null, Blank(OfficeDocumentReader.Read(path, maxCharacters: 0, cancellationToken)?.Author));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException or ArgumentException)
        {
            return ItemPropertyValues.None;
        }
    }

    /// <summary>"1920 x 1080" (Explorer's form).</summary>
    public static string FormatDimensions(int width, int height)
        => width.ToString(CultureInfo.InvariantCulture) + " x " + height.ToString(CultureInfo.InvariantCulture);

    /// <summary>"00:03:45" (hours always shown, as Explorer's Length column).</summary>
    public static string FormatLength(TimeSpan length)
    {
        var total = Math.Max(0, (long)length.TotalSeconds);
        return string.Create(CultureInfo.InvariantCulture, $"{total / 3600:00}:{total / 60 % 60:00}:{total % 60:00}");
    }

    /// <summary>
    /// Explorer's attribute letters: R (read-only), H (hidden), S (system), D (directory), A (archive), C (compressed),
    /// E (encrypted), L (link / reparse point), O (offline).
    /// </summary>
    public static string FormatAttributes(FileAttributes attributes)
    {
        var text = new StringBuilder(9);
        if ((attributes & FileAttributes.ReadOnly) != 0) text.Append('R');
        if ((attributes & FileAttributes.Hidden) != 0) text.Append('H');
        if ((attributes & FileAttributes.System) != 0) text.Append('S');
        if ((attributes & FileAttributes.Directory) != 0) text.Append('D');
        if ((attributes & FileAttributes.Archive) != 0) text.Append('A');
        if ((attributes & FileAttributes.Compressed) != 0) text.Append('C');
        if ((attributes & FileAttributes.Encrypted) != 0) text.Append('E');
        if ((attributes & FileAttributes.ReparsePoint) != 0) text.Append('L');
        if ((attributes & FileAttributes.Offline) != 0) text.Append('O');
        return text.ToString();
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
