using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Navigator.App.Theme;

// The high-contrast palettes are classes so that ThemeService creates them with "new": the XAML compiler links each
// one to its compiled markup. Loading them by "avares://" address needs reflection, which trimming and Native AOT
// cannot follow. Nothing is built until a palette is first used.

/// <summary>Theme/HighContrastDark.axaml.</summary>
public sealed partial class HighContrastDark : ResourceDictionary
{
    public HighContrastDark() => AvaloniaXamlLoader.Load(this);
}

/// <summary>Theme/HighContrastLight.axaml.</summary>
public sealed partial class HighContrastLight : ResourceDictionary
{
    public HighContrastLight() => AvaloniaXamlLoader.Load(this);
}
