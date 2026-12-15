using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Navigator.Platform.SystemTools;

namespace Navigator.UnitTests;

[TestClass]
public sealed class SystemToolsTests
{
    /// <summary>Win32 libraries that export string APIs as an A/W pair (no undecorated name).</summary>
    private static readonly HashSet<string> Win32Libraries = new(StringComparer.OrdinalIgnoreCase)
    {
        "kernel32", "user32", "shell32", "shlwapi", "gdi32", "advapi32", "mpr", "winmm", "wintrust", "netapi32", "comdlg32",
    };

    /// <summary>Exports that exist only in Unicode, under their plain name.</summary>
    private static readonly HashSet<string> UnicodeOnlyExports = new(StringComparer.Ordinal)
    {
        "SHParseDisplayName", "SHObjectProperties", "SHChangeNotify", "SHCreateItemFromParsingName",
        "SHGetPropertyStoreFromParsingName", "SHCreateStreamOnFileEx", "SHLoadIndirectString", "SHAssocEnumHandlers",
        "CryptCATAdminAcquireContext2", "NetShareEnum",
    };

    /// <summary>
    /// LibraryImport binds the exact entry point (no A/W probing as DllImport does), so a UTF-16 import of a Win32
    /// A/W pair must name the W export: "AssocQueryString" crashed every right-click with EntryPointNotFoundException.
    /// </summary>
    [TestMethod]
    public void Utf16LibraryImports_BindExistingUnicodeExports()
    {
        var offenders = new List<string>();
        foreach (var assembly in NavigatorAssemblies())
        {
            foreach (var type in LoadableTypes(assembly))
            {
                foreach (var method in type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (method.GetCustomAttribute<LibraryImportAttribute>() is not { StringMarshalling: StringMarshalling.Utf16 } import)
                        continue;
                    var library = Path.GetFileNameWithoutExtension(import.LibraryName);
                    if (!Win32Libraries.Contains(library))
                        continue;
                    var entryPoint = import.EntryPoint ?? method.Name;
                    if (!entryPoint.EndsWith('W') && !UnicodeOnlyExports.Contains(entryPoint))
                        offenders.Add($"{type.FullName}.{method.Name} -> {library}!{entryPoint}");
                }
            }
        }

        Assert.AreEqual(0, offenders.Count, "Imports bound to a missing undecorated export: " + string.Join(", ", offenders));
    }

    [TestMethod]
    public void WindowsCanPrint_QueriesVerbWithoutThrowing()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows-specific shell verb lookup.");
            return;
        }

        AssertWindowsCanPrint();
    }

    [SupportedOSPlatform("windows")]
    private static void AssertWindowsCanPrint()
    {
        var root = Directory.CreateTempSubdirectory("navigator-print-");
        try
        {
            var text = Path.Combine(root.FullName, "a.txt");
            var noExtension = Path.Combine(root.FullName, "plain");
            var unknown = Path.Combine(root.FullName, "b.navigatornoverbext");
            File.WriteAllText(text, "x");
            File.WriteAllText(noExtension, "x");
            File.WriteAllText(unknown, "x");

            var tools = new WindowsSystemTools();
            Assert.IsTrue(tools.CanPrint(text), "text files register the print verb");
            Assert.IsTrue(tools.CanPrint(text), "the cached answer is the same");
            Assert.IsFalse(tools.CanPrint(noExtension));
            Assert.IsFalse(tools.CanPrint(unknown));
            Assert.IsFalse(tools.CanPrint(root.FullName), "folders are not printed");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static IEnumerable<Assembly> NavigatorAssemblies()
    {
        yield return typeof(WindowsSystemTools).Assembly;
        foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory, "Navigator.Plugin.*.dll"))
        {
            Assembly? plugin;
            try
            {
                plugin = Assembly.LoadFrom(file);
            }
            catch (BadImageFormatException)
            {
                plugin = null;
            }

            if (plugin is not null)
                yield return plugin;
        }
    }

    private static IEnumerable<Type> LoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException e)
        {
            return e.Types.OfType<Type>();
        }
    }
}
