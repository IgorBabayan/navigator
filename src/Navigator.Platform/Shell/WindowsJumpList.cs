using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Navigator.Core.IO;
using Navigator.Core.Platform;

namespace Navigator.Platform.Shell;

/// <summary>
/// The taskbar jump list through ICustomDestinationList (raw COM vtables: no built-in COM interop, trim/AOT safe).
/// Each entry is a shell link to Navigator with the folder as its argument; the single-instance channel hands it to
/// the running window. Updates run on a short-lived STA thread, as the shell's list objects expect.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class WindowsJumpList : IJumpList
{
    private const uint InProcessServer = 1;
    private const uint ApartmentThreaded = 2;
    private const ushort StringValue = 31; // VT_LPWSTR

    private static readonly Guid DestinationListClass = new("77F10CF0-3DB5-4966-B520-B7C54FD35ED6");
    private static readonly Guid CustomDestinationListId = new("6332DEBF-87B5-4670-90C0-5E57B408A49E");
    private static readonly Guid ObjectCollectionClass = new("2D3468C1-36A7-43B6-AC24-D3F02FD9607A");
    private static readonly Guid ObjectCollectionId = new("5632B1A4-E38A-400A-928A-D4CD63230295");
    private static readonly Guid ObjectArrayId = new("92CA9DCD-5622-4BBA-A805-5E9F541BD8C9");
    private static readonly Guid ShellLinkClass = new("00021401-0000-0000-C000-000000000046");
    private static readonly Guid ShellLinkId = new("000214F9-0000-0000-C000-000000000046");
    private static readonly Guid PropertyStoreId = new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
    private static readonly Guid TitleFormat = new("F29F85E0-4FF9-1068-AB91-08002B27B3D9");

    public bool IsSupported => Environment.ProcessPath is not null;

    public IReadOnlyList<string> Update(IReadOnlyList<JumpListCategory> categories)
    {
        ArgumentNullException.ThrowIfNull(categories);
        if (Environment.ProcessPath is not { } executable)
            return [];

        IReadOnlyList<string> removed = [];
        var thread = new Thread(() => removed = UpdateOnThisThread(categories, executable)) { IsBackground = true, Name = "Jump list" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(10));
        return removed;
    }

    private static List<string> UpdateOnThisThread(IReadOnlyList<JumpListCategory> categories, string executable)
    {
        var initialized = CoInitializeEx(0, ApartmentThreaded) >= 0;
        nint list = 0;
        try
        {
            var classId = DestinationListClass;
            var interfaceId = CustomDestinationListId;
            if (CoCreateInstance(&classId, 0, InProcessServer, &interfaceId, &list) < 0 || list == 0)
                return [];

            uint slots;
            nint removedArray = 0;
            var arrayId = ObjectArrayId;
            var beginList = (delegate* unmanaged[Stdcall]<nint, uint*, Guid*, nint*, int>)(*(nint**)list)[4];
            if (beginList(list, &slots, &arrayId, &removedArray) < 0)
                return [];

            var removed = ReadRemovedFolders(removedArray);
            Release(removedArray);

            var appendCategory = (delegate* unmanaged[Stdcall]<nint, char*, nint, int>)(*(nint**)list)[5];
            var remaining = (int)Math.Max(slots, 1) * 2; // the taskbar shows "slots" items; a few more fill taller menus
            foreach (var category in categories)
            {
                var folders = category.Folders.Where(f => !removed.Any(r => PathUtil.AreEqual(r, f.Path))).Take(remaining).ToList();
                if (folders.Count == 0)
                    continue;
                var collection = CreateCollection(folders, executable);
                if (collection == 0)
                    continue;
                fixed (char* title = category.Title)
                    _ = appendCategory(list, title, collection); // refused when the user turned off recent items: nothing to do
                Release(collection);
                remaining -= folders.Count;
                if (remaining <= 0)
                    break;
            }

            var commit = (delegate* unmanaged[Stdcall]<nint, int>)(*(nint**)list)[8];
            _ = commit(list);
            return removed;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException)
        {
            return [];
        }
        finally
        {
            Release(list);
            if (initialized)
                CoUninitialize();
        }
    }

    private static nint CreateCollection(List<JumpListFolder> folders, string executable)
    {
        nint collection = 0;
        var classId = ObjectCollectionClass;
        var interfaceId = ObjectCollectionId;
        if (CoCreateInstance(&classId, 0, InProcessServer, &interfaceId, &collection) < 0 || collection == 0)
            return 0;
        var addObject = (delegate* unmanaged[Stdcall]<nint, nint, int>)(*(nint**)collection)[5];
        foreach (var folder in folders)
        {
            var link = CreateLink(folder, executable);
            if (link == 0)
                continue;
            _ = addObject(collection, link);
            Release(link);
        }

        return collection;
    }

    private static nint CreateLink(JumpListFolder folder, string executable)
    {
        nint link = 0;
        var classId = ShellLinkClass;
        var interfaceId = ShellLinkId;
        if (CoCreateInstance(&classId, 0, InProcessServer, &interfaceId, &link) < 0 || link == 0)
            return 0;

        var vtable = *(nint**)link;
        var setPath = (delegate* unmanaged[Stdcall]<nint, char*, int>)vtable[20];
        var setArguments = (delegate* unmanaged[Stdcall]<nint, char*, int>)vtable[11];
        var setDescription = (delegate* unmanaged[Stdcall]<nint, char*, int>)vtable[7];
        var setIconLocation = (delegate* unmanaged[Stdcall]<nint, char*, int, int>)vtable[17];
        var arguments = JumpListArguments.Quote(folder.Path);
        var icon = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "shell32.dll");
        fixed (char* exe = executable)
        fixed (char* args = arguments)
        fixed (char* tip = folder.Path)
        fixed (char* iconFile = icon)
        {
            if (setPath(link, exe) < 0 || setArguments(link, args) < 0)
            {
                Release(link);
                return 0;
            }

            _ = setDescription(link, tip);
            _ = setIconLocation(link, iconFile, 3); // the closed folder
        }

        // The entry's text is the link's title property.
        var store = QueryInterface(link, PropertyStoreId);
        if (store != 0)
        {
            var value = Marshal.StringToCoTaskMemUni(folder.Title);
            try
            {
                var key = new PropertyKey { FormatId = TitleFormat, PropertyId = 2 };
                var variant = new PropVariant { Type = StringValue, Value = value };
                var setValue = (delegate* unmanaged[Stdcall]<nint, PropertyKey*, PropVariant*, int>)(*(nint**)store)[6];
                var commit = (delegate* unmanaged[Stdcall]<nint, int>)(*(nint**)store)[7];
                if (setValue(store, &key, &variant) >= 0)
                    _ = commit(store);
            }
            finally
            {
                Marshal.FreeCoTaskMem(value);
                Release(store);
            }
        }

        return link;
    }

    /// <summary>Folders of the entries the user removed ("Remove from this list").</summary>
    private static List<string> ReadRemovedFolders(nint array)
    {
        var result = new List<string>();
        if (array == 0)
            return result;
        uint count;
        var getCount = (delegate* unmanaged[Stdcall]<nint, uint*, int>)(*(nint**)array)[3];
        var getAt = (delegate* unmanaged[Stdcall]<nint, uint, Guid*, nint*, int>)(*(nint**)array)[4];
        if (getCount(array, &count) < 0)
            return result;
        var linkId = ShellLinkId;
        var buffer = stackalloc char[1024];
        for (uint i = 0; i < count; i++)
        {
            nint link = 0;
            if (getAt(array, i, &linkId, &link) < 0 || link == 0)
                continue;
            var getArguments = (delegate* unmanaged[Stdcall]<nint, char*, int, int>)(*(nint**)link)[10];
            if (getArguments(link, buffer, 1024) >= 0 && JumpListArguments.Unquote(new string(buffer)) is { } path)
                result.Add(path);
            Release(link);
        }

        return result;
    }

    private static nint QueryInterface(nint unknown, Guid interfaceId)
    {
        nint result = 0;
        var query = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(nint**)unknown)[0];
        return query(unknown, &interfaceId, &result) >= 0 ? result : 0;
    }

    private static void Release(nint unknown)
    {
        if (unknown != 0)
            _ = ((delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)unknown)[2])(unknown);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid FormatId;
        public uint PropertyId;
    }

    /// <summary>PROPVARIANT holding a string pointer (16 bytes on 32-bit, 24 on 64-bit).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort Type;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public nint Value;
        public nint Padding;
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint coInit);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(Guid* classId, nint outer, uint context, Guid* interfaceId, nint* instance);
}
