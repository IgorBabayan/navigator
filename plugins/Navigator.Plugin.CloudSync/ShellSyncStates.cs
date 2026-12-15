using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Channels;
using Navigator.Core.IO;

namespace Navigator.Plugin.CloudSync;

/// <summary>Reads the sync states that are not part of a directory listing (STORAGEPROVIDERSTATE_* values).</summary>
internal interface ISyncStateReader
{
    /// <summary>The state of every entry, in batches as they become known; 0 for items the shell knows nothing about.</summary>
    IAsyncEnumerable<IReadOnlyList<(FileEntry Entry, uint State)>> ReadAsync(IReadOnlyList<FileEntry> entries, CancellationToken cancellationToken);
}

/// <summary>
/// File Explorer's "Availability status" of items: the shell property System.StorageProviderState, which every sync client
/// registered with Windows fills. Reading it never downloads an online-only file.
/// <para>
/// Each read runs on its own low-priority STA thread (shell objects are apartment threaded and a sync client may be slow).
/// Windows hides cloud placeholders from most programs, and the property then always says "sync pending"; the thread asks
/// to see them. That is set for this thread only: the rest of Navigator must keep seeing cloud files as ordinary files,
/// not as reparse points.
/// </para>
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class ShellSyncStateReader : ISyncStateReader
{
    private const sbyte ExposePlaceholders = 2; // PHCM_EXPOSE_PLACEHOLDERS
    private const int FirstBatchMilliseconds = 100;
    private const int LongestBatchMilliseconds = 2000;

    private static readonly Guid ShellItem2Id = new("7E9FB0D3-919F-4307-AB2E-9B1860310C93");

    public IAsyncEnumerable<IReadOnlyList<(FileEntry Entry, uint State)>> ReadAsync(IReadOnlyList<FileEntry> entries, CancellationToken cancellationToken)
    {
        var batches = Channel.CreateUnbounded<IReadOnlyList<(FileEntry, uint)>>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        var worker = new Thread(() => Work(entries, batches.Writer, cancellationToken))
        {
            IsBackground = true,
            Name = "Navigator sync states",
            Priority = ThreadPriority.BelowNormal,
        };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        return batches.Reader.ReadAllAsync(cancellationToken);
    }

    private static void Work(IReadOnlyList<FileEntry> entries, ChannelWriter<IReadOnlyList<(FileEntry, uint)>> output, CancellationToken cancellationToken)
    {
        try
        {
            // Without exposed placeholders every answer would be "sync pending": say nothing instead.
            if (!ExposePlaceholdersToThisThread())
                return;

            var batch = new List<(FileEntry, uint)>();
            var patience = FirstBatchMilliseconds; // the first screen quickly, then fewer and larger updates
            var batchStarted = Environment.TickCount64;
            foreach (var entry in entries)
            {
                if (cancellationToken.IsCancellationRequested)
                    return;
                batch.Add((entry, ReadState(entry.FullPath)));
                if (Environment.TickCount64 - batchStarted < patience)
                    continue;
                output.TryWrite(batch);
                batch = [];
                patience = Math.Min(patience * 2, LongestBatchMilliseconds);
                batchStarted = Environment.TickCount64;
            }

            if (batch.Count > 0)
                output.TryWrite(batch);
        }
        finally
        {
            output.TryComplete();
        }
    }

    private static bool ExposePlaceholdersToThisThread()
    {
        try
        {
            _ = RtlSetThreadPlaceholderCompatibilityMode(ExposePlaceholders);
            return RtlQueryThreadPlaceholderCompatibilityMode() == ExposePlaceholders;
        }
        catch (EntryPointNotFoundException)
        {
            return false; // before Windows 10 1803
        }
    }

    private static uint ReadState(string path)
    {
        nint item;
        var wanted = ShellItem2Id;
        if (SHCreateItemFromParsingName(path, 0, &wanted, &item) < 0 || item == 0)
            return 0;
        try
        {
            // PKEY_StorageProviderState
            var key = new PropertyKey { Format = new Guid(0xE77E90DF, 0x6271, 0x4F5B, 0x83, 0x4F, 0x2D, 0xD1, 0xF2, 0x45, 0xDD, 0xA4), Id = 3 };
            uint state;
            var getUInt32 = (delegate* unmanaged[Stdcall]<nint, PropertyKey*, uint*, int>)(*(nint**)item)[18]; // IShellItem2::GetUInt32
            return getUInt32(item, &key, &state) < 0 ? 0 : state;
        }
        finally
        {
            _ = ((delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)item)[2])(item);
        }
    }

    /// <summary>PROPERTYKEY.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid Format;
        public uint Id;
    }

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHCreateItemFromParsingName(string path, nint bindContext, Guid* interfaceId, nint* item);

    [LibraryImport("ntdll.dll")]
    private static partial sbyte RtlSetThreadPlaceholderCompatibilityMode(sbyte mode);

    [LibraryImport("ntdll.dll")]
    private static partial sbyte RtlQueryThreadPlaceholderCompatibilityMode();
}
