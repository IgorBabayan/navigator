using System.Buffers.Binary;
using System.Text;
using Navigator.Core.Customization;

namespace Navigator.Core.IO;

/// <summary>How a shortcut opens its target's window (SW_* values of the .lnk header).</summary>
public enum ShortcutWindow
{
    Normal,
    Minimized,
    Maximized,
}

/// <summary>What a Windows shortcut (.lnk) or Internet shortcut (.url) points at.</summary>
/// <param name="HotKey">Low byte: virtual key; high byte: HOTKEYF_SHIFT (1), _CONTROL (2), _ALT (4). Zero: none.</param>
public sealed record ShortcutInfo(
    bool IsUrl,
    string? Target,
    string? Arguments = null,
    string? WorkingDirectory = null,
    string? Comment = null,
    string? IconLocation = null,
    ushort HotKey = 0,
    ShortcutWindow Window = ShortcutWindow.Normal);

/// <summary>
/// Reads shortcut files on every OS (the Properties window's Shortcut tab): Shell Link binary files ([MS-SHLLINK]:
/// header, LinkInfo, string data and the environment-variables block) and Internet shortcuts (INI text). Only the
/// header, the LinkInfo structure and the string data are read; the item ID list is skipped.
/// </summary>
public static class ShortcutFileReader
{
    private const int HeaderSize = 0x4C;
    private const int MaxLinkBytes = 1024 * 1024;
    private const int MaxUrlBytes = 64 * 1024;
    private const uint HasLinkTargetIdList = 0x1;
    private const uint HasLinkInfo = 0x2;
    private const uint HasName = 0x4;
    private const uint HasRelativePath = 0x8;
    private const uint HasWorkingDir = 0x10;
    private const uint HasArguments = 0x20;
    private const uint HasIconLocation = 0x40;
    private const uint IsUnicode = 0x80;
    private const uint EnvironmentBlockSignature = 0xA0000001;

    private static ReadOnlySpan<byte> LinkClsid => [0x01, 0x14, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46];

    /// <summary>Shortcut types this reader understands (decided from the name only).</summary>
    public static bool IsSupported(string path)
        => Path.GetExtension(path).ToLowerInvariant() is ".lnk" or ".url";

    /// <summary>Null when the file is not a shortcut. I/O errors propagate.</summary>
    public static ShortcutInfo? Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var isUrl = Path.GetExtension(path).Equals(".url", StringComparison.OrdinalIgnoreCase);
        var limit = isUrl ? MaxUrlBytes : MaxLinkBytes;
        var buffer = new byte[(int)Math.Min(limit, stream.Length)];
        var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        return isUrl ? ParseUrl(Encoding.UTF8.GetString(buffer, 0, read)) : ParseLink(buffer.AsSpan(0, read));
    }

    /// <summary>[InternetShortcut] URL, IconFile and IconIndex.</summary>
    public static ShortcutInfo? ParseUrl(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var url = IniText.GetValue(text, "InternetShortcut", "URL");
        if (string.IsNullOrWhiteSpace(url))
            return null;
        var icon = IniText.GetValue(text, "InternetShortcut", "IconFile");
        var index = IniText.GetValue(text, "InternetShortcut", "IconIndex");
        var hotKey = ushort.TryParse(IniText.GetValue(text, "InternetShortcut", "HotKey"), out var key) ? key : (ushort)0;
        return new ShortcutInfo(
            true,
            url.Trim(),
            IconLocation: string.IsNullOrWhiteSpace(icon) ? null : string.IsNullOrWhiteSpace(index) ? icon : $"{icon},{index}",
            HotKey: hotKey);
    }

    public static ShortcutInfo? ParseLink(ReadOnlySpan<byte> data)
    {
        if (data.Length < HeaderSize || BinaryPrimitives.ReadUInt32LittleEndian(data) != HeaderSize || !data[4..20].SequenceEqual(LinkClsid))
            return null;

        var flags = BinaryPrimitives.ReadUInt32LittleEndian(data[0x14..]);
        var iconIndex = BinaryPrimitives.ReadInt32LittleEndian(data[0x38..]);
        var window = BinaryPrimitives.ReadUInt32LittleEndian(data[0x3C..]) switch
        {
            3 => ShortcutWindow.Maximized,
            2 or 6 or 7 => ShortcutWindow.Minimized,
            _ => ShortcutWindow.Normal,
        };
        var hotKey = BinaryPrimitives.ReadUInt16LittleEndian(data[0x40..]);

        var position = HeaderSize;
        if ((flags & HasLinkTargetIdList) != 0)
        {
            if (!Fits(data, position, 2))
                return null;
            position += 2 + BinaryPrimitives.ReadUInt16LittleEndian(data[position..]);
        }

        string? target = null;
        if ((flags & HasLinkInfo) != 0)
        {
            if (!Fits(data, position, 4))
                return null;
            var size = BinaryPrimitives.ReadInt32LittleEndian(data[position..]);
            if (size < 0x1C || !Fits(data, position, size))
                return null;
            target = LinkInfoTarget(data.Slice(position, size));
            position += size;
        }

        var unicode = (flags & IsUnicode) != 0;
        string? name = null, relative = null, workingDirectory = null, arguments = null, icon = null;
        if ((flags & HasName) != 0 && !ReadString(data, ref position, unicode, out name))
            return null;
        if ((flags & HasRelativePath) != 0 && !ReadString(data, ref position, unicode, out relative))
            return null;
        if ((flags & HasWorkingDir) != 0 && !ReadString(data, ref position, unicode, out workingDirectory))
            return null;
        if ((flags & HasArguments) != 0 && !ReadString(data, ref position, unicode, out arguments))
            return null;
        if ((flags & HasIconLocation) != 0 && !ReadString(data, ref position, unicode, out icon))
            return null;

        // Explorer shows the unexpanded target ("%windir%\…") when the shortcut carries one.
        var environmentTarget = EnvironmentTarget(data, position);
        target = environmentTarget ?? target ?? relative;

        return new ShortcutInfo(
            false,
            Empty(target),
            Empty(arguments),
            Empty(workingDirectory),
            Empty(name),
            Empty(icon) is { } location ? $"{location},{iconIndex}" : null,
            hotKey,
            window);
    }

    /// <summary>"Ctrl + Alt + K"; null when the shortcut has no key.</summary>
    public static string? FormatHotKey(ushort hotKey)
    {
        var key = hotKey & 0xFF;
        if (key == 0)
            return null;
        var modifiers = hotKey >> 8;
        var text = new StringBuilder();
        if ((modifiers & 2) != 0)
            text.Append("Ctrl + ");
        if ((modifiers & 1) != 0)
            text.Append("Shift + ");
        if ((modifiers & 4) != 0)
            text.Append("Alt + ");
        text.Append(key switch
        {
            >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A => ((char)key).ToString(),
            >= 0x60 and <= 0x69 => "Num " + (key - 0x60),
            >= 0x70 and <= 0x87 => "F" + (key - 0x6F),
            0x21 => "Page Up",
            0x22 => "Page Down",
            0x23 => "End",
            0x24 => "Home",
            0x2D => "Insert",
            0x2E => "Delete",
            _ => "0x" + key.ToString("X2", System.Globalization.CultureInfo.InvariantCulture),
        });
        return text.ToString();
    }

    /// <summary>LocalBasePath + CommonPathSuffix, or NetName\CommonPathSuffix for network targets.</summary>
    private static string? LinkInfoTarget(ReadOnlySpan<byte> info)
    {
        var headerSize = BinaryPrimitives.ReadInt32LittleEndian(info[4..]);
        var infoFlags = BinaryPrimitives.ReadUInt32LittleEndian(info[8..]);
        var localOffset = BinaryPrimitives.ReadInt32LittleEndian(info[16..]);
        var networkOffset = BinaryPrimitives.ReadInt32LittleEndian(info[20..]);
        var suffixOffset = BinaryPrimitives.ReadInt32LittleEndian(info[24..]);
        var hasUnicode = headerSize >= 0x24 && info.Length >= 0x24;

        var suffix = hasUnicode && BinaryPrimitives.ReadInt32LittleEndian(info[32..]) is var unicodeSuffix and > 0
            ? UnicodeZ(info, unicodeSuffix)
            : AnsiZ(info, suffixOffset);

        if ((infoFlags & 1) != 0)
        {
            var local = hasUnicode && BinaryPrimitives.ReadInt32LittleEndian(info[28..]) is var unicodeLocal and > 0
                ? UnicodeZ(info, unicodeLocal)
                : AnsiZ(info, localOffset);
            if (!string.IsNullOrEmpty(local))
                return local + suffix;
        }

        if ((infoFlags & 2) != 0 && networkOffset > 0 && networkOffset + 0x14 <= info.Length)
        {
            var network = info[networkOffset..];
            var netNameOffset = BinaryPrimitives.ReadInt32LittleEndian(network[8..]);
            var netName = netNameOffset > 0x14 && network.Length >= 0x18 && BinaryPrimitives.ReadInt32LittleEndian(network[20..]) is var unicodeName and > 0
                ? UnicodeZ(network, unicodeName)
                : AnsiZ(network, netNameOffset);
            if (!string.IsNullOrEmpty(netName))
                return string.IsNullOrEmpty(suffix) ? netName : netName.TrimEnd('\\') + "\\" + suffix;
        }

        return null;
    }

    private static string? EnvironmentTarget(ReadOnlySpan<byte> data, int position)
    {
        // ExtraData: blocks of (size, signature, payload) until a size below 4.
        for (var guard = 0; guard < 64 && Fits(data, position, 8); guard++)
        {
            var size = BinaryPrimitives.ReadInt32LittleEndian(data[position..]);
            if (size < 8 || !Fits(data, position, size))
                return null;
            if (BinaryPrimitives.ReadUInt32LittleEndian(data[(position + 4)..]) == EnvironmentBlockSignature && size >= 8 + 260 + 520)
            {
                var unicode = UnicodeZ(data.Slice(position + 8 + 260, 520), 0);
                return Empty(unicode) ?? Empty(AnsiZ(data.Slice(position + 8, 260), 0));
            }

            position += size;
        }

        return null;
    }

    private static bool ReadString(ReadOnlySpan<byte> data, ref int position, bool unicode, out string? value)
    {
        value = null;
        if (!Fits(data, position, 2))
            return false;
        int count = BinaryPrimitives.ReadUInt16LittleEndian(data[position..]);
        var bytes = unicode ? count * 2 : count;
        position += 2;
        if (!Fits(data, position, bytes))
            return false;
        var span = data.Slice(position, bytes);
        value = unicode ? Encoding.Unicode.GetString(span) : Encoding.Latin1.GetString(span);
        position += bytes;
        return true;
    }

    private static string? AnsiZ(ReadOnlySpan<byte> data, int offset)
    {
        if (offset <= 0 || offset >= data.Length)
            return null;
        var span = data[offset..];
        var end = span.IndexOf((byte)0);
        return Encoding.Latin1.GetString(end < 0 ? span : span[..end]);
    }

    private static string? UnicodeZ(ReadOnlySpan<byte> data, int offset)
    {
        if (offset < 0 || offset >= data.Length)
            return null;
        var span = data[offset..];
        var length = 0;
        while (length + 1 < span.Length && (span[length] | span[length + 1]) != 0)
            length += 2;
        return Encoding.Unicode.GetString(span[..length]);
    }

    private static bool Fits(ReadOnlySpan<byte> data, int position, int length)
        => position >= 0 && length >= 0 && (long)position + length <= data.Length;

    private static string? Empty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
