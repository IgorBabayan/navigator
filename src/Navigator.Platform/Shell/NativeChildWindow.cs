using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Navigator.Platform.Shell;

/// <summary>
/// A plain child window (Windows) that a native control host gives to code drawing outside Avalonia, such as preview
/// handlers. It clips its children and siblings, so a foreign window inside it never paints over Navigator.
/// </summary>
[SupportedOSPlatform("windows")]
public static partial class NativeChildWindow
{
    private const uint ChildStyle = 0x40000000 | 0x10000000 | 0x02000000 | 0x04000000; // WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN | WS_CLIPSIBLINGS

    /// <summary>A 1×1 child of <paramref name="parent"/> (the host sizes it); 0 when it could not be created.</summary>
    public static nint Create(nint parent) => CreateWindowExW(0, "Static", string.Empty, ChildStyle, 0, 0, 1, 1, parent, 0, 0, 0);

    public static void Destroy(nint window)
    {
        if (window != 0)
            _ = DestroyWindow(window);
    }

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWindowExW(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(nint window);
}
