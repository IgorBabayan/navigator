using System.Xml.Linq;

namespace Navigator.UnitTests;

/// <summary>
/// The toolbar Layout flyout sizes to its content (no Fluent width cap, no scroll bars), and the app's scroll bars
/// keep the Windows 11 look on top of Fluent's template: thin bar, pill thumb, rounded track, solid arrows.
/// </summary>
[TestClass]
public sealed class ScrollBarAndFlyoutThemeTests
{
    private static readonly XNamespace Avalonia = "https://github.com/avaloniaui";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [TestMethod]
    public void LayoutFlyout_UsesContentSizedPresenter()
    {
        var flyout = AppXaml("Views", "MainWindow.axaml").Descendants(Avalonia + "Flyout")
            .Single(f => f.Descendants().Any(d => d.Name.LocalName == "LayoutFlyoutView"));

        Assert.AreEqual("fitContent", (string?)flyout.Attribute("FlyoutPresenterClasses"));
    }

    [TestMethod]
    public void LayoutFlyoutView_HasNoFixedWidth()
    {
        // A fixed width plus the margin is what overflowed Fluent's 456px cap and produced the scroll bars.
        var root = AppXaml("Views", "LayoutFlyoutView.axaml").Root!.Elements(Avalonia + "StackPanel").Single();

        Assert.IsNull(root.Attribute("Width"));
    }

    [TestMethod]
    public void FitContentPresenter_LiftsSizeCapAndNeverScrollsSideways()
    {
        var setters = Setters("FlyoutPresenter.fitContent");

        Assert.AreEqual("{x:Static sys:Double.PositiveInfinity}", setters["MaxWidth"]);
        Assert.AreEqual("{x:Static sys:Double.PositiveInfinity}", setters["MaxHeight"]);
        Assert.AreEqual("Disabled", setters["ScrollViewer.HorizontalScrollBarVisibility"]);
        Assert.AreEqual("Auto", setters["ScrollViewer.VerticalScrollBarVisibility"]);
    }

    [TestMethod]
    public void ScrollBarThumb_IsSixPixelPill()
    {
        var vertical = Setters("ScrollBar:vertical /template/ Thumb");
        var horizontal = Setters("ScrollBar:horizontal /template/ Thumb");

        Assert.AreEqual("6", vertical["Width"]);
        Assert.AreEqual("Center", vertical["HorizontalAlignment"]);
        Assert.AreEqual("3", vertical["CornerRadius"]);
        Assert.AreEqual("6", horizontal["Height"]);
        Assert.AreEqual("Center", horizontal["VerticalAlignment"]);
        Assert.AreEqual("3", horizontal["CornerRadius"]);
    }

    [TestMethod]
    public void ScrollBarTrack_IsRounded()
    {
        var track = Setters("ScrollBar /template/ Rectangle#TrackRect");

        Assert.AreEqual("6", track["RadiusX"]);
        Assert.AreEqual("6", track["RadiusY"]);
    }

    [TestMethod]
    public void ScrollBarArrows_AreSolidTriangles()
    {
        foreach (var orientation in new[] { "vertical", "horizontal" })
        {
            foreach (var button in new[] { "PART_LineUpButton", "PART_LineDownButton" })
            {
                var data = Setters($"ScrollBar:{orientation} /template/ RepeatButton#{button} PathIcon")["Data"];
                StringAssert.EndsWith(data, "Z", $"{orientation} {button} arrow must be a closed (filled) shape");
            }
        }
    }

    [TestMethod]
    public void ScrollBarGeometryTokens_AreThin()
    {
        var tokens = AppXaml("Theme", "Tokens.axaml").Root!;

        Assert.AreEqual("12", Keyed(tokens, "ScrollBarSize").Value);
        Assert.AreEqual("scaleX(0.3333)", Keyed(tokens, "VerticalSmallScrollThumbScaleTransform").Value);
        Assert.AreEqual("scaleY(0.3333)", Keyed(tokens, "HorizontalSmallScrollThumbScaleTransform").Value);
        Assert.AreEqual("Transparent", (string?)Keyed(tokens, "ScrollBarButtonBackgroundPointerOver").Attribute("Color"));
        Assert.AreEqual("Transparent", (string?)Keyed(tokens, "ScrollBarButtonBackgroundPressed").Attribute("Color"));
    }

    [TestMethod]
    public void ScrollBarColors_ExistInEveryPalette()
    {
        string[] keys =
        [
            "ScrollBarThumbBackgroundColor", "ScrollBarPanningThumbBackground", "ScrollBarThumbFillPointerOver",
            "ScrollBarThumbFillPressed", "ScrollBarTrackFill", "ScrollBarTrackFillPointerOver",
            "ScrollBarButtonArrowForeground", "ScrollBarButtonArrowForegroundPointerOver", "ScrollBarButtonArrowForegroundPressed",
        ];
        var themes = AppXaml("Theme", "Tokens.axaml").Descendants(Avalonia + "ResourceDictionary")
            .Where(d => d.Attribute(Xaml + "Key") is not null).ToList();
        Assert.AreEqual(2, themes.Count, "expected the Light and Dark theme dictionaries");
        XElement[] palettes = [.. themes, AppXaml("Theme", "HighContrastDark.axaml").Root!, AppXaml("Theme", "HighContrastLight.axaml").Root!];

        foreach (var palette in palettes)
        {
            foreach (var key in keys)
                Assert.IsNotNull(palette.Elements().FirstOrDefault(e => (string?)e.Attribute(Xaml + "Key") == key), $"{key} missing");
        }
    }

    private static XElement Keyed(XElement dictionary, string key)
        => dictionary.Elements().Single(e => (string?)e.Attribute(Xaml + "Key") == key);

    private static Dictionary<string, string> Setters(string selector)
    {
        var style = AppXaml("Theme", "Controls.axaml").Root!.Elements(Avalonia + "Style")
            .SingleOrDefault(s => (string?)s.Attribute("Selector") == selector);
        Assert.IsNotNull(style, $"style '{selector}' is missing");
        return style.Elements(Avalonia + "Setter").ToDictionary(s => (string)s.Attribute("Property")!, s => (string)s.Attribute("Value")!);
    }

    private static XDocument AppXaml(params string[] path)
        => XDocument.Load(Path.Combine([RepositoryRoot(), "src", "Navigator.App", .. path]));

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
