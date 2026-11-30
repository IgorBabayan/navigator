using System.Buffers.Binary;

namespace Navigator.Core.Imaging;

/// <summary>Size and colour depth of a picture, read from its header.</summary>
/// <param name="Format">"PNG", "JPEG", "GIF", "BMP", "ICO", "CUR" or "WebP".</param>
/// <param name="BitDepth">Bits per pixel; null when the header does not say.</param>
/// <param name="Images">Pictures in the file (icon and cursor files hold several sizes).</param>
public sealed record ImageInfo(string Format, int Width, int Height, int? BitDepth, int Images = 1);

/// <summary>
/// Reads the dimensions of common picture formats from their first bytes, without decoding (the Properties window's
/// Details tab). The format is recognised from the content, not the name. JPEG files are walked marker by marker up to
/// the frame header, every other format is answered from at most the first 64 bytes (icons: their directory).
/// </summary>
public static class ImageInfoReader
{
    private const int MaxJpegMarkers = 512;
    private const int MaxIconEntries = 256;

    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>Extensions worth a look (decided from the name only).</summary>
    public static bool IsSupported(string extension) => extension.ToLowerInvariant() is
        ".png" or ".apng" or ".jpg" or ".jpeg" or ".jpe" or ".jfif" or ".gif" or ".bmp" or ".dib" or ".ico" or ".cur" or ".webp";

    /// <summary>Null when the file is not a recognised picture. I/O errors propagate.</summary>
    public static ImageInfo? Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess);
        return Read(stream);
    }

    public static ImageInfo? Read(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        Span<byte> head = stackalloc byte[32];
        stream.Position = 0;
        var length = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        head = head[..length];
        try
        {
            if (head.StartsWith(PngSignature))
                return Png(head);
            if (head.Length >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF)
                return Jpeg(stream);
            if (head.StartsWith("GIF87a"u8) || head.StartsWith("GIF89a"u8))
                return Gif(head);
            if (head.StartsWith("BM"u8))
                return Bmp(stream);
            if (head.Length >= 16 && head.StartsWith("RIFF"u8) && head[8..12].SequenceEqual("WEBP"u8))
                return WebP(stream);
            if (head.Length >= 6 && head[0] == 0 && head[1] == 0 && (head[2] == 1 || head[2] == 2) && head[3] == 0)
                return Icon(stream, head[2] == 2);
        }
        catch (EndOfStreamException)
        {
        }

        return null;
    }

    private static ImageInfo? Png(ReadOnlySpan<byte> head)
    {
        // Signature, then the IHDR chunk: length, "IHDR", width, height, bit depth, colour type.
        if (head.Length < 26 || !head[12..16].SequenceEqual("IHDR"u8))
            return null;
        var width = BinaryPrimitives.ReadInt32BigEndian(head[16..]);
        var height = BinaryPrimitives.ReadInt32BigEndian(head[20..]);
        int? channels = head[25] switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => null };
        return Valid(width, height) ? new ImageInfo("PNG", width, height, channels * head[24]) : null;
    }

    private static ImageInfo? Gif(ReadOnlySpan<byte> head)
    {
        if (head.Length < 11)
            return null;
        var width = BinaryPrimitives.ReadUInt16LittleEndian(head[6..]);
        var height = BinaryPrimitives.ReadUInt16LittleEndian(head[8..]);
        return Valid(width, height) ? new ImageInfo("GIF", width, height, (head[10] & 0x07) + 1) : null;
    }

    private static ImageInfo? Bmp(Stream stream)
    {
        Span<byte> header = stackalloc byte[16];
        stream.Position = 14;
        stream.ReadExactly(header);
        var size = BinaryPrimitives.ReadInt32LittleEndian(header);
        int width, height, bits;
        if (size == 12)
        {
            // BITMAPCOREHEADER
            width = BinaryPrimitives.ReadUInt16LittleEndian(header[4..]);
            height = BinaryPrimitives.ReadUInt16LittleEndian(header[6..]);
            bits = BinaryPrimitives.ReadUInt16LittleEndian(header[10..]);
        }
        else if (size >= 40)
        {
            width = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
            height = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(header[8..]));
            bits = BinaryPrimitives.ReadUInt16LittleEndian(header[14..]);
        }
        else
        {
            return null;
        }

        return Valid(width, height) ? new ImageInfo("BMP", width, height, bits > 0 ? bits : null) : null;
    }

    private static ImageInfo? Jpeg(Stream stream)
    {
        Span<byte> buffer = stackalloc byte[8];
        stream.Position = 2;
        for (var i = 0; i < MaxJpegMarkers; i++)
        {
            if (stream.ReadByte() != 0xFF)
                return null;
            var marker = stream.ReadByte();
            while (marker == 0xFF)
                marker = stream.ReadByte();
            if (marker < 0)
                return null;
            if (marker is 0x01 or (>= 0xD0 and <= 0xD7))
                continue;
            if (marker is 0xD9 or 0xDA)
                return null; // end of image / start of scan before any frame header

            stream.ReadExactly(buffer[..2]);
            var length = BinaryPrimitives.ReadUInt16BigEndian(buffer);
            if (length < 2)
                return null;

            // SOF0–SOF15, except DHT (C4), JPG (C8) and DAC (CC).
            if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
            {
                stream.ReadExactly(buffer[..6]);
                var precision = buffer[0];
                var height = BinaryPrimitives.ReadUInt16BigEndian(buffer[1..]);
                var width = BinaryPrimitives.ReadUInt16BigEndian(buffer[3..]);
                var components = buffer[5];
                return Valid(width, height) ? new ImageInfo("JPEG", width, height, precision * components) : null;
            }

            stream.Seek(length - 2, SeekOrigin.Current);
        }

        return null;
    }

    private static ImageInfo? WebP(Stream stream)
    {
        Span<byte> chunk = stackalloc byte[18];
        stream.Position = 12;
        stream.ReadExactly(chunk);
        var data = chunk[8..];
        int width, height;
        int? bits = null;
        if (chunk.StartsWith("VP8 "u8))
        {
            // Frame tag (3 bytes), start code 9D 01 2A, then 14-bit width and height.
            if (data[3] != 0x9D || data[4] != 0x01 || data[5] != 0x2A)
                return null;
            width = BinaryPrimitives.ReadUInt16LittleEndian(data[6..]) & 0x3FFF;
            height = BinaryPrimitives.ReadUInt16LittleEndian(data[8..]) & 0x3FFF;
            bits = 24;
        }
        else if (chunk.StartsWith("VP8L"u8))
        {
            if (data[0] != 0x2F)
                return null;
            var value = BinaryPrimitives.ReadUInt32LittleEndian(data[1..]);
            width = (int)(value & 0x3FFF) + 1;
            height = (int)((value >> 14) & 0x3FFF) + 1;
            bits = (value & (1u << 28)) != 0 ? 32 : 24;
        }
        else if (chunk.StartsWith("VP8X"u8))
        {
            width = (data[4] | (data[5] << 8) | (data[6] << 16)) + 1;
            height = (data[7] | (data[8] << 8) | (data[9] << 16)) + 1;
            bits = (data[0] & 0x10) != 0 ? 32 : 24;
        }
        else
        {
            return null;
        }

        return Valid(width, height) ? new ImageInfo("WebP", width, height, bits) : null;
    }

    /// <summary>ICONDIR: the largest picture of the file (the one Explorer describes).</summary>
    private static ImageInfo? Icon(Stream stream, bool isCursor)
    {
        Span<byte> header = stackalloc byte[6];
        stream.Position = 0;
        stream.ReadExactly(header);
        int count = BinaryPrimitives.ReadUInt16LittleEndian(header[4..]);
        if (count is 0 or > MaxIconEntries)
            return null;

        Span<byte> entries = stackalloc byte[count * 16];
        stream.ReadExactly(entries);
        int bestWidth = 0, bestHeight = 0, bestBits = 0;
        for (var i = 0; i < count; i++)
        {
            var entry = entries.Slice(i * 16, 16);
            var width = entry[0] == 0 ? 256 : entry[0];
            var height = entry[1] == 0 ? 256 : entry[1];
            var bits = isCursor ? 0 : BinaryPrimitives.ReadUInt16LittleEndian(entry[6..]);
            if ((long)width * height > (long)bestWidth * bestHeight || ((long)width * height == (long)bestWidth * bestHeight && bits > bestBits))
            {
                bestWidth = width;
                bestHeight = height;
                bestBits = bits;
            }
        }

        return new ImageInfo(isCursor ? "CUR" : "ICO", bestWidth, bestHeight, bestBits > 0 ? bestBits : null, count);
    }

    private static bool Valid(int width, int height) => width > 0 && height > 0;
}
