using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Navigator.Plugins;

namespace Navigator.Plugin.PortableDevices;

/// <summary>A PROPERTYKEY: property set and id.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct PropertyKey(Guid formatId, uint propertyId)
{
    public Guid FormatId = formatId;
    public uint PropertyId = propertyId;
}

/// <summary>A PROPVARIANT large enough for every platform (24 bytes on 64-bit, 16 on 32-bit; the extra bytes are unused).</summary>
[StructLayout(LayoutKind.Explicit, Size = 24)]
internal struct PropVariant
{
    public const ushort StringPointer = 31; // VT_LPWSTR
    public const ushort Date = 7;           // VT_DATE

    [FieldOffset(0)]
    public ushort Type;

    [FieldOffset(8)]
    public nint Pointer;

    [FieldOffset(8)]
    public double Double;
}

/// <summary>Identifiers of Windows Portable Devices (PortableDeviceApi.h, PortableDevice.h).</summary>
internal static class WpdIds
{
    public static readonly Guid ManagerClass = new("0AF10CEC-2ECD-4B92-9581-34F6AE0637F3");
    public static readonly Guid ManagerInterface = new("A1567595-4C2F-4574-A6FA-ECEF917B9A40");

    /// <summary>The free-threaded device object: usable from any thread of the multithreaded apartment.</summary>
    public static readonly Guid DeviceFreeThreadedClass = new("F7C0039A-4762-488A-B4B3-760EF9A1BA9B");
    public static readonly Guid DeviceInterface = new("625E2DF8-6392-4CF0-9AD1-3CFA5F17775C");
    public static readonly Guid ValuesClass = new("0C15D503-D017-47CE-9016-7B3F978721CC");
    public static readonly Guid ValuesInterface = new("6848F6F2-3155-4F86-B6F5-263EEEAB3143");
    public static readonly Guid KeyCollectionClass = new("DE2D022D-2480-43BE-97F0-D1FA2CF98F4F");
    public static readonly Guid KeyCollectionInterface = new("DADA2357-E0AD-492E-98DB-DD61C53BA353");
    public static readonly Guid PropVariantCollectionClass = new("08A99E2F-6D6D-4B80-AF5A-BAF2BCBE4CB9");
    public static readonly Guid PropVariantCollectionInterface = new("89B2E422-4F1B-4316-BCEF-A44AFEA83EB3");

    /// <summary>GUID_DEVINTERFACE_WPD: the device interface every portable device registers.</summary>
    public static readonly Guid DeviceInterfaceClass = new("6AC27878-A6FA-4155-BA85-F98F491D4F33");

    public static readonly Guid FolderType = new("27E2E392-A111-48E0-AB0C-E17705A05F85");
    public static readonly Guid FunctionalObjectType = new("99ED0160-17FF-4C44-9D98-1D7A6F941921");
    public static readonly Guid GenericFileType = new("0085E0A6-8D34-45D7-BC5C-447E59C73D48");
    public static readonly Guid PropertiesOnlyFormat = new("30010000-AE6C-4804-98BA-C57B46965FE7");
    public static readonly Guid UnspecifiedFormat = new("30000000-AE6C-4804-98BA-C57B46965FE7");

    private static readonly Guid ObjectProperties = new("EF6B490D-5CD8-437A-AFFC-DA8B60EE4A3C");
    private static readonly Guid ClientInformation = new("204D9F0C-2292-4080-9F42-40664E70F859");

    public static readonly PropertyKey ObjectParentId = new(ObjectProperties, 3);
    public static readonly PropertyKey ObjectName = new(ObjectProperties, 4);
    public static readonly PropertyKey ObjectFormat = new(ObjectProperties, 6);
    public static readonly PropertyKey ObjectContentType = new(ObjectProperties, 7);
    public static readonly PropertyKey ObjectIsHidden = new(ObjectProperties, 9);
    public static readonly PropertyKey ObjectSize = new(ObjectProperties, 11);
    public static readonly PropertyKey ObjectOriginalFileName = new(ObjectProperties, 12);
    public static readonly PropertyKey ObjectDateModified = new(ObjectProperties, 19);
    public static readonly PropertyKey ResourceDefault = new(new Guid("E81E79BE-34F0-41BF-B53F-F1A06AE87842"), 0);
    public static readonly PropertyKey ClientName = new(ClientInformation, 2);
    public static readonly PropertyKey ClientMajorVersion = new(ClientInformation, 3);
    public static readonly PropertyKey ClientMinorVersion = new(ClientInformation, 4);
    public static readonly PropertyKey ClientRevision = new(ClientInformation, 5);
    public static readonly PropertyKey ClientSecurityQualityOfService = new(ClientInformation, 8);
    public static readonly PropertyKey ClientDesiredAccess = new(ClientInformation, 9);
}

/// <summary>HRESULTs of device calls as the host's error kinds (decisions only).</summary>
internal static class WpdErrors
{
    public static RemoteErrorKind Kind(int result) => unchecked((uint)result) switch
    {
        0x80070005 => RemoteErrorKind.AccessDenied,
        0x80070002 or 0x80070003 or 0x80070490 => RemoteErrorKind.NotFound,
        0x800700B7 or 0x80070050 => RemoteErrorKind.AlreadyExists,
        // Not connected, device not functioning, busy, not ready, cancelled: the connection is worth opening again.
        0x8007048F or 0x8007001F or 0x800700AA or 0x80070015 or 0x800704C7 => RemoteErrorKind.ConnectionFailed,
        _ => RemoteErrorKind.Other,
    };
}

/// <summary>COM plumbing shared by the WPD wrappers: creation, release and HRESULT → remote error kinds.</summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class Com
{
    public const int AccessDenied = unchecked((int)0x80070005);
    private const uint InProcessServer = 1;

    /// <summary>The calling thread joins the multithreaded apartment (a no-op when it already has one).</summary>
    public static void EnsureApartment() => _ = CoInitializeEx(0, 0);

    public static nint Create(Guid classId, Guid interfaceId)
    {
        nint instance = 0;
        Check(CoCreateInstance(&classId, 0, InProcessServer, &interfaceId, &instance));
        return instance;
    }

    public static void Release(nint unknown)
    {
        if (unknown != 0)
            _ = ((delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)unknown)[2])(unknown);
    }

    public static nint* VTable(nint instance) => *(nint**)instance;

    /// <summary>A string the API allocated (LPWSTR out-parameter), freed after reading.</summary>
    public static string TakeString(nint text)
    {
        if (text == 0)
            return string.Empty;
        try
        {
            return Marshal.PtrToStringUni(text) ?? string.Empty;
        }
        finally
        {
            Marshal.FreeCoTaskMem(text);
        }
    }

    public static void Check(int result)
    {
        if (result < 0)
            throw Error(result);
    }

    /// <summary>A failure as the host shows it: access, missing items and lost devices get their own kinds.</summary>
    public static RemoteFileSystemException Error(int result) => new(WpdErrors.Kind(result), Marshal.GetExceptionForHR(result)?.Message ?? $"0x{result:X8}");

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint coInit);

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(Guid* classId, nint outer, uint context, Guid* interfaceId, nint* instance);

    [LibraryImport("ole32.dll")]
    public static partial int PropVariantClear(PropVariant* value);
}

/// <summary>IPortableDeviceValues: a property bag passed to and returned by WPD calls.</summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe class WpdValues : IDisposable
{
    public WpdValues()
        : this(Com.Create(WpdIds.ValuesClass, WpdIds.ValuesInterface))
    {
    }

    public WpdValues(nint pointer) => Pointer = pointer;

    public nint Pointer { get; private set; }

    public void SetString(PropertyKey key, string value)
    {
        fixed (char* text = value)
            Com.Check(((delegate* unmanaged[Stdcall]<nint, PropertyKey*, char*, int>)Com.VTable(Pointer)[7])(Pointer, &key, text));
    }

    public void SetUInt32(PropertyKey key, uint value)
        => Com.Check(((delegate* unmanaged[Stdcall]<nint, PropertyKey*, uint, int>)Com.VTable(Pointer)[9])(Pointer, &key, value));

    public void SetUInt64(PropertyKey key, ulong value)
        => Com.Check(((delegate* unmanaged[Stdcall]<nint, PropertyKey*, ulong, int>)Com.VTable(Pointer)[13])(Pointer, &key, value));

    public void SetGuid(PropertyKey key, Guid value)
        => Com.Check(((delegate* unmanaged[Stdcall]<nint, PropertyKey*, Guid*, int>)Com.VTable(Pointer)[27])(Pointer, &key, &value));

    public string? GetString(PropertyKey key)
    {
        nint text = 0;
        return ((delegate* unmanaged[Stdcall]<nint, PropertyKey*, nint*, int>)Com.VTable(Pointer)[8])(Pointer, &key, &text) >= 0 ? Com.TakeString(text) : null;
    }

    public ulong? GetUInt64(PropertyKey key)
    {
        ulong value;
        return ((delegate* unmanaged[Stdcall]<nint, PropertyKey*, ulong*, int>)Com.VTable(Pointer)[14])(Pointer, &key, &value) >= 0 ? value : null;
    }

    public Guid? GetGuid(PropertyKey key)
    {
        Guid value;
        return ((delegate* unmanaged[Stdcall]<nint, PropertyKey*, Guid*, int>)Com.VTable(Pointer)[28])(Pointer, &key, &value) >= 0 ? value : null;
    }

    public bool GetBool(PropertyKey key)
    {
        int value;
        return ((delegate* unmanaged[Stdcall]<nint, PropertyKey*, int*, int>)Com.VTable(Pointer)[24])(Pointer, &key, &value) >= 0 && value != 0;
    }

    /// <summary>A VT_DATE property (local OLE automation date) as UTC; default when missing.</summary>
    public DateTime GetDateUtc(PropertyKey key)
    {
        var value = default(PropVariant);
        if (((delegate* unmanaged[Stdcall]<nint, PropertyKey*, PropVariant*, int>)Com.VTable(Pointer)[6])(Pointer, &key, &value) < 0)
            return default;
        try
        {
            if (value.Type != PropVariant.Date || !double.IsFinite(value.Double) || value.Double is < -657435 or > 2958465)
                return default;
            return DateTime.SpecifyKind(DateTime.FromOADate(value.Double), DateTimeKind.Local).ToUniversalTime();
        }
        finally
        {
            _ = Com.PropVariantClear(&value);
        }
    }

    public void Dispose()
    {
        Com.Release(Pointer);
        Pointer = 0;
    }
}

/// <summary>
/// One open device (IPortableDevice and its content, properties and transfer interfaces). WPD devices talk one request at
/// a time over USB, so every call is serialized here; the free-threaded device object lets any worker thread make it.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe class WpdDevice : IDisposable
{
    private const uint ReadAccess = 0x80000000;   // GENERIC_READ
    private const uint ImpersonationLevel = 0x00020000; // SECURITY_IMPERSONATION
    private const uint DeleteWithRecursion = 1;
    private const uint StreamRead = 0;            // STGM_READ
    private const int FetchCount = 64;

    private readonly Lock _gate = new();
    private nint _device;
    private nint _content;
    private nint _properties;
    private nint _resources;
    private nint _keys;

    private WpdDevice(nint device)
    {
        _device = device;
        try
        {
            nint content = 0, properties = 0, resources = 0;
            Com.Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Com.VTable(device)[5])(device, &content));
            _content = content;
            Com.Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Com.VTable(content)[4])(content, &properties));
            _properties = properties;
            Com.Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Com.VTable(content)[5])(content, &resources));
            _resources = resources;
            _keys = Com.Create(WpdIds.KeyCollectionClass, WpdIds.KeyCollectionInterface);
            foreach (var key in (PropertyKey[])[WpdIds.ObjectName, WpdIds.ObjectOriginalFileName, WpdIds.ObjectContentType, WpdIds.ObjectSize, WpdIds.ObjectDateModified, WpdIds.ObjectIsHidden])
            {
                var copy = key;
                Com.Check(((delegate* unmanaged[Stdcall]<nint, PropertyKey*, int>)Com.VTable(_keys)[5])(_keys, &copy));
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Opens the device for reading and writing; read-only when the device (or policy) refuses writing.</summary>
    public static WpdDevice Open(string deviceId)
    {
        Com.EnsureApartment();
        var result = TryOpen(deviceId, readOnly: false, out var device);
        if (result == Com.AccessDenied)
            result = TryOpen(deviceId, readOnly: true, out device);
        Com.Check(result);
        return new WpdDevice(device);
    }

    private static int TryOpen(string deviceId, bool readOnly, out nint device)
    {
        device = Com.Create(WpdIds.DeviceFreeThreadedClass, WpdIds.DeviceInterface);
        using var client = new WpdValues();
        client.SetString(WpdIds.ClientName, "Navigator");
        client.SetUInt32(WpdIds.ClientMajorVersion, 1);
        client.SetUInt32(WpdIds.ClientMinorVersion, 0);
        client.SetUInt32(WpdIds.ClientRevision, 0);
        client.SetUInt32(WpdIds.ClientSecurityQualityOfService, ImpersonationLevel);
        if (readOnly)
            client.SetUInt32(WpdIds.ClientDesiredAccess, ReadAccess);
        int result;
        fixed (char* id = deviceId)
            result = ((delegate* unmanaged[Stdcall]<nint, char*, nint, int>)Com.VTable(device)[3])(device, id, client.Pointer);
        if (result < 0)
        {
            Com.Release(device);
            device = 0;
        }

        return result;
    }

    /// <summary>The children of an object (storages of the device, items of a folder), hidden ones left out.</summary>
    public List<DeviceObject> List(string parentId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            var ids = ChildIds(parentId, cancellationToken);
            var result = new List<DeviceObject>(ids.Count);
            foreach (var id in ids)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Describe(id) is { } item)
                    result.Add(item);
            }

            return result;
        }
    }

    private List<string> ChildIds(string parentId, CancellationToken cancellationToken)
    {
        nint enumerator = 0;
        fixed (char* parent = parentId)
            Com.Check(((delegate* unmanaged[Stdcall]<nint, uint, char*, nint, nint*, int>)Com.VTable(_content)[3])(_content, 0, parent, 0, &enumerator));
        try
        {
            var ids = new List<string>();
            var batch = stackalloc nint[FetchCount];
            var next = (delegate* unmanaged[Stdcall]<nint, uint, nint*, uint*, int>)Com.VTable(enumerator)[3];
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                uint fetched = 0;
                var result = next(enumerator, FetchCount, batch, &fetched);
                for (var i = 0; i < fetched; i++)
                    ids.Add(Com.TakeString(batch[i]));
                if (result != 0 || fetched == 0)
                {
                    Com.Check(result);
                    return ids;
                }
            }
        }
        finally
        {
            Com.Release(enumerator);
        }
    }

    private DeviceObject? Describe(string objectId)
    {
        nint values = 0;
        int result;
        fixed (char* id = objectId)
            result = ((delegate* unmanaged[Stdcall]<nint, char*, nint, nint*, int>)Com.VTable(_properties)[5])(_properties, id, _keys, &values);
        if (result < 0 || values == 0)
            return null;
        using var properties = new WpdValues(values);
        if (properties.GetBool(WpdIds.ObjectIsHidden))
            return null;
        var type = properties.GetGuid(WpdIds.ObjectContentType);
        var isFolder = type == WpdIds.FolderType || type == WpdIds.FunctionalObjectType;
        // Files are named by their file name ("IMG_0001.JPG"); storages and folders by their name ("Internal storage").
        var name = isFolder
            ? properties.GetString(WpdIds.ObjectName) ?? properties.GetString(WpdIds.ObjectOriginalFileName)
            : properties.GetString(WpdIds.ObjectOriginalFileName) ?? properties.GetString(WpdIds.ObjectName);
        var size = properties.GetUInt64(WpdIds.ObjectSize) is { } length and <= long.MaxValue ? (long)length : 0;
        return new DeviceObject(objectId, DeviceAddress.Segment(name, objectId), isFolder, isFolder ? 0 : size, properties.GetDateUtc(WpdIds.ObjectDateModified));
    }

    /// <summary>A stream of the object's data (its default resource). The caller disposes it.</summary>
    public Stream OpenRead(string objectId, long length)
    {
        lock (_gate)
        {
            nint stream = 0;
            uint optimal = 0;
            var key = WpdIds.ResourceDefault;
            fixed (char* id = objectId)
                Com.Check(((delegate* unmanaged[Stdcall]<nint, char*, PropertyKey*, uint, uint*, nint*, int>)Com.VTable(_resources)[5])(_resources, id, &key, StreamRead, &optimal, &stream));
            return new ComReadStream(stream, length, _gate);
        }
    }

    public void CreateFolder(string parentId, string name)
    {
        lock (_gate)
        {
            using var values = new WpdValues();
            values.SetString(WpdIds.ObjectParentId, parentId);
            values.SetString(WpdIds.ObjectName, name);
            values.SetString(WpdIds.ObjectOriginalFileName, name);
            values.SetGuid(WpdIds.ObjectContentType, WpdIds.FolderType);
            values.SetGuid(WpdIds.ObjectFormat, WpdIds.PropertiesOnlyFormat);
            nint created = 0;
            Com.Check(((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)Com.VTable(_content)[6])(_content, values.Pointer, &created));
            Marshal.FreeCoTaskMem(created);
        }
    }

    /// <summary>Writes a new file of <paramref name="length"/> bytes (WPD needs the size before the data).</summary>
    public void Upload(string parentId, string name, Stream source, long length, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            using var values = new WpdValues();
            values.SetString(WpdIds.ObjectParentId, parentId);
            values.SetString(WpdIds.ObjectName, Path.GetFileNameWithoutExtension(name));
            values.SetString(WpdIds.ObjectOriginalFileName, name);
            values.SetUInt64(WpdIds.ObjectSize, (ulong)length);
            values.SetGuid(WpdIds.ObjectContentType, WpdIds.GenericFileType);
            values.SetGuid(WpdIds.ObjectFormat, WpdIds.UnspecifiedFormat);
            nint stream = 0;
            uint optimal = 0;
            Com.Check(((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint*, nint*, int>)Com.VTable(_content)[7])(_content, values.Pointer, &stream, &optimal, null));
            try
            {
                var buffer = new byte[Math.Clamp((int)optimal, 64 * 1024, 1024 * 1024)];
                var write = (delegate* unmanaged[Stdcall]<nint, byte*, uint, uint*, int>)Com.VTable(stream)[4];
                int read;
                while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    fixed (byte* data = buffer)
                    {
                        var offset = 0;
                        while (offset < read)
                        {
                            uint written = 0;
                            Com.Check(write(stream, data + offset, (uint)(read - offset), &written));
                            if (written == 0)
                                throw Com.Error(unchecked((int)0x8007001D)); // ERROR_WRITE_FAULT
                            offset += (int)written;
                        }
                    }
                }

                // IStream::Commit creates the object; releasing the stream without it abandons the transfer.
                Com.Check(((delegate* unmanaged[Stdcall]<nint, uint, int>)Com.VTable(stream)[8])(stream, 0));
            }
            finally
            {
                Com.Release(stream);
            }
        }
    }

    public void Delete(string objectId, bool recursive)
    {
        lock (_gate)
        {
            var objects = Com.Create(WpdIds.PropVariantCollectionClass, WpdIds.PropVariantCollectionInterface);
            var text = Marshal.StringToCoTaskMemUni(objectId);
            try
            {
                var item = new PropVariant { Type = PropVariant.StringPointer, Pointer = text };
                Com.Check(((delegate* unmanaged[Stdcall]<nint, PropVariant*, int>)Com.VTable(objects)[5])(objects, &item));
                Com.Check(((delegate* unmanaged[Stdcall]<nint, uint, nint, nint, int>)Com.VTable(_content)[8])(_content, recursive ? DeleteWithRecursion : 0, objects, 0));
            }
            finally
            {
                Marshal.FreeCoTaskMem(text);
                Com.Release(objects);
            }
        }
    }

    /// <summary>Renames by the object's file name (what Explorer and the device's own file manager show).</summary>
    public void Rename(string objectId, string newName)
    {
        lock (_gate)
        {
            using var values = new WpdValues();
            values.SetString(WpdIds.ObjectOriginalFileName, newName);
            nint results = 0;
            int outcome;
            fixed (char* id = objectId)
                outcome = ((delegate* unmanaged[Stdcall]<nint, char*, nint, nint*, int>)Com.VTable(_properties)[6])(_properties, id, values.Pointer, &results);
            Com.Release(results);
            Com.Check(outcome);
            // S_FALSE: the device took the call but refused the value (read-only name).
            if (outcome == 1)
                throw Com.Error(Com.AccessDenied);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            Com.Release(_keys);
            Com.Release(_resources);
            Com.Release(_properties);
            Com.Release(_content);
            if (_device != 0)
                _ = ((delegate* unmanaged[Stdcall]<nint, int>)Com.VTable(_device)[8])(_device); // Close
            Com.Release(_device);
            _keys = _resources = _properties = _content = _device = 0;
        }
    }
}

/// <summary>A read-only stream over a WPD IStream; reads share the device's lock with every other call.</summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe class ComReadStream(nint stream, long length, Lock gate) : Stream
{
    private nint _stream = stream;
    private long _position;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => length;

    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_stream == 0, this);
        if (buffer.IsEmpty)
            return 0;
        uint read = 0;
        lock (gate)
        {
            fixed (byte* data = buffer)
                Com.Check(((delegate* unmanaged[Stdcall]<nint, byte*, uint, uint*, int>)Com.VTable(_stream)[3])(_stream, data, (uint)buffer.Length, &read));
        }

        _position += read;
        return (int)read;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        lock (gate)
        {
            Com.Release(_stream);
            _stream = 0;
        }

        base.Dispose(disposing);
    }
}

/// <summary>IPortableDeviceManager: the connected devices and their names.</summary>
[SupportedOSPlatform("windows")]
internal static unsafe class WpdManager
{
    /// <summary>Plug and Play ids and friendly names of the connected devices.</summary>
    public static List<(string Id, string Name)> GetDevices()
    {
        Com.EnsureApartment();
        var manager = Com.Create(WpdIds.ManagerClass, WpdIds.ManagerInterface);
        try
        {
            var table = Com.VTable(manager);
            _ = ((delegate* unmanaged[Stdcall]<nint, int>)table[4])(manager); // RefreshDeviceList: devices plugged in since the last call
            uint count = 0;
            var getDevices = (delegate* unmanaged[Stdcall]<nint, nint*, uint*, int>)table[3];
            Com.Check(getDevices(manager, null, &count));
            if (count == 0)
                return [];
            var ids = new nint[count];
            fixed (nint* buffer = ids)
                Com.Check(getDevices(manager, buffer, &count));
            var devices = new List<(string, string)>((int)count);
            for (var i = 0; i < count; i++)
            {
                var id = Com.TakeString(ids[i]);
                devices.Add((id, FriendlyName(manager, id)));
            }

            return devices;
        }
        finally
        {
            Com.Release(manager);
        }
    }

    private static string FriendlyName(nint manager, string deviceId)
    {
        var getName = (delegate* unmanaged[Stdcall]<nint, char*, char*, uint*, int>)Com.VTable(manager)[5];
        uint length = 0;
        fixed (char* id = deviceId)
        {
            if (getName(manager, id, null, &length) < 0 || length is 0 or > 1024)
                return string.Empty;
            var name = stackalloc char[(int)length];
            return getName(manager, id, name, &length) >= 0 ? new string(name).Trim() : string.Empty;
        }
    }
}
