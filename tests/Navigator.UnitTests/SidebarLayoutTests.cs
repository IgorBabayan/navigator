using System.Globalization;
using System.Xml.Linq;

namespace Navigator.UnitTests;

/// <summary>
/// Sidebar entries (Home, pinned folders, tags…) line up with the drives, which are drawn by another template with an
/// arrow in front, and that arrow is a bare glyph without a hover background of its own.
/// </summary>
[TestClass]
public sealed class SidebarLayoutTests
{
    private static readonly XNamespace Avalonia = "https://github.com/avaloniaui";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [TestMethod]
    public void Entries_ShareIconCenterAndTextStartWithDrives()
    {
        var entry = Row("vm:SidebarItemViewModel").Elements(Avalonia + "Panel").Single();
        var entryMargin = Thickness(Token(entry));
        var entryIcon = Number(entry, "Width");

        var drive = Row("nav:FolderTreeNode");
        var arrow = Number(drive.Elements(Avalonia + "Panel").Single(), "Width");
        var icon = drive.Elements().Single(e => e.Name.LocalName == "IconView");
        var iconMargin = Thickness((string)icon.Attribute("Margin")!);
        var driveIcon = Number(icon, "Width");

        Assert.AreEqual(arrow + iconMargin[0] + driveIcon / 2, entryMargin[0] + entryIcon / 2, "icon center");
        Assert.AreEqual(arrow + iconMargin[0] + driveIcon + iconMargin[2], entryMargin[0] + entryIcon + entryMargin[2], "text start");
    }

    [TestMethod]
    public void DriveArrow_HasNoBackgroundWhenHoveredOrPressed()
    {
        var button = Row("nav:FolderTreeNode").Elements(Avalonia + "Panel").Single().Elements(Avalonia + "Button").Single();
        CollectionAssert.Contains(((string)button.Attribute("Classes")!).Split(' '), "treechevron");

        var styles = AppXaml("Theme", "Controls.axaml").Descendants(Avalonia + "Style").ToList();
        var bare = styles.FindIndex(s => ((string)s.Attribute("Selector")!).StartsWith("Button.treechevron:pointerover", StringComparison.Ordinal));
        Assert.IsTrue(bare >= 0);
        StringAssert.Contains((string)styles[bare].Attribute("Selector")!, "Button.treechevron:pressed");
        Assert.AreEqual("{DynamicResource Brush.Rest}", (string)styles[bare].Elements(Avalonia + "Setter").Single(s => (string)s.Attribute("Property")! == "Background").Attribute("Value")!);

        // The last matching style wins, so this one must follow the general hover and pressed styles of subtle buttons.
        var general = styles.FindLastIndex(s => ((string)s.Attribute("Selector")!) is var selector
            && (selector.StartsWith("Button.subtle:pointerover", StringComparison.Ordinal) || selector.StartsWith("Button.subtle:pressed", StringComparison.Ordinal)));
        Assert.IsTrue(general >= 0 && bare > general);
    }

    /// <summary>The grid that lays out one row of the template for <paramref name="dataType"/>.</summary>
    private static XElement Row(string dataType)
        => AppXaml("Views", "SidebarView.axaml").Descendants(Avalonia + "DataTemplate").Single(t => (string?)t.Attribute(Xaml + "DataType") == dataType)
            .Element(Avalonia + "Border")!.Element(Avalonia + "Grid")!;

    private static string Token(XElement element)
    {
        var key = ((string)element.Attribute("Margin")!).Replace("{StaticResource ", string.Empty, StringComparison.Ordinal).TrimEnd('}');
        return AppXaml("Theme", "Tokens.axaml").Descendants(Avalonia + "Thickness").Single(t => (string?)t.Attribute(Xaml + "Key") == key).Value;
    }

    private static double Number(XElement element, string attribute) => double.Parse((string)element.Attribute(attribute)!, CultureInfo.InvariantCulture);

    private static double[] Thickness(string value) => [.. value.Split(',').Select(v => double.Parse(v, CultureInfo.InvariantCulture))];

    private static XDocument AppXaml(params string[] path)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Navigator.slnx")))
                return XDocument.Load(Path.Combine([directory.FullName, "src", "Navigator.App", .. path]));
        }

        throw new InvalidOperationException("Repository root not found.");
    }
}
