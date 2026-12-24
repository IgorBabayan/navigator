using System.Text.RegularExpressions;
using Navigator.Core.Platform;
using Navigator.Presentation.Icons;

namespace Navigator.UnitTests;

[TestClass]
public sealed class IconLibraryTests
{
    /// <summary>
    /// Where the sources name an icon: XAML and object-initializer properties, and the calls that take a key by position.
    /// </summary>
    private static readonly Regex[] Usages =
    [
        new(@"\b(?:Kind|Glyph|IconKey|StatusIconKey)\s*=\s*""(\w+)"""),
        new(@"\bIconKey\s*=>\s*""(\w+)"""),
        new(@"\bMenuIcon\.Create\(""(\w+)""\)"),
        new(@"\bnew Plugin(?:Badge|NameIcon)\(""(\w+)"""),
        new(@"\btext\[""[\w.]+""\],\s*""(\w+)"""),
        new(@"\blocalizer\[""Settings\.\w+""\],\s*""(\w+)"""),
        new(@"\(""Command\.\w+"",\s*""(\w+)""\)"),
    ];

    [TestMethod]
    public void EveryIconTheSourcesName_IsInTheLibrary()
    {
        var checkedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var folder in new[] { "src", "plugins" })
        {
            var root = Path.Combine(RepositoryRoot(), folder);
            foreach (var file in Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories))
            {
                if (Path.GetExtension(file) is not (".cs" or ".axaml") || IsBuildOutput(Path.GetRelativePath(root, file)))
                    continue;
                foreach (Match match in Usages.SelectMany(usage => usage.Matches(File.ReadAllText(file))))
                {
                    var key = match.Groups[1].Value;
                    if (!char.IsAsciiLetterUpper(key[0]))
                        continue; // "plugin": the kind of a package, not an icon
                    checkedKeys.Add(key);
                    Assert.IsNotNull(IconLibrary.Find(key), $"{Path.GetFileName(file)} uses the icon \"{key}\"");
                }
            }
        }

        Assert.IsTrue(checkedKeys.Count > 80, $"only {checkedKeys.Count} icon names found: the patterns no longer match the sources");
    }

    [TestMethod]
    [DataRow("Folder")]
    [DataRow("File")]
    [DataRow("Pdf")]
    [DataRow("Archive")]
    [DataRow("Drive")]
    [DataRow("DriveOptical")]
    [DataRow("DevicePhone")]
    [DataRow("DeviceCamera")]
    [DataRow("ServerSsh")]
    [DataRow("ServerFtp")]
    [DataRow("CloudGoogleDrive")]
    [DataRow("CloudOneDrive")]
    public void FileTypesAndDrives_AreColored(string key)
        => StringAssert.Matches(IconLibrary.Find(key)?.Color, new Regex("^#[0-9A-F]{6}$"));

    [TestMethod]
    [DataRow("Printer")]
    [DataRow("Wallpaper")]
    [DataRow("RotateLeft")]
    [DataRow("RotateRight")]
    [DataRow("Compress")]
    [DataRow("SendTo")]
    [DataRow("Share")]
    [DataRow("Tag")]
    public void MenuCommands_TakeTheTextColor_OnTheMenuGrid(string key)
    {
        Assert.IsNotNull(IconLibrary.Find(key));
        Assert.IsNull(IconLibrary.Find(key)!.Value.Color);
        Assert.IsTrue(IconLibrary.Find(key)!.Value.Grid is 16 or 20);
    }

    [TestMethod]
    [DataRow("Ubuntu")]
    [DataRow("Debian")]
    [DataRow("Fedora")]
    [DataRow("Arch")]
    [DataRow("Linux")]
    [DataRow("MicrosoftOnedrive")]
    [DataRow("GoogleDrive")]
    [DataRow("Dropbox")]
    [DataRow("AppleIcloud")]
    [DataRow("Git")]
    [DataRow("SourceBranch")]
    [DataRow("Sync")]
    [DataRow("CloudSync")]
    public void NamesInstalledPluginsUse_StillDraw(string key) => Assert.IsNotNull(IconLibrary.Find(key));

    [TestMethod]
    public void OsCommands_HaveAFallback()
    {
        // "New" and "Layout" are toolbar buttons that name their fallback separately (Kind="Add", Kind="LayoutDetails").
        foreach (var key in OsCommandIcons.Keys.Except(["New", "Layout"]))
            Assert.IsNotNull(IconLibrary.Find(key), key);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(null)]
    [DataRow("folder")]
    [DataRow("NoSuchIcon")]
    public void UnknownKeys_HaveNoIcon(string? key) => Assert.IsNull(IconLibrary.Find(key));

    [TestMethod]
    public void EveryShape_IsPathDataOnAKnownGrid()
    {
        var keys = Regex.Matches(File.ReadAllText(LibraryPath()), @"""(\w+)""(?= or | => new\()").Select(m => m.Groups[1].Value).ToList();
        Assert.IsTrue(keys.Count > 150);
        foreach (var key in keys)
        {
            var shape = IconLibrary.Find(key)!.Value;
            Assert.IsTrue(shape.Grid is 16 or 20 or 24, key);
            StringAssert.Matches(shape.Path, new Regex(@"^M[MmLlHhVvCcSsQqTtAaZz0-9 ,.\-]+$"), key);
        }
    }

    [TestMethod]
    public void App_HasNoIconPackage()
    {
        var root = RepositoryRoot();
        Assert.IsFalse(File.ReadAllText(Path.Combine(root, "Directory.Packages.props")).Contains("Material.Icons", StringComparison.Ordinal));
        Assert.IsFalse(File.ReadAllText(Path.Combine(root, "src", "Navigator.App", "App.axaml")).Contains("MaterialIcon", StringComparison.Ordinal));
    }

    [TestMethod]
    public void IconSets_ShipTheirLicenses()
    {
        var folder = Path.Combine(RepositoryRoot(), "licenses");
        StringAssert.Contains(File.ReadAllText(Path.Combine(folder, "FluentUISystemIcons-MIT.txt")), "Microsoft Corporation");
        StringAssert.Contains(File.ReadAllText(Path.Combine(folder, "MaterialDesignIcons-Apache-2.0.txt")), "Apache License");
    }

    private static bool IsBuildOutput(string relativePath)
        => relativePath.Split(Path.DirectorySeparatorChar) is var parts && (parts.Contains("bin") || parts.Contains("obj"));

    private static string LibraryPath() => Path.Combine(RepositoryRoot(), "src", "Navigator.Presentation", "Icons", "IconLibrary.cs");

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
