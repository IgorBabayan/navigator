using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Navigator.Core.Platform;
using Navigator.Presentation.Localization;

namespace Navigator.Presentation.SettingsPages;

/// <summary>
/// Settings → General → "Applications menu" (Linux): adds, updates or removes Navigator's desktop entry, the way ED
/// Assistant's "Create desktop file" does. File work runs on the thread pool; the UI thread only flips properties.
/// One instance serves every Settings window.
/// </summary>
public sealed class ApplicationMenuViewModel : ObservableObject
{
    private readonly IApplicationMenuEntryService _entry;
    private readonly Localizer _localizer;
    private readonly Func<AppLaunchCommand> _launchCommand;
    private readonly ILogger _logger;
    private bool _isInstalled;
    private string? _error;

    public ApplicationMenuViewModel(IApplicationMenuEntryService entry, Localizer localizer, ILogger<ApplicationMenuViewModel>? logger = null)
        : this(entry, localizer, AppLaunchCommand.Current, logger)
    {
    }

    internal ApplicationMenuViewModel(IApplicationMenuEntryService entry, Localizer localizer, Func<AppLaunchCommand> launchCommand, ILogger? logger = null)
    {
        _entry = entry;
        _localizer = localizer;
        _launchCommand = launchCommand;
        _logger = logger ?? NullLogger.Instance;
        InstallCommand = new AsyncRelayCommand(InstallAsync, () => IsSupported);
        RemoveCommand = new AsyncRelayCommand(RemoveAsync, () => _isInstalled);
        Loaded = IsSupported ? LoadAsync() : Task.CompletedTask;
    }

    public bool IsSupported => _entry.IsSupported;

    /// <summary>Completes once the installed state has been read (tests; the UI just follows the properties).</summary>
    public Task Loaded { get; }

    public bool IsInstalled
    {
        get => _isInstalled;
        private set
        {
            if (!SetProperty(ref _isInstalled, value))
                return;
            OnPropertyChanged(nameof(InstallText));
            OnPropertyChanged(nameof(StatusText));
            RemoveCommand.NotifyCanExecuteChanged();
        }
    }

    public string InstallText => _localizer[_isInstalled ? "Settings.ApplicationMenuUpdate" : "Settings.ApplicationMenuAdd"];

    public string StatusText => _localizer[_isInstalled ? "Settings.ApplicationMenuInstalled" : "Settings.ApplicationMenuMissing"];

    /// <summary>Why the last add or remove failed; null when it worked.</summary>
    public string? Error
    {
        get => _error;
        private set
        {
            if (SetProperty(ref _error, value))
                OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => _error is not null;

    public IAsyncRelayCommand InstallCommand { get; }

    public IAsyncRelayCommand RemoveCommand { get; }

    /// <summary>
    /// After startup: rewrites an installed entry whose program moved (a new AppImage path, a moved portable folder).
    /// Reads one small file when the entry exists, nothing otherwise.
    /// </summary>
    public Task RefreshInBackgroundAsync() => !IsSupported ? Task.CompletedTask : Task.Run(() =>
    {
        try
        {
            if (_entry.Refresh(_launchCommand()) && _logger.IsEnabled(LogLevel.Information))
                _logger.LogInformation("Applications menu entry pointed at the current program");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Applications menu entry could not be refreshed");
        }
    });

    private async Task LoadAsync()
    {
        var installed = await Task.Run(() => _entry.IsInstalled).ConfigureAwait(true);
        IsInstalled = installed;
    }

    private Task InstallAsync() => RunAsync(() =>
    {
        _entry.Install(_launchCommand());
        return true;
    });

    private Task RemoveAsync() => RunAsync(() =>
    {
        _entry.Remove();
        return _entry.IsInstalled;
    });

    private async Task RunAsync(Func<bool> work)
    {
        try
        {
            IsInstalled = await Task.Run(work).ConfigureAwait(true);
            Error = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            _logger.LogWarning(ex, "Applications menu entry could not be changed");
            Error = _localizer.Format("Settings.ApplicationMenuFailed", ex.Message);
            IsInstalled = await Task.Run(() => _entry.IsInstalled).ConfigureAwait(true);
        }
    }
}
