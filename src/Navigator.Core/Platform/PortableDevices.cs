namespace Navigator.Core.Platform;

/// <summary>
/// Phones, cameras and players that the Linux desktop (gvfs) mounts under <c>$XDG_RUNTIME_DIR/gvfs</c> as
/// "mtp:host=SAMSUNG_Galaxy_S23_R5CW…" or "gphoto2:host=Canon_Inc._EOS_R6…". Parsing only; no I/O.
/// </summary>
public static class PortableDevices
{
    private static readonly string[] Prefixes = ["mtp:", "gphoto2:"];

    /// <summary>
    /// Whether a gvfs mount folder is a portable device, and its readable name ("SAMSUNG Galaxy S23"; empty when the
    /// folder carries only a bus address, so the caller names it by kind).
    /// </summary>
    public static bool TryParseGvfsName(string? folderName, out string label)
    {
        label = string.Empty;
        if (string.IsNullOrEmpty(folderName) || !Prefixes.Any(p => folderName.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            return false;

        var host = Value(folderName, "host=") ?? folderName[(folderName.IndexOf(':', StringComparison.Ordinal) + 1)..];
        host = Uri.UnescapeDataString(host);

        // Hosts are "[usb:002,007]" for older gvfs versions: nothing readable, so the kind names the device.
        if (host.StartsWith('[') || host.Length == 0)
            return true;

        // "Vendor_Model_SERIAL": underscores are spaces; the serial (a long run of letters and digits) is dropped.
        var words = host.Split('_', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (words.Count > 1 && LooksLikeSerial(words[^1]))
            words.RemoveAt(words.Count - 1);
        label = string.Join(' ', words);
        return true;
    }

    public static bool IsCamera(string path)
        => Path.GetFileName(path.TrimEnd('/', '\\')).StartsWith("gphoto2:", StringComparison.OrdinalIgnoreCase);

    /// <summary>Icon by device kind: PTP cameras and MTP phones/players.</summary>
    public static string IconKey(string path) => IsCamera(path) ? "DeviceCamera" : "DevicePhone";

    /// <summary>The gvfs mount folder of the current user, or null when the session has none.</summary>
    public static string? GvfsRoot(string? runtimeDirectory)
        => string.IsNullOrEmpty(runtimeDirectory) ? null : Path.Combine(runtimeDirectory, "gvfs");

    private static string? Value(string name, string key)
    {
        var start = name.IndexOf(key, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
            return null;
        start += key.Length;
        var end = name.IndexOf(',', start);
        return end < 0 ? name[start..] : name[start..end];
    }

    private static bool LooksLikeSerial(string word)
    {
        if (word.Length < 8)
            return false;
        var digits = 0;
        foreach (var c in word)
        {
            if (!char.IsAsciiLetterOrDigit(c))
                return false;
            if (char.IsAsciiDigit(c))
                digits++;
        }

        return digits >= 2;
    }
}
