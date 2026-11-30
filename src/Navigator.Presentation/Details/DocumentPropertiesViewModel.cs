using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Navigator.Core.Documents;
using Navigator.Core.IO;
using Navigator.Presentation.Localization;
using Navigator.Presentation.Services;

namespace Navigator.Presentation.Details;

/// <summary>
/// The editable part of the Details tab: title, subject, authors, tags, comments and category of an Office document
/// (Save writes them into the file), and "Remove properties and personal information" for documents and photos, either
/// into a copy (the default, as in Explorer) or from the file itself after a confirmation.
/// </summary>
public sealed class DocumentPropertiesViewModel : ObservableObject
{
    private readonly string _path;
    private readonly Localizer _localizer;
    private readonly Func<ConfirmRequest, Task<ConfirmResponse>>? _confirm;
    private readonly CancellationToken _lifetime;
    private EditableDocumentProperties _saved = EditableDocumentProperties.Empty;
    private string _title = string.Empty, _subject = string.Empty, _authors = string.Empty, _tags = string.Empty, _comments = string.Empty, _category = string.Empty;
    private bool _isBusy;
    private string? _message;

    public DocumentPropertiesViewModel(string path, Localizer localizer, Func<ConfirmRequest, Task<ConfirmResponse>>? confirm, CancellationToken lifetime)
    {
        _path = path;
        _localizer = localizer;
        _confirm = confirm;
        _lifetime = lifetime;
        CanEdit = DocumentPropertiesEditor.CanEdit(path);
        CanRemove = PersonalInfoRemover.CanRemove(path);
        SaveCommand = new AsyncRelayCommand(SaveAsync, () => CanEdit && IsDirty && !IsBusy);
        RemoveToCopyCommand = new AsyncRelayCommand(() => RemoveAsync(inPlace: false), () => CanRemove && !IsBusy);
        RemoveFromFileCommand = new AsyncRelayCommand(() => RemoveAsync(inPlace: true), () => CanRemove && !IsBusy && _confirm is not null);
    }

    /// <summary>Raised after the file itself changed, so the read-only sections can be read again.</summary>
    public event EventHandler? FileChanged;

    public bool CanEdit { get; }

    public bool CanRemove { get; }

    public bool HasAnything => CanEdit || CanRemove;

    public string Title { get => _title; set => Edit(ref _title, value); }

    public string Subject { get => _subject; set => Edit(ref _subject, value); }

    public string Authors { get => _authors; set => Edit(ref _authors, value); }

    public string Tags { get => _tags; set => Edit(ref _tags, value); }

    public string Comments { get => _comments; set => Edit(ref _comments, value); }

    public string Category { get => _category; set => Edit(ref _category, value); }

    public bool IsDirty => Current != _saved;

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
                RaiseCommands();
        }
    }

    public string? Message
    {
        get => _message;
        private set
        {
            if (SetProperty(ref _message, value))
                OnPropertyChanged(nameof(HasMessage));
        }
    }

    public bool HasMessage => !string.IsNullOrEmpty(_message);

    public IAsyncRelayCommand SaveCommand { get; }

    /// <summary>"Create a copy with all possible properties removed".</summary>
    public IAsyncRelayCommand RemoveToCopyCommand { get; }

    /// <summary>Removes the properties from the file itself (asks first).</summary>
    public IAsyncRelayCommand RemoveFromFileCommand { get; }

    private EditableDocumentProperties Current => new(_title, _subject, _authors, _tags, _comments, _category);

    public async Task LoadAsync()
    {
        if (!CanEdit)
            return;
        try
        {
            Show(await Task.Run(() => DocumentPropertiesEditor.Read(_path), _lifetime).ConfigureAwait(true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Xml.XmlException)
        {
            Message = ex.Message;
        }
    }

    private void Show(EditableDocumentProperties values)
    {
        _saved = values;
        (_title, _subject, _authors, _tags, _comments, _category) = (values.Title, values.Subject, values.Authors, values.Tags, values.Comments, values.Category);
        OnPropertyChanged(string.Empty);
        RaiseCommands();
    }

    private void Edit(ref string field, string? value)
    {
        if (SetProperty(ref field, value ?? string.Empty))
        {
            OnPropertyChanged(nameof(IsDirty));
            SaveCommand.NotifyCanExecuteChanged();
        }
    }

    private async Task SaveAsync()
    {
        var values = Current;
        IsBusy = true;
        Message = null;
        try
        {
            await Task.Run(() => DocumentPropertiesEditor.Write(_path, values), _lifetime).ConfigureAwait(true);
            Show(values);
            Message = _localizer["DocumentProperties.Saved"];
            FileChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Xml.XmlException)
        {
            Message = _localizer.Format("DocumentProperties.SaveFailed", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RemoveAsync(bool inPlace)
    {
        if (inPlace)
        {
            if (_confirm is null)
                return;
            var answer = await _confirm(new ConfirmRequest(_localizer["DocumentProperties.RemoveTitle"],
                _localizer.Format("DocumentProperties.RemoveConfirm", Path.GetFileName(_path)), _localizer["DocumentProperties.RemoveFromFile"],
                IsDestructive: true)).ConfigureAwait(true);
            if (answer.Result != DialogResult.Primary)
                return;
        }

        IsBusy = true;
        Message = null;
        try
        {
            var destination = inPlace ? _path : CopyPath(_path, _localizer["Item.CopySuffix"]);
            await Task.Run(() => PersonalInfoRemover.Remove(_path, destination), _lifetime).ConfigureAwait(true);
            Message = inPlace
                ? _localizer["DocumentProperties.Removed"]
                : _localizer.Format("DocumentProperties.CopyCreated", Path.GetFileName(destination));
            if (inPlace)
            {
                await LoadAsync().ConfigureAwait(true);
                FileChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException or System.Xml.XmlException)
        {
            Message = _localizer.Format("DocumentProperties.RemoveFailed", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>"photo - Copy.jpg" next to the original ("photo - Copy (2).jpg" when taken).</summary>
    internal static string CopyPath(string path, string copySuffix)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        return Path.Combine(directory, PathUtil.GetCopyName(directory, Path.GetFileName(path), isDirectory: false, copySuffix, p => File.Exists(p) || Directory.Exists(p)));
    }

    private void RaiseCommands()
    {
        SaveCommand.NotifyCanExecuteChanged();
        RemoveToCopyCommand.NotifyCanExecuteChanged();
        RemoveFromFileCommand.NotifyCanExecuteChanged();
    }
}
