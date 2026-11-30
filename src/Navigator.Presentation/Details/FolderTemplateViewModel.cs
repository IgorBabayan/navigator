using CommunityToolkit.Mvvm.ComponentModel;
using Navigator.Core.IO;
using Navigator.Core.Settings;
using Navigator.Presentation.Localization;
using Navigator.Presentation.Settings;

namespace Navigator.Presentation.Details;

/// <summary>One choice of "Optimize this folder for".</summary>
public sealed record FolderTemplateChoice(FolderTemplate Template, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// Properties → Customize → "Optimize this folder for": the folder opens in the template's view (Pictures and Videos as
/// large icons, Documents and Music as details) unless a view was saved for it. Changes are stored at once.
/// </summary>
public sealed class FolderTemplateViewModel : ObservableObject
{
    private readonly string _folder;
    private readonly IFolderTemplateStore _store;
    private FolderTemplateChoice _selected;
    private bool _includeSubfolders;

    public FolderTemplateViewModel(string folder, IFolderTemplateStore store, Localizer localizer)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(localizer);
        _folder = PathUtil.TrimTrailingSeparator(folder);
        _store = store;
        Choices = [.. Enum.GetValues<FolderTemplate>().Select(t => new FolderTemplateChoice(t, localizer["FolderTemplate." + t]))];
        var current = store.Get(_folder);
        _selected = Choices.First(c => c.Template == (current?.Template ?? FolderTemplate.General));
        _includeSubfolders = current?.IncludeSubfolders ?? false;
    }

    public IReadOnlyList<FolderTemplateChoice> Choices { get; }

    public FolderTemplateChoice Selected
    {
        get => _selected;
        set
        {
            if (value is not null && SetProperty(ref _selected, value))
                Save();
        }
    }

    /// <summary>"Also apply this template to all subfolders".</summary>
    public bool IncludeSubfolders
    {
        get => _includeSubfolders;
        set
        {
            if (SetProperty(ref _includeSubfolders, value))
                Save();
        }
    }

    private void Save() => _store.Set(_folder, _selected.Template, _includeSubfolders);
}

/// <summary>Folder templates kept in Settings → Files and folders (they travel with exported settings).</summary>
public sealed class SettingsFolderTemplateStore(SettingsService settings) : IFolderTemplateStore
{
    public FolderTemplateSetting? Get(string folder)
        => settings.Current.FilesAndFolders.FolderTemplates.TryGetValue(PathUtil.TrimTrailingSeparator(folder), out var setting) ? setting : null;

    public void Set(string folder, FolderTemplate template, bool includeSubfolders)
    {
        var key = PathUtil.TrimTrailingSeparator(folder);
        settings.Update("folderTemplates", s =>
        {
            if (template == FolderTemplate.General && !includeSubfolders)
                s.FilesAndFolders.FolderTemplates.Remove(key);
            else if (s.FilesAndFolders.FolderTemplates.Count < FolderTemplates.MaxEntries || s.FilesAndFolders.FolderTemplates.ContainsKey(key))
                s.FilesAndFolders.FolderTemplates[key] = new FolderTemplateSetting { Template = template, IncludeSubfolders = includeSubfolders };
        });
    }
}
