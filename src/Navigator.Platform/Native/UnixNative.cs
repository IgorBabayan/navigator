using System.Runtime.InteropServices;

namespace Navigator.Platform.Native;

/// <summary>Minimal libc imports. Only functions with stable, struct-free signatures are used.</summary>
internal static partial class UnixNative
{
    private const string LinuxLibc = "libc.so.6";
    private const string MacLibc = "/usr/lib/libSystem.dylib";

    [LibraryImport(LinuxLibc, EntryPoint = "getuid")]
    private static partial uint GetUidLinux();

    [LibraryImport(MacLibc, EntryPoint = "getuid")]
    private static partial uint GetUidMac();

    [LibraryImport(LinuxLibc, EntryPoint = "kill")]
    private static partial int KillLinux(int processId, int signal);

    /// <summary>SIGTERM: asks the process to exit (Linux).</summary>
    public static bool Terminate(int processId)
    {
        const int SigTerm = 15;
        return processId > 1 && KillLinux(processId, SigTerm) == 0;
    }

    public static uint GetUserId()
    {
        if (OperatingSystem.IsLinux())
            return GetUidLinux();
        if (OperatingSystem.IsMacOS())
            return GetUidMac();
        throw new PlatformNotSupportedException();
    }
}
