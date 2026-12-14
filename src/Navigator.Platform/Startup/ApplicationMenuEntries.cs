using System.Text;
using Navigator.Core.Platform;
using Navigator.Core.Settings;

namespace Navigator.Platform.Startup;

/// <summary>
/// Linux: Navigator's desktop entry in <c>$XDG_DATA_HOME/applications</c> and its icon in the user's hicolor theme, read
/// by every freedesktop menu (GNOME, KDE, Xfce, Cinnamon, MATE…), docks and "Open with" lists. The desktop id is the one
/// packages and the AppImage use, so a user entry simply takes their place. The entry carries
/// <see cref="Marker"/>: only an entry with it counts as installed and is ever removed, so a hidden entry written by the
/// Default file manager plugin is not mistaken for it.
/// </summary>
internal sealed class XdgApplicationMenuEntry : IApplicationMenuEntryService
{
    internal const string DesktopId = "io.github.igorbabayan.Navigator.desktop";
    internal const string IconName = "io.github.igorbabayan.Navigator";
    internal const string Marker = "X-Navigator-ApplicationMenu=true";
    private const string FolderMimeType = "inode/directory";

    private readonly string _dataHome;
    private readonly string _configHome;
    private readonly Func<Stream> _openIcon;

    /// <param name="dataHome">$XDG_DATA_HOME (normally ~/.local/share).</param>
    /// <param name="configHome">$XDG_CONFIG_HOME (normally ~/.config), where mimeapps.list lives.</param>
    /// <param name="openIcon">Opens Navigator's 256 px PNG icon; called only when the entry is written.</param>
    internal XdgApplicationMenuEntry(string dataHome, string configHome, Func<Stream> openIcon)
    {
        _dataHome = dataHome;
        _configHome = configHome;
        _openIcon = openIcon;
    }

    public static XdgApplicationMenuEntry ForCurrentUser(Func<Stream> openIcon)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new XdgApplicationMenuEntry(
            XdgDirectory("XDG_DATA_HOME", Path.Combine(home, ".local", "share")),
            XdgDirectory("XDG_CONFIG_HOME", Path.Combine(home, ".config")),
            openIcon);
    }

    internal string EntryPath => Path.Combine(_dataHome, "applications", DesktopId);

    internal string IconPath => Path.Combine(_dataHome, "icons", "hicolor", "256x256", "apps", IconName + ".png");

    public bool IsSupported => true;

    public bool IsInstalled => ReadEntry() is { } text && IsMenuEntry(text);

    public void Install(AppLaunchCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        WriteIcon();
        WriteIfChanged(EntryPath, Build(command, hidden: false));
    }

    public bool Refresh(AppLaunchCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (ReadEntry() is not { } current || !IsMenuEntry(current))
            return false;
        var wanted = Build(command, hidden: false);
        if (string.Equals(current, wanted, StringComparison.Ordinal))
            return false;
        AtomicFile.WriteAllText(EntryPath, wanted, keepBackup: false);
        return true;
    }

    public void Remove()
    {
        if (ReadEntry() is not { } current || !IsMenuEntry(current))
            return;

        // Still the folder handler (Default file manager plugin): keep a hidden entry, or opening folders would break.
        if (IsFolderHandler())
        {
            AtomicFile.WriteAllText(EntryPath, HideFromMenus(current), keepBackup: false);
            return;
        }

        File.Delete(EntryPath);
        if (File.Exists(IconPath))
            File.Delete(IconPath);
    }

    /// <summary>The desktop entry text: the same keys the packaged entry has, pointed at <paramref name="command"/>.</summary>
    internal static string Build(AppLaunchCommand command, bool hidden)
    {
        var exec = string.Join(' ', new[] { command.Executable }.Concat(command.Prefix).Select(ShortcutText.DesktopEntryQuote));
        var builder = new StringBuilder(640)
            .Append("[Desktop Entry]\n")
            .Append("Type=Application\n")
            .Append("Name=Navigator\n")
            .Append("GenericName=File Manager\n")
            .Append("GenericName[uk]=Файловий менеджер\n")
            .Append("Comment=Fast, modern file manager\n")
            .Append("Comment[uk]=Швидкий сучасний файловий менеджер\n")
            .Append("Exec=").Append(exec).Append(" %U\n")
            .Append("TryExec=").Append(EscapeString(command.Executable)).Append('\n')
            .Append("Icon=").Append(IconName).Append('\n')
            .Append("Terminal=false\n")
            .Append("StartupNotify=true\n")
            .Append("StartupWMClass=navigator\n")
            .Append("Categories=System;FileTools;FileManager;Utility;\n")
            .Append("MimeType=").Append(FolderMimeType).Append(";\n")
            .Append("Keywords=files;folders;explorer;browser;\n");
        builder.Append(hidden ? "NoDisplay=true\n" : Marker + "\n");
        return builder.ToString();
    }

    internal static bool IsMenuEntry(string text) => text.Contains(Marker, StringComparison.Ordinal);

    private static string HideFromMenus(string text) => text.Replace(Marker + "\n", "NoDisplay=true\n", StringComparison.Ordinal);

    /// <summary>Desktop Entry "string" escaping (\\, \n, \t, \r).</summary>
    private static string EscapeString(string value)
    {
        if (value.AsSpan().IndexOfAny("\\\n\t\r") < 0)
            return value;
        return value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\t", "\\t", StringComparison.Ordinal).Replace("\r", "\\r", StringComparison.Ordinal);
    }

    private string? ReadEntry()
    {
        try
        {
            return File.Exists(EntryPath) ? File.ReadAllText(EntryPath) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private bool IsFolderHandler()
    {
        var list = Path.Combine(_configHome, "mimeapps.list");
        try
        {
            if (!File.Exists(list))
                return false;
            foreach (var line in File.ReadLines(list))
            {
                if (line.StartsWith(FolderMimeType + "=", StringComparison.Ordinal) && line.Contains(DesktopId, StringComparison.Ordinal))
                    return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unknown: treated as not the handler.
        }

        return false;
    }

    private void WriteIcon()
    {
        byte[] png;
        using (var source = _openIcon())
        using (var buffer = new MemoryStream())
        {
            source.CopyTo(buffer);
            png = buffer.ToArray();
        }

        if (File.Exists(IconPath) && new FileInfo(IconPath).Length == png.Length && File.ReadAllBytes(IconPath).AsSpan().SequenceEqual(png))
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(IconPath)!);
        AtomicFile.WriteAllBytes(IconPath, png, keepBackup: false);
    }

    private static void WriteIfChanged(string path, string content)
    {
        try
        {
            if (File.Exists(path) && string.Equals(File.ReadAllText(path), content, StringComparison.Ordinal))
                return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Rewritten below; a real failure surfaces there.
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        AtomicFile.WriteAllText(path, content, keepBackup: false);
    }

    private static string XdgDirectory(string variable, string fallback)
        => Environment.GetEnvironmentVariable(variable) is { Length: > 0 } value && Path.IsPathRooted(value) ? value : fallback;
}
