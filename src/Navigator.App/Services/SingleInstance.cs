using Navigator.Core.Platform;

namespace Navigator.App.Services;

/// <summary>
/// One Navigator per user (see <see cref="InstanceGate"/>): a later launch (shortcut, executable, "Open with",
/// <c>--activate</c>) hands its folder arguments to the running instance, which comes to the front, and exits before
/// Avalonia is touched. The running instance listens from the moment it claims the lock, so a launch during its startup
/// is answered as soon as its first window exists.
/// </summary>
internal static class SingleInstance
{
    private static readonly TimeSpan WaitForRunningInstance = TimeSpan.FromSeconds(10);

    /// <summary>The gate of this process once it is the instance; null before <see cref="Claim"/> or when it is not.</summary>
    public static InstanceGate? Current { get; private set; }

    /// <summary>True when this process should start the app; false when a running instance was shown instead.</summary>
    public static bool Claim(string[] args)
    {
        AppDirectories directories;
        try
        {
            directories = AppDirectories.Resolve();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return true;
        }

        var gate = new InstanceGate(directories);
        var claim = gate.Claim(FolderArguments(args), WaitForRunningInstance, AllowForeground);
        if (claim != InstanceClaim.Start)
        {
            gate.Dispose();
            return false;
        }

        Current = gate;
        return true;
    }

    /// <summary>Lets the next launch become the instance (called when the app has shut down).</summary>
    public static void Release()
    {
        Current?.Dispose();
        Current = null;
    }

    // Launched by the user, this process may take the foreground right now: let the running instance use that.
    private static void AllowForeground()
    {
        if (OperatingSystem.IsWindows())
            Navigator.Platform.Hotkeys.WindowsForeground.AllowForAnyProcess();
    }

    /// <summary>Folders on the command line, resolved here: the running instance has a different working directory.</summary>
    private static List<string> FolderArguments(string[] args)
    {
        var folders = new List<string>();
        foreach (var argument in args)
        {
            if (argument.Length == 0 || argument[0] == '-')
                continue;
            try
            {
                var full = Path.GetFullPath(argument);
                if (Directory.Exists(full))
                    folders.Add(full);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Not a usable path.
            }
        }

        return folders;
    }
}
