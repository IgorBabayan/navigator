using System.Text.RegularExpressions;
using Navigator.Core.Platform;

namespace Navigator.UnitTests;

[TestClass]
public sealed class OsCommandIconTests
{
    private static readonly OperatingSystemKind[] Systems = [OperatingSystemKind.Windows, OperatingSystemKind.MacOS, OperatingSystemKind.Linux];

    [TestMethod]
    [DataRow("New")]
    [DataRow("Cut")]
    [DataRow("Copy")]
    [DataRow("Paste")]
    [DataRow("Rename")]
    [DataRow("Delete")]
    [DataRow("Share")]
    [DataRow("Sort")]
    [DataRow("Group")]
    [DataRow("Layout")]
    [DataRow("More")]
    [DataRow("Properties")]
    [DataRow("Download")]
    [DataRow("Upload")]
    public void ToolbarCommands_HaveAnOsPictureOnEverySystem(string command)
    {
        foreach (var os in Systems)
            Assert.IsTrue(OsCommandIcons.HasPicture(command, os), $"{command} on {os}");
    }

    [TestMethod]
    [DataRow("Undo")]
    [DataRow("Redo")]
    [DataRow("Refresh")]
    [DataRow("Search")]
    [DataRow("Terminal")]
    [DataRow("FolderAdd")]
    [DataRow("Pin")]
    [DataRow("Settings")]
    public void MenuCommands_UseTheOsPicture(string command)
    {
        foreach (var os in Systems)
            Assert.IsTrue(OsCommandIcons.HasPicture(command, os), $"{command} on {os}");
    }

    [TestMethod]
    [DataRow("Folder")]
    [DataRow("Pdf")]
    [DataRow("Drive")]
    [DataRow("CloudOneDrive")]
    [DataRow("Tune")]
    [DataRow("CalendarEdit")]
    [DataRow("")]
    [DataRow(null)]
    public void ColoredOrUnknownIcons_KeepNavigatorsOwn(string? key)
    {
        Assert.IsNull(OsCommandIcons.Find(key));
        Assert.IsNull(OsCommandIcons.WindowsGlyph(key));
        Assert.IsNull(OsCommandIcons.MacSymbol(key));
        Assert.AreEqual(0, OsCommandIcons.FreedesktopNames(key).Length);
        foreach (var os in Systems)
            Assert.IsFalse(OsCommandIcons.HasPicture(key, os));
    }

    [TestMethod]
    public void MissingPicture_OnOneSystem_FallsBackOnlyThere()
    {
        // No shared Segoe glyph for a new tab: Windows draws Navigator's icon, macOS and Linux their own.
        Assert.IsFalse(OsCommandIcons.HasPicture("TabPlus", OperatingSystemKind.Windows));
        Assert.IsTrue(OsCommandIcons.HasPicture("TabPlus", OperatingSystemKind.MacOS));
        Assert.IsTrue(OsCommandIcons.HasPicture("TabPlus", OperatingSystemKind.Linux));
        Assert.IsFalse(OsCommandIcons.HasPicture("Tag", OperatingSystemKind.Linux));
        Assert.IsTrue(OsCommandIcons.HasPicture("Tag", OperatingSystemKind.Windows));
    }

    [TestMethod]
    public void UnknownSystems_NeverAskTheOs()
    {
        foreach (var key in OsCommandIcons.Keys)
            Assert.IsFalse(OsCommandIcons.HasPicture(key, OperatingSystemKind.Other), key);
    }

    [TestMethod]
    public void Lookups_AreCaseSensitive_LikeTheIconCatalog()
    {
        Assert.IsNotNull(OsCommandIcons.Find("Cut"));
        Assert.IsNull(OsCommandIcons.Find("cut"));
    }

    [TestMethod]
    public void WindowsGlyphs_AreIconFontCodePoints()
    {
        Assert.AreEqual('', OsCommandIcons.WindowsGlyph("Cut"));
        Assert.AreEqual('', OsCommandIcons.WindowsGlyph("New"));
        foreach (var key in OsCommandIcons.Keys)
        {
            if (OsCommandIcons.WindowsGlyph(key) is { } glyph)
                Assert.IsTrue(glyph is >= '' and <= '', $"{key}: U+{(int)glyph:X4} is outside the private use area");
        }
    }

    [TestMethod]
    public void FreedesktopNames_PutRecolorableSymbolicIconsFirst()
    {
        CollectionAssert.AreEqual(new[] { "edit-undo-symbolic", "edit-undo" }, OsCommandIcons.FreedesktopNames("Undo"));
        CollectionAssert.AreEqual(new[] { "edit-cut-symbolic", "edit-cut" }, OsCommandIcons.FreedesktopNames("Cut"));
        foreach (var key in OsCommandIcons.Keys)
        {
            var names = OsCommandIcons.FreedesktopNames(key);
            var firstColored = Array.FindIndex(names, name => !name.EndsWith("-symbolic", StringComparison.Ordinal));
            var lastSymbolic = Array.FindLastIndex(names, name => name.EndsWith("-symbolic", StringComparison.Ordinal));
            Assert.IsTrue(firstColored < 0 || lastSymbolic < firstColored, key);
            Assert.AreEqual(names.Length, names.Distinct(StringComparer.Ordinal).Count(), key);
        }
    }

    [TestMethod]
    public void MacSymbols_AreSfSymbolNames()
    {
        Assert.AreEqual("scissors", OsCommandIcons.MacSymbol("Cut"));
        foreach (var key in OsCommandIcons.Keys)
        {
            if (OsCommandIcons.MacSymbol(key) is { } symbol)
                Assert.IsTrue(Regex.IsMatch(symbol, "^[a-z0-9]+(\\.[a-z0-9]+)*$"), $"{key}: {symbol}");
        }
    }

    [TestMethod]
    public void Lookups_ReturnOneSharedEntryPerKey()
        => Assert.AreSame(OsCommandIcons.Find("Copy"), OsCommandIcons.Find("Copy"));

    [TestMethod]
    public void PlatformProviders_ReadTheSharedTable()
    {
        StringAssert.Contains(ReadSource("Navigator.Platform", "Icons", "FreedesktopIcons.cs"), "OsCommandIcons.FreedesktopNames(command)");
        StringAssert.Contains(ReadSource("Navigator.Platform", "Icons", "MacWorkspaceIcons.cs"), "OsCommandIcons.MacSymbol(command)");
        StringAssert.Contains(ReadSource("Navigator.App", "Controls", "OsGlyphs.cs"), "OsCommandIcons.WindowsGlyph(command)");
    }

    [TestMethod]
    public void MenuIcons_AskTheOsFirst()
    {
        StringAssert.Contains(ReadSource("Navigator.App", "Controls", "MenuIcon.cs"), "OsGlyph = kind");
        StringAssert.Contains(ReadSource("Navigator.App", "Controls", "IconView.cs"), "OsGlyphs.HasSystemPicture(command)");
        // Application / file-type pictures and colored tags in the item menu keep their own icon.
        StringAssert.Contains(ReadSource("Navigator.App", "Views", "PaneMenuView.cs"), "entry.SystemIcon is null && entry.Tint is null");
    }

    [TestMethod]
    public void MenuRows_AreBuiltThroughMenuIcon()
    {
        // Only the address bar's location list builds its own icon: those are colored folder and drive pictures.
        var direct = new Regex(@"Icon\s*=\s*new\s+(Controls\.)?IconView\b");
        var root = Path.Combine(RepositoryRoot(), "src", "Navigator.App");
        foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            var source = File.ReadAllText(file);
            foreach (Match match in direct.Matches(source))
            {
                var rest = source.Substring(match.Index, Math.Min(80, source.Length - match.Index));
                Assert.IsTrue(rest.Contains("child.IconKey", StringComparison.Ordinal), $"{Path.GetFileName(file)}: {rest}");
            }
        }
    }

    private static string ReadSource(params string[] path)
        => File.ReadAllText(Path.Combine([RepositoryRoot(), "src", .. path]));

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Navigator.slnx")))
                return directory.FullName;
        }

        throw new InvalidOperationException("Repository root not found.");
    }
}
