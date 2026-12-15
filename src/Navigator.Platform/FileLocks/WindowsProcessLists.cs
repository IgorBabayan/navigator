using System.Runtime.InteropServices;
using Navigator.Core.Platform;

namespace Navigator.Platform.FileLocks;

/// <summary>Reads what Windows answers and decides what may be closed (no calls into the system, so it is tested anywhere).</summary>
internal static class WindowsProcessLists
{
    /// <summary>RM_PROCESS_INFO: the process id comes first, then start time, names and state (not needed here).</summary>
    internal const int ProcessInfoSize = 668;

    internal static LockingProcessKind KindOf(string processName, int sessionId) => processName.ToLowerInvariant() switch
    {
        // Explorer is the desktop and the taskbar: closing its main window would ask to shut Windows down.
        "explorer" or "system" or "idle" or "registry" or "smss" or "csrss" or "wininit" or "winlogon" or "services" or "lsass"
            or "dwm" or "sihost" or "svchost" or "fontdrvhost" or "ctfmon" or "taskhostw" or "runtimebroker" or "shellexperiencehost"
            or "startmenuexperiencehost" or "searchhost" => LockingProcessKind.System,
        _ => sessionId == 0 ? LockingProcessKind.Service : LockingProcessKind.Application,
    };

    internal static void ReadRestartManagerList(ReadOnlySpan<byte> processInfos, int count, HashSet<int> found)
    {
        for (var i = 0; i < count; i++)
            found.Add(MemoryMarshal.Read<int>(processInfos[(i * ProcessInfoSize)..]));
    }

    /// <summary>FILE_PROCESS_IDS_USING_FILE_INFORMATION: a 32-bit count, padded to pointer size, then pointer-sized ids.</summary>
    internal static void ReadFileUsers(ReadOnlySpan<nint> information, HashSet<int> found)
    {
        var count = Math.Min((int)(information[0] & int.MaxValue), information.Length - 1);
        foreach (var id in information.Slice(1, count))
            found.Add((int)id);
    }
}
