using System.Windows.Input;
using Navigator.Core.Search;
using Navigator.Presentation.Localization;

namespace Navigator.Presentation.Menus;

/// <summary>The commands behind the search box's filter menu.</summary>
/// <param name="Apply">Sets one filter; the parameter is "key:value" ("kind:folder"), an empty value removes it ("kind:").</param>
/// <param name="ClearFilters">Removes every filter, keeping the words.</param>
/// <param name="Save">Saves the search shown (offered only on search results).</param>
public sealed record SearchFilterCommands(ICommand Apply, ICommand ClearFilters, ICommand Save);

/// <summary>
/// The filter menu of the search box: Kind, Date modified and Size, each a choice list with "Any" first, then "Clear
/// filters" and "Save search". A choice writes Explorer's syntax into the search text (<see cref="SearchSyntax"/>), so
/// what the menu sets can be read, edited, kept in history and saved like anything typed.
/// </summary>
public static class SearchFilterMenu
{
    public static List<MenuEntry> Build(Localizer text, string? searchText, SearchFilterCommands commands, bool canSave)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(commands);

        var kinds = new List<string>(SearchSyntax.Categories.Count + 2) { "folder", "file" };
        kinds.AddRange(SearchSyntax.Categories);
        var hasFilters = SearchSyntax.Parse(searchText, DateTime.Now).HasFilters
            || SearchSyntax.GetFilter(searchText, "kind") is not null;

        return
        [
            Group(text, "kind", "SearchFilter.Kind", "Shape", kinds, searchText, commands.Apply),
            Group(text, "modified", "SearchFilter.Modified", "Calendar", SearchSyntax.DateWords, searchText, commands.Apply),
            Group(text, "size", "SearchFilter.Size", "Ruler", SearchSyntax.SizeBuckets, searchText, commands.Apply),
            MenuEntry.Divider(),
            new MenuEntry
            {
                Label = text["SearchFilter.Clear"],
                Glyph = "FilterRemove",
                Command = commands.ClearFilters,
                IsEnabled = hasFilters,
                Scopes = MenuScope.Anywhere,
            },
            new MenuEntry
            {
                Label = text["Command.SaveSearch"],
                Glyph = "ContentSave",
                Command = commands.Save,
                IsEnabled = canSave,
                Scopes = MenuScope.Anywhere,
                GestureId = "nav.saveSearch",
            },
        ];
    }

    private static MenuEntry Group(Localizer text, string key, string titleKey, string glyph, IReadOnlyList<string> values, string? searchText, ICommand apply)
    {
        var current = SearchSyntax.GetFilter(searchText, key);
        var children = new List<MenuEntry>(values.Count + 1)
        {
            Choice(text["SearchFilter.Any"], key + ":", current is null, apply),
        };
        foreach (var value in values)
            children.Add(Choice(text[$"SearchFilter.{key}.{value}"], key + ":" + value, string.Equals(current, value, StringComparison.OrdinalIgnoreCase), apply));

        return new MenuEntry
        {
            Label = text[titleKey],
            Glyph = glyph,
            Children = children,
            Scopes = MenuScope.Anywhere,
        };
    }

    private static MenuEntry Choice(string label, string parameter, bool chosen, ICommand apply) => new()
    {
        Kind = MenuEntryKind.Radio,
        Label = label,
        Command = apply,
        Parameter = parameter,
        IsChecked = chosen,
        Scopes = MenuScope.Anywhere,
    };
}
