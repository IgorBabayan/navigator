using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Navigator.Plugins;
using Navigator.Presentation.Details;

namespace Navigator.App.Controls;

/// <summary>
/// A native child window inside the preview pane in which a plugin draws its preview (plugin API 1.5): on Windows a
/// preview handler renders an Outlook message, a Visio drawing or an Office document there, as in File Explorer. The
/// window exists only while the control is shown; the plugin's preview is opened when a file is set and released when
/// the file changes or the pane closes. Elsewhere the control shows nothing.
/// </summary>
public sealed class NativePreviewHost : NativeControlHost
{
    public static readonly StyledProperty<NativePreviewRequest?> RequestProperty =
        AvaloniaProperty.Register<NativePreviewHost, NativePreviewRequest?>(nameof(Request));

    private nint _window;
    private IPluginPreview? _preview;
    private CancellationTokenSource? _opening;

    public NativePreviewRequest? Request
    {
        get => GetValue(RequestProperty);
        set => SetValue(RequestProperty, value);
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        if (!OperatingSystem.IsWindows())
            return base.CreateNativeControlCore(parent);
        _window = Navigator.Platform.Shell.NativeChildWindow.Create(parent.Handle);
        if (_window == 0)
            return base.CreateNativeControlCore(parent);
        _ = OpenAsync();
        return new PlatformHandle(_window, "HWND");
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        Close();
        if (OperatingSystem.IsWindows() && _window != 0 && control.Handle == _window)
        {
            Navigator.Platform.Shell.NativeChildWindow.Destroy(_window);
            _window = 0;
            return;
        }

        base.DestroyNativeControlCore(control);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == RequestProperty)
            _ = OpenAsync();
        else if (change.Property == BoundsProperty)
            _preview?.Resize(PixelWidth, PixelHeight);
    }

    private int PixelWidth => Math.Max(1, (int)Math.Round(Bounds.Width * Scaling));

    private int PixelHeight => Math.Max(1, (int)Math.Round(Bounds.Height * Scaling));

    private double Scaling => TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;

    /// <summary>Replaces the shown preview with the requested file's (the previous one is released first).</summary>
    private async Task OpenAsync()
    {
        Close();
        if (_window == 0 || Request is not { } request)
            return;
        var opening = new CancellationTokenSource();
        _opening = opening;
        IPluginPreview? preview = null;
        try
        {
            preview = await request.Provider.OpenAsync(request.Path, _window, PixelWidth, PixelHeight, opening.Token).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            // Nothing is drawn: the pane keeps the file's details.
        }

        if (preview is null)
            return;
        if (!ReferenceEquals(_opening, opening) || opening.IsCancellationRequested || _window == 0)
        {
            preview.Dispose();
            return;
        }

        _preview = preview;
        preview.Resize(PixelWidth, PixelHeight);
    }

    private void Close()
    {
        _opening?.Cancel();
        _opening?.Dispose();
        _opening = null;
        var preview = _preview;
        _preview = null;
        preview?.Dispose();
    }
}
