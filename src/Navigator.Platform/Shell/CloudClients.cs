using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Navigator.Platform.Shell;

/// <summary>
/// Names the sync client (OneDrive, Dropbox…) whose folder an item lies in. Windows keeps every registered sync folder
/// under SyncRootManager, in a key named "{client}!{user SID}!{account}".
/// </summary>
internal static class CloudClients
{
    private const string SyncRootManager = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\SyncRootManager";

    /// <summary>The client of the deepest sync folder around <paramref name="path"/>, or null. A few registry reads: not for the UI thread.</summary>
    [SupportedOSPlatform("windows")]
    public static string? FindFor(string path)
    {
        try
        {
            return Match(path, ReadSyncFolders());
        }
        catch (Exception refusal) when (refusal is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    internal static string? Match(string path, IEnumerable<(string Folder, string Client)> syncFolders)
    {
        string? client = null;
        var deepest = 0;
        foreach (var (folder, name) in syncFolders)
        {
            var root = folder.TrimEnd('\\', '/');
            if (root.Length > deepest && path.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                && (path.Length == root.Length || path[root.Length] is '\\' or '/'))
                (client, deepest) = (name, root.Length);
        }

        return client;
    }

    /// <summary>"OneDrive!S-1-5-21-…!Personal" → "OneDrive"; names written without spaces are spelled as their makers do.</summary>
    internal static string NameOf(string syncRootId)
    {
        var end = syncRootId.IndexOf('!', StringComparison.Ordinal);
        var id = end < 0 ? syncRootId : syncRootId[..end];
        foreach (var (prefix, name) in KnownClients)
        {
            if (id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return name;
        }

        return id;
    }

    private static readonly (string Prefix, string Name)[] KnownClients =
    [
        ("OneDrive", "OneDrive"), ("Dropbox", "Dropbox"), ("iCloud", "iCloud Drive"), ("GoogleDrive", "Google Drive"),
        ("DriveFS", "Google Drive"), ("Nextcloud", "Nextcloud"),
    ];

    [SupportedOSPlatform("windows")]
    private static List<(string Folder, string Client)> ReadSyncFolders()
    {
        var folders = new List<(string, string)>();
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        using var manager = Registry.LocalMachine.OpenSubKey(SyncRootManager);
        if (manager is not null && identity.User?.Value is { } user)
        {
            foreach (var id in manager.GetSubKeyNames())
            {
                using var users = manager.OpenSubKey(id + @"\UserSyncRoots");
                if (users?.GetValue(user) is string { Length: > 0 } folder)
                    folders.Add((folder, NameOf(id)));
            }
        }

        foreach (var variable in (string[])["OneDriveConsumer", "OneDriveCommercial", "OneDrive"])
        {
            if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } folder)
                folders.Add((folder, "OneDrive"));
        }

        return folders;
    }
}
