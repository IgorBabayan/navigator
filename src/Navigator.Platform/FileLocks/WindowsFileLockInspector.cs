using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using Navigator.Core.Platform;

namespace Navigator.Platform.FileLocks;

/// <summary>
/// Windows: files are looked up with the Restart Manager, in batches. It refuses folders, so those are asked one by one
/// for the processes that have them open (a terminal's current folder, an Explorer window, another program's watch).
/// Neither needs administrator rights, and neither touches the handles of other processes.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class WindowsFileLockInspector : ProcessFileLockInspector
{
    private const int FilesPerQuery = 128;
    private const int MaxFiles = 8192;

    private const int ErrorMoreData = 234;
    private const int SessionKeyLength = 33;

    private const uint FileReadAttributes = 0x80;
    private const uint OpenExisting = 3;
    private const uint FlagBackupSemantics = 0x02000000;
    private const uint FlagOpenReparsePoint = 0x00200000;
    private const int FileProcessIdsUsingFileInformation = 47;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
    private const int StatusBufferOverflow = unchecked((int)0x80000005);

    private static readonly EnumerationOptions OneLevel = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        AttributesToSkip = 0,
        ReturnSpecialDirectories = false,
    };

    protected override void FindProcessIds(string path, HashSet<int> found, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(path))
        {
            QueryFiles([path], found);
            return;
        }

        // Breadth first: what blocks a folder is usually near its top, and the time is limited.
        var folders = new Queue<string>();
        folders.Enqueue(path);
        var files = new List<string>(FilesPerQuery);
        var fileCount = 0;
        while (folders.TryDequeue(out var folder))
        {
            if (cancellationToken.IsCancellationRequested)
                return;
            QueryFolder(folder, found);
            try
            {
                foreach (var item in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", OneLevel))
                {
                    if (cancellationToken.IsCancellationRequested)
                        return;
                    if ((item.Attributes & FileAttributes.Directory) != 0)
                    {
                        // Links are not followed. OneDrive folders are reparse points too, but have no link target.
                        if ((item.Attributes & FileAttributes.ReparsePoint) == 0 || item.LinkTarget is null)
                            folders.Enqueue(item.FullName);
                        continue;
                    }

                    if (fileCount >= MaxFiles)
                        continue;
                    fileCount++;
                    files.Add(item.FullName);
                    if (files.Count == FilesPerQuery)
                    {
                        QueryFiles([.. files], found);
                        files.Clear();
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Unreadable or just removed: the rest of the tree still counts.
            }
        }

        if (files.Count > 0)
            QueryFiles([.. files], found);
    }

    protected override LockingProcessKind KindOf(Process process) => WindowsProcessLists.KindOf(process.ProcessName, process.SessionId);

    protected override string? DisplayNameOf(Process process)
    {
        try
        {
            return process.MainModule?.FileVersionInfo.FileDescription;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or NotSupportedException)
        {
            return null; // elevated or protected: the process name has to do
        }
    }

    protected override bool RequestClose(Process process) => process.CloseMainWindow();

    protected override Task<bool> EndElevatedAsync(int processId, CancellationToken cancellationToken) => ProcessRunner.EndElevatedAsync(processId, cancellationToken);

    private static void QueryFiles(string[] files, HashSet<int> found)
    {
        var key = stackalloc char[SessionKeyLength];
        if (RmStartSession(out var session, 0, key) != 0)
            return;
        try
        {
            if (RmRegisterResources(session, (uint)files.Length, files, 0, 0, 0, 0) != 0)
                return;

            var capacity = 16u;
            for (var attempt = 0; attempt < 4; attempt++)
            {
                var buffer = new byte[capacity * WindowsProcessLists.ProcessInfoSize];
                var count = capacity;
                int result;
                uint needed;
                fixed (byte* pointer = buffer)
                    result = RmGetList(session, out needed, ref count, pointer, out _);
                if (result == ErrorMoreData)
                {
                    capacity = needed + 8; // more may start in between
                    continue;
                }

                if (result == 0)
                    WindowsProcessLists.ReadRestartManagerList(buffer, (int)count, found);
                return;
            }
        }
        finally
        {
            _ = RmEndSession(session);
        }
    }

    private static void QueryFolder(string folder, HashSet<int> found)
    {
        // Asking for attributes only always succeeds, whatever share mode the other programs chose.
        using var handle = CreateFileW(folder, FileReadAttributes, 7, 0, OpenExisting, FlagBackupSemantics | FlagOpenReparsePoint, 0);
        if (handle.IsInvalid)
            return;

        for (var slots = 64; slots <= 4096; slots *= 4)
        {
            var buffer = new nint[slots];
            int status;
            fixed (nint* pointer = buffer)
                status = NtQueryInformationFile(handle, out _, pointer, (uint)(slots * sizeof(nint)), FileProcessIdsUsingFileInformation);
            if (status is StatusInfoLengthMismatch or StatusBufferOverflow)
                continue;
            if (status >= 0)
                WindowsProcessLists.ReadFileUsers(buffer, found);
            return;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public nint Status;
        public nint Information;
    }

    [LibraryImport("rstrtmgr.dll")]
    private static partial int RmStartSession(out uint session, uint flags, char* sessionKey);

    [LibraryImport("rstrtmgr.dll")]
    private static partial int RmEndSession(uint session);

    [LibraryImport("rstrtmgr.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RmRegisterResources(uint session, uint fileCount, string[] files, uint applicationCount, nint applications, uint serviceCount, nint services);

    [LibraryImport("rstrtmgr.dll")]
    private static partial int RmGetList(uint session, out uint needed, ref uint count, byte* processInfos, out uint rebootReasons);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFileW(string fileName, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("ntdll.dll")]
    private static partial int NtQueryInformationFile(SafeFileHandle file, out IoStatusBlock status, void* information, uint length, int informationClass);
}
