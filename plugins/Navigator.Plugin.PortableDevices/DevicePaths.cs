using System.Text;
using Navigator.Core.Navigation;

namespace Navigator.Plugin.PortableDevices;

/// <summary>
/// Addresses of device folders: <c>mtp://{device}/{storage}/{folder}/…</c>. The device's Plug and Play id travels as
/// lower-case hex in the host part (addresses are case-folded there, ids are not), so an address survives history and
/// session restore. Parsing only.
/// </summary>
internal static class DeviceAddress
{
    public const string Scheme = "mtp";

    /// <summary>The id WPD gives the device itself: the parent of its storages.</summary>
    public const string DeviceObjectId = "DEVICE";

    public static string Root(string deviceId)
    {
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        return $"{Scheme}://{Convert.ToHexStringLower(Encoding.UTF8.GetBytes(deviceId))}/";
    }

    public static bool TryGetDeviceId(RemoteAddress address, out string deviceId)
    {
        ArgumentNullException.ThrowIfNull(address);
        deviceId = string.Empty;
        if (!address.Scheme.Equals(Scheme, StringComparison.OrdinalIgnoreCase) || address.Host.Length == 0 || address.Host.Length % 2 != 0)
            return false;
        try
        {
            deviceId = Encoding.UTF8.GetString(Convert.FromHexString(address.Host));
            return deviceId.Length > 0;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// A device object's name as one path segment: slashes (legal in MTP names) become "_", so every name maps to one
    /// segment and back. Empty names fall back to the object id.
    /// </summary>
    public static string Segment(string? name, string objectId)
    {
        var text = string.IsNullOrWhiteSpace(name) ? objectId : name.Trim();
        return text.Replace('/', '_').Replace('\\', '_');
    }

    public static string Combine(string folder, string name) => folder == "/" ? "/" + name : folder + "/" + name;

    public static string Parent(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash <= 0 ? "/" : path[..slash];
    }

    public static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];
}

/// <summary>An object of a device folder, as read from its properties.</summary>
internal sealed record DeviceObject(string Id, string Name, bool IsFolder, long Size, DateTime ModifiedUtc);

/// <summary>
/// Paths to WPD object ids for one device. Objects are addressed by id, people by name: every listing records the ids
/// of the folder's children, so a path resolves without listing again until something changes. Thread-safe.
/// </summary>
internal sealed class ObjectIdCache
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, string> _ids = new(StringComparer.Ordinal) { ["/"] = DeviceAddress.DeviceObjectId };

    public bool TryGet(string path, out string objectId)
    {
        lock (_gate)
            return _ids.TryGetValue(path, out objectId!);
    }

    /// <summary>Records a folder's children (first of equal names wins, as the listing shows only that one) and forgets the paths of children that are gone.</summary>
    public IReadOnlyList<DeviceObject> Record(string folder, IReadOnlyList<DeviceObject> children)
    {
        ArgumentNullException.ThrowIfNull(children);
        var shown = new List<DeviceObject>(children.Count);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (_gate)
        {
            ForgetBelow(folder, keepFolder: true);
            foreach (var child in children)
            {
                if (!names.Add(child.Name))
                    continue;
                _ids[DeviceAddress.Combine(folder, child.Name)] = child.Id;
                shown.Add(child);
            }
        }

        return shown;
    }

    /// <summary>An item changed (renamed, deleted): it and everything below it must be resolved again.</summary>
    public void Forget(string path)
    {
        lock (_gate)
            ForgetBelow(path, keepFolder: false);
    }

    public void Clear()
    {
        lock (_gate)
        {
            _ids.Clear();
            _ids["/"] = DeviceAddress.DeviceObjectId;
        }
    }

    private void ForgetBelow(string path, bool keepFolder)
    {
        var prefix = path == "/" ? "/" : path + "/";
        foreach (var key in _ids.Keys.Where(k => k != "/" && (k.StartsWith(prefix, StringComparison.Ordinal) || (!keepFolder && k == path))).ToList())
            _ids.Remove(key);
    }
}
