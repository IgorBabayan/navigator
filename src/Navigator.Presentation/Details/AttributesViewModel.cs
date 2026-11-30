using CommunityToolkit.Mvvm.ComponentModel;
using Navigator.Core.IO;
using Navigator.Core.Platform;
using Navigator.Presentation.Localization;

namespace Navigator.Presentation.Details;

/// <summary>
/// Attribute check boxes of the General tab: Read-only and Hidden, and under "Advanced" the archive, indexing,
/// compression and encryption flags (Explorer's Advanced Attributes dialog). Several items show a mixed box where they
/// differ; a click sets the flag on all of them. Changes apply at once, off the UI thread; afterwards the boxes show
/// what the items really have (a failed change turns its box back and shows why). Only what the platform and the
/// volume support is offered.
/// </summary>
public sealed class AttributesViewModel : ObservableObject
{
    private readonly IReadOnlyList<string> _paths;
    private readonly IItemAttributeService _service;
    private readonly Localizer _localizer;
    private readonly CancellationToken _lifetime;
    private EditableAttributes _editable;
    private bool? _readOnly, _hidden, _archive, _indexed, _compressed, _encrypted;
    private bool _isBusy;
    private string? _message;

    public AttributesViewModel(IReadOnlyList<string> paths, IItemAttributeService service, Localizer localizer, CancellationToken lifetime)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _paths = paths;
        _service = service;
        _localizer = localizer;
        _lifetime = lifetime;
    }

    public bool? IsReadOnly { get => _readOnly; set => Request(EditableAttributes.ReadOnly, value); }

    public bool? IsHidden { get => _hidden; set => Request(EditableAttributes.Hidden, value); }

    public bool? IsArchive { get => _archive; set => Request(EditableAttributes.Archive, value); }

    public bool? IsIndexed { get => _indexed; set => Request(EditableAttributes.Indexed, value); }

    public bool? IsCompressed { get => _compressed; set => Request(EditableAttributes.Compressed, value); }

    public bool? IsEncrypted { get => _encrypted; set => Request(EditableAttributes.Encrypted, value); }

    public bool CanReadOnly => Can(EditableAttributes.ReadOnly);

    public bool CanHidden => Can(EditableAttributes.Hidden);

    public bool CanArchive => Can(EditableAttributes.Archive);

    public bool CanIndexed => Can(EditableAttributes.Indexed);

    public bool CanCompress => Can(EditableAttributes.Compressed);

    public bool CanEncrypt => Can(EditableAttributes.Encrypted);

    /// <summary>Anything to show at all.</summary>
    public bool HasAny => _editable != EditableAttributes.None;

    /// <summary>The "Advanced" group (archive, indexing, compression, encryption) has something to show.</summary>
    public bool HasAdvanced => Can(EditableAttributes.Archive | EditableAttributes.Indexed | EditableAttributes.Compressed | EditableAttributes.Encrypted);

    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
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

    /// <summary>Reads the items' attributes and what may be edited (everything offered must be editable for every item).</summary>
    public async Task LoadAsync()
    {
        var (editable, attributes) = await Task.Run(() =>
        {
            var shared = (EditableAttributes)~0;
            var values = new List<FileAttributes>(_paths.Count);
            foreach (var path in _paths)
            {
                _lifetime.ThrowIfCancellationRequested();
                shared &= _service.GetEditable(path);
                values.Add(File.GetAttributes(path));
            }

            return (_paths.Count == 0 ? EditableAttributes.None : shared, values);
        }, _lifetime).ConfigureAwait(true);

        _editable = editable;
        Show(attributes);
        OnPropertyChanged(string.Empty);
    }

    private bool Can(EditableAttributes flags) => (_editable & flags) != 0;

    private void Show(IReadOnlyList<FileAttributes> attributes)
    {
        _readOnly = ItemAttributes.Common(attributes, FileAttributes.ReadOnly);
        _hidden = ItemAttributes.Common(attributes, FileAttributes.Hidden);
        _archive = ItemAttributes.Common(attributes, FileAttributes.Archive);
        _indexed = ItemAttributes.Common(attributes, FileAttributes.NotContentIndexed) is { } notIndexed ? !notIndexed : null;
        _compressed = ItemAttributes.Common(attributes, FileAttributes.Compressed);
        _encrypted = ItemAttributes.Common(attributes, FileAttributes.Encrypted);
        foreach (var name in (string[])[nameof(IsReadOnly), nameof(IsHidden), nameof(IsArchive), nameof(IsIndexed), nameof(IsCompressed), nameof(IsEncrypted)])
            OnPropertyChanged(name);
    }

    /// <summary>A box was clicked: a mixed box turns on (as Explorer's do); nothing happens while a change is running.</summary>
    private void Request(EditableAttributes flag, bool? value)
    {
        if (_isBusy || !Can(flag))
            return;
        _ = ApplyAsync(flag, value ?? true);
    }

    internal async Task ApplyAsync(EditableAttributes flag, bool on)
    {
        IsBusy = true;
        Message = null;
        try
        {
            await Task.Run(() => ApplyAllAsync(flag, on), _lifetime).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException or NotSupportedException or InvalidOperationException)
        {
            Message = _localizer.Format("Attributes.ChangeFailed", ex.Message);
        }
        finally
        {
            IsBusy = false;
        }

        // Show what the items really have now (also turns a failed box back).
        try
        {
            var attributes = await Task.Run(() => _paths.Select(File.GetAttributes).ToList(), _lifetime).ConfigureAwait(true);
            Show(attributes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
        }
    }

    private async Task ApplyAllAsync(EditableAttributes flag, bool on)
    {
        foreach (var path in _paths)
        {
            _lifetime.ThrowIfCancellationRequested();
            switch (flag)
            {
                case EditableAttributes.ReadOnly:
                    Toggle(path, FileAttributes.ReadOnly, on);
                    break;
                case EditableAttributes.Hidden:
                    Toggle(path, FileAttributes.Hidden, on);
                    break;
                case EditableAttributes.Archive:
                    Toggle(path, FileAttributes.Archive, on);
                    break;
                case EditableAttributes.Indexed:
                    Toggle(path, FileAttributes.NotContentIndexed, !on);
                    break;
                case EditableAttributes.Compressed:
                    // NTFS cannot compress an encrypted item: as in Explorer, choosing one clears the other first.
                    if (on && (File.GetAttributes(path) & FileAttributes.Encrypted) != 0)
                        await _service.SetEncryptedAsync(path, false, _lifetime).ConfigureAwait(false);
                    await _service.SetCompressedAsync(path, on, _lifetime).ConfigureAwait(false);
                    break;
                case EditableAttributes.Encrypted:
                    if (on && (File.GetAttributes(path) & FileAttributes.Compressed) != 0)
                        await _service.SetCompressedAsync(path, false, _lifetime).ConfigureAwait(false);
                    await _service.SetEncryptedAsync(path, on, _lifetime).ConfigureAwait(false);
                    break;
            }
        }
    }

    private static void Toggle(string path, FileAttributes flag, bool on)
        => ItemAttributes.Change(path, on ? flag : 0, on ? 0 : flag);
}
