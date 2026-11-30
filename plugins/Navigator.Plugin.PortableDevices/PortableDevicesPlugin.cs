using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Navigator.Core.Navigation;
using Navigator.Plugins;

namespace Navigator.Plugin.PortableDevices;

/// <summary>
/// Phones, cameras and players on Windows (MTP/PTP through Windows Portable Devices). Initialization registers the
/// sidebar section and the <c>mtp</c> file system; no device is touched until the sidebar or a pane asks.
/// </summary>
public sealed class PortableDevicesPlugin : INavigatorPlugin, IDisposable
{
    private DevicesSection? _section;
    private DeviceFileSystem? _fileSystem;

    public void Initialize(IPluginContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!OperatingSystem.IsWindows())
            return;
        var text = new PluginStrings(typeof(PortableDevicesPlugin).Assembly, () => context.Language);
        _fileSystem = new DeviceFileSystem(context.Log);
        _section = new DevicesSection(_fileSystem, text, context.Log);
        context.AddFileSystem(_fileSystem);
        context.AddSidebarSection(_section);
    }

    public void Dispose()
    {
        if (!OperatingSystem.IsWindows())
            return;
        _section?.Dispose();
        _fileSystem?.Dispose();
    }
}

/// <summary>
/// The <c>mtp://</c> file system. One open connection per device, kept while the device is connected (opening one costs
/// a USB round trip or more); paths resolve through the ids recorded by listings. All device work runs off the UI thread.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class DeviceFileSystem(IPluginLog log) : IRemoteFileSystem, IRemoteLocationMapper, IDisposable
{
    private readonly ConcurrentDictionary<string, Lazy<Connection>> _connections = new(StringComparer.Ordinal);
    private volatile IReadOnlyDictionary<string, string> _names = new Dictionary<string, string>(StringComparer.Ordinal);

    public IReadOnlyList<string> Schemes { get; } = [DeviceAddress.Scheme];

    /// <summary>Device names by id, from the last device listing (for the root's display name).</summary>
    public void SetDeviceNames(IReadOnlyDictionary<string, string> names)
    {
        _names = names;
        // Connections of unplugged devices are dead: closing them frees the driver's session.
        foreach (var id in _connections.Keys.Where(id => !names.ContainsKey(id)).ToList())
        {
            if (_connections.TryRemove(id, out var gone) && gone.IsValueCreated)
                gone.Value.Device.Dispose();
        }
    }

    public Task<IReadOnlyList<RemoteEntry>> ListAsync(RemoteAddress folder, CancellationToken cancellationToken)
        => Run(folder, (connection, path) =>
        {
            var shown = List(connection, path, cancellationToken);
            return (IReadOnlyList<RemoteEntry>)[.. shown.Select(Entry)];
        }, cancellationToken);

    public Task<RemoteEntry?> GetEntryAsync(RemoteAddress address, CancellationToken cancellationToken)
        => Run<RemoteEntry?>(address, (connection, path) =>
        {
            if (path == "/")
                return new RemoteEntry(string.Empty, true, 0, default);
            var siblings = List(connection, DeviceAddress.Parent(path), cancellationToken);
            var name = DeviceAddress.Name(path);
            return siblings.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)) is { } found ? Entry(found) : null;
        }, cancellationToken);

    public Task<Stream> OpenReadAsync(RemoteAddress file, CancellationToken cancellationToken)
        => Run(file, (connection, path) =>
        {
            var item = Find(connection, path, cancellationToken) ?? throw NotFound(path);
            return item.IsFolder ? throw NotFound(path) : connection.Device.OpenRead(item.Id, item.Size);
        }, cancellationToken);

    public async Task UploadAsync(Stream source, RemoteAddress target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);

        // WPD wants the size before the data: a stream without one is spooled to a temporary file first.
        string? spool = null;
        var data = source;
        try
        {
            if (!source.CanSeek)
            {
                spool = Path.GetTempFileName();
                var file = new FileStream(spool, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
                await source.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
                file.Position = 0;
                data = file;
            }

            var length = data.Length - data.Position;
            await Run(target, (connection, path) =>
            {
                var parentPath = DeviceAddress.Parent(path);
                var name = DeviceAddress.Name(path);
                if (parentPath == "/")
                    throw new RemoteFileSystemException(RemoteErrorKind.AccessDenied, "Files go into a storage of the device, not next to it.");
                var siblings = List(connection, parentPath, cancellationToken);
                if (siblings.Any(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)))
                    throw new RemoteFileSystemException(RemoteErrorKind.AlreadyExists, name);
                connection.Device.Upload(Resolve(connection, parentPath, cancellationToken), name, data, length, cancellationToken);
                return true;
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (!ReferenceEquals(data, source))
                await data.DisposeAsync().ConfigureAwait(false);
        }
    }

    public Task CreateFolderAsync(RemoteAddress folder, CancellationToken cancellationToken)
        => Run(folder, (connection, path) =>
        {
            var parentPath = DeviceAddress.Parent(path);
            var name = DeviceAddress.Name(path);
            if (parentPath == "/")
                throw new RemoteFileSystemException(RemoteErrorKind.AccessDenied, "Folders go into a storage of the device.");
            if (List(connection, parentPath, cancellationToken).Any(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new RemoteFileSystemException(RemoteErrorKind.AlreadyExists, name);
            connection.Device.CreateFolder(Resolve(connection, parentPath, cancellationToken), name);
            return true;
        }, cancellationToken);

    public Task DeleteAsync(RemoteAddress address, bool isDirectory, CancellationToken cancellationToken)
        => Run(address, (connection, path) =>
        {
            if (DeviceAddress.Parent(path) == "/")
                throw new RemoteFileSystemException(RemoteErrorKind.AccessDenied, "A storage of the device cannot be deleted.");
            connection.Device.Delete(Resolve(connection, path, cancellationToken), isDirectory);
            connection.Ids.Forget(path);
            return true;
        }, cancellationToken);

    public Task RenameAsync(RemoteAddress address, string newName, CancellationToken cancellationToken)
        => Run(address, (connection, path) =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(newName);
            var parentPath = DeviceAddress.Parent(path);
            if (parentPath == "/")
                throw new RemoteFileSystemException(RemoteErrorKind.AccessDenied, "A storage of the device cannot be renamed.");
            if (List(connection, parentPath, cancellationToken).Any(s => string.Equals(s.Name, newName, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(s.Name, DeviceAddress.Name(path), StringComparison.OrdinalIgnoreCase)))
                throw new RemoteFileSystemException(RemoteErrorKind.AlreadyExists, newName);
            connection.Device.Rename(Resolve(connection, path, cancellationToken), newName);
            connection.Ids.Forget(path);
            return true;
        }, cancellationToken);

    // ── IRemoteLocationMapper: the device's own name for its root ──

    public string? GetLocalPath(RemoteAddress address) => null;

    public string? GetParentAddress(string localPath) => null;

    public string? GetDisplayName(RemoteAddress address)
        => address.IsRoot && DeviceAddress.TryGetDeviceId(address, out var id) && _names.TryGetValue(id, out var name) && name.Length > 0 ? name : null;

    public void Dispose()
    {
        foreach (var connection in _connections.Values.Where(c => c.IsValueCreated))
            connection.Value.Device.Dispose();
        _connections.Clear();
    }

    private static RemoteEntry Entry(DeviceObject item) => new(item.Name, item.IsFolder, item.Size, item.ModifiedUtc);

    private static RemoteFileSystemException NotFound(string path) => new(RemoteErrorKind.NotFound, path);

    private static IReadOnlyList<DeviceObject> List(Connection connection, string path, CancellationToken cancellationToken)
        => connection.Ids.Record(path, connection.Device.List(Resolve(connection, path, cancellationToken), cancellationToken));

    private static DeviceObject? Find(Connection connection, string path, CancellationToken cancellationToken)
    {
        var name = DeviceAddress.Name(path);
        return List(connection, DeviceAddress.Parent(path), cancellationToken).FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The object id of a path: from the cache, else by listing the folders above it (each once).</summary>
    private static string Resolve(Connection connection, string path, CancellationToken cancellationToken)
    {
        if (connection.Ids.TryGet(path, out var id))
            return id;
        _ = List(connection, DeviceAddress.Parent(path), cancellationToken);
        return connection.Ids.TryGet(path, out id) ? id : throw NotFound(path);
    }

    /// <summary>Runs device work on a worker thread with the device's connection; a lost device is reconnected once.</summary>
    private Task<T> Run<T>(RemoteAddress address, Func<Connection, string, T> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (!DeviceAddress.TryGetDeviceId(address, out var deviceId))
            return Task.FromException<T>(new RemoteFileSystemException(RemoteErrorKind.NotFound, address.ToString()));
        return Task.Run(() =>
        {
            Com.EnsureApartment();
            try
            {
                return work(Connect(deviceId), address.Path);
            }
            catch (RemoteFileSystemException ex) when (ex.Kind == RemoteErrorKind.ConnectionFailed)
            {
                // The device was unplugged and plugged in again, or went to sleep: a fresh connection usually works.
                Disconnect(deviceId);
                return work(Connect(deviceId), address.Path);
            }
        }, cancellationToken);
    }

    private Connection Connect(string deviceId)
    {
        var lazy = _connections.GetOrAdd(deviceId, id => new Lazy<Connection>(() => new Connection(WpdDevice.Open(id)), LazyThreadSafetyMode.ExecutionAndPublication));
        try
        {
            return lazy.Value;
        }
        catch (Exception ex) when (ex is RemoteFileSystemException or COMException)
        {
            _connections.TryRemove(new KeyValuePair<string, Lazy<Connection>>(deviceId, lazy));
            log.Warning("A portable device could not be opened.", ex);
            throw;
        }
    }

    private void Disconnect(string deviceId)
    {
        if (_connections.TryRemove(deviceId, out var connection) && connection.IsValueCreated)
            connection.Value.Device.Dispose();
    }

    private sealed class Connection(WpdDevice device)
    {
        public WpdDevice Device { get; } = device;

        public ObjectIdCache Ids { get; } = new();
    }
}

/// <summary>
/// The sidebar's "Devices" section: one entry per connected phone or camera. Windows tells the plugin when a portable
/// device arrives or leaves (device-interface notifications), so the list is read again only then.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class DevicesSection : IPluginSidebarSection, IDisposable
{
    private const string RefreshCommand = "refresh";

    private readonly DeviceFileSystem _fileSystem;
    private readonly PluginStrings _text;
    private readonly IPluginLog _log;
    private GCHandle _self;
    private nint _notification;

    public DevicesSection(DeviceFileSystem fileSystem, PluginStrings text, IPluginLog log)
    {
        _fileSystem = fileSystem;
        _text = text;
        _log = log;
        _self = GCHandle.Alloc(this);
        Subscribe();
    }

    public string Id => "portable-devices";

    public string Title => _text["Devices.Section"];

    public string IconKey => "Cellphone";

    public string? SystemIconKey => null;

    /// <summary>Right after Network: a plugged-in phone is a place, like a share.</summary>
    public int Order => 110;

    public bool ShowWhenEmpty => false;

    public IReadOnlyList<PluginCommand> Commands => [new PluginCommand(RefreshCommand, _text["Devices.Refresh"], "Refresh")];

    public event EventHandler? Changed;

    public ValueTask<IReadOnlyList<PluginSidebarEntry>> GetEntriesAsync(CancellationToken cancellationToken)
    {
        List<(string Id, string Name)> devices;
        try
        {
            devices = WpdManager.GetDevices();
        }
        catch (Exception ex) when (ex is RemoteFileSystemException or COMException)
        {
            _log.Warning("The list of portable devices could not be read.", ex);
            devices = [];
        }

        _fileSystem.SetDeviceNames(devices.GroupBy(d => d.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Name, StringComparer.Ordinal));
        var detail = _text["Devices.Detail"];
        IReadOnlyList<PluginSidebarEntry> entries =
        [
            .. devices
                .OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(d => new PluginSidebarEntry(d.Id, d.Name.Length > 0 ? d.Name : detail, "Cellphone", Location.Remote(DeviceAddress.Root(d.Id)), detail)),
        ];
        return ValueTask.FromResult(entries);
    }

    public Task ExecuteAsync(string commandId, PluginSidebarEntry? entry, CancellationToken cancellationToken)
    {
        if (commandId == RefreshCommand)
            Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (_notification != 0)
        {
            _ = CM_Unregister_Notification(_notification);
            _notification = 0;
        }

        if (_self.IsAllocated)
            _self.Free();
    }

    /// <summary>Asks Windows for arrivals and removals of portable-device interfaces. Without them, Refresh still works.</summary>
    private void Subscribe()
    {
        var filter = default(NotifyFilter);
        filter.Size = (uint)sizeof(NotifyFilter);
        filter.FilterType = 0; // CM_NOTIFY_FILTER_TYPE_DEVICEINTERFACE
        filter.ClassGuid = WpdIds.DeviceInterfaceClass;
        nint handle = 0;
        var result = CM_Register_Notification(&filter, GCHandle.ToIntPtr(_self), &OnNotification, &handle);
        if (result == 0)
            _notification = handle;
        else
            _log.Warning($"Device notifications are not available (CONFIGRET {result}); use Refresh after plugging in a device.");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint OnNotification(nint notification, nint context, uint action, nint data, uint size)
    {
        // Arrival (0) or removal (1) of a device interface. Called on a system thread: only raise the event.
        if (action is 0 or 1 && context != 0 && GCHandle.FromIntPtr(context).Target is DevicesSection section)
        {
            try
            {
                section.Changed?.Invoke(section, EventArgs.Empty);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                // A late notification during shutdown.
            }
        }

        return 0;
    }

    /// <summary>CM_NOTIFY_FILTER for a device interface class (the union is 400 bytes: the instance-id variant).</summary>
    [StructLayout(LayoutKind.Explicit, Size = 416)]
    private struct NotifyFilter
    {
        [FieldOffset(0)]
        public uint Size;

        [FieldOffset(4)]
        public uint Flags;

        [FieldOffset(8)]
        public int FilterType;

        [FieldOffset(12)]
        public uint Reserved;

        [FieldOffset(16)]
        public Guid ClassGuid;
    }

    [LibraryImport("cfgmgr32.dll")]
    private static partial uint CM_Register_Notification(NotifyFilter* filter, nint context, delegate* unmanaged[Stdcall]<nint, nint, uint, nint, uint, uint> callback, nint* notification);

    [LibraryImport("cfgmgr32.dll")]
    private static partial uint CM_Unregister_Notification(nint notification);
}
