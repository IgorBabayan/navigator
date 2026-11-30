namespace Navigator.Plugins;

/// <summary>
/// Shows files in the preview pane with a native view of the operating system (plugin API 1.5), such as Windows
/// preview handlers (Outlook messages, Visio drawings, Office documents as they print). The host asks providers only for
/// local files it does not preview itself well (not for pictures, text, audio or video), and never in the Details pane.
/// </summary>
public interface IPreviewProvider
{
    /// <summary>Stable id, unique across plugins.</summary>
    string Id { get; }

    /// <summary>Whether this provider can show <paramref name="path"/>. Called on the UI thread on every selection: answer from a cache.</summary>
    bool CanPreview(string path);

    /// <summary>
    /// Shows the file inside <paramref name="window"/> (a child window the host created for it: an HWND on Windows),
    /// filling <paramref name="width"/> × <paramref name="height"/> physical pixels. Called on the UI thread; do the work
    /// elsewhere and complete when the preview is drawn. Null when the file cannot be shown (the host falls back to its own
    /// preview). The host disposes the result before the window goes away.
    /// </summary>
    Task<IPluginPreview?> OpenAsync(string path, nint window, int width, int height, CancellationToken cancellationToken);
}

/// <summary>A preview shown by an <see cref="IPreviewProvider"/>. Dispose releases it (on any thread).</summary>
public interface IPluginPreview : IDisposable
{
    /// <summary>The host window changed size (physical pixels). Called on the UI thread.</summary>
    void Resize(int width, int height);
}
