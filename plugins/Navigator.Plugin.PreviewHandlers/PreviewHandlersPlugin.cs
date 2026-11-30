using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;
using Navigator.Plugins;

namespace Navigator.Plugin.PreviewHandlers;

/// <summary>Windows preview handlers in the preview pane. Initialization only registers the provider and the settings page.</summary>
public sealed class PreviewHandlersPlugin : INavigatorPlugin, IDisposable
{
    internal const string EnabledPreference = "enabled";

    private PreviewHandlerProvider? _provider;

    public void Initialize(IPluginContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!OperatingSystem.IsWindows())
            return;
        var text = new PluginStrings(typeof(PreviewHandlersPlugin).Assembly, () => context.Language);
        var preferences = new PluginPreferences(() => context.DataDirectory);
        var registry = new PreviewHandlerRegistry();
        _provider = new PreviewHandlerProvider(registry, preferences, context.Log);
        context.AddPreviewProvider(_provider);
        context.SetSettingsPage(new PreviewHandlerSettings(preferences, text));
    }

    public void Dispose()
    {
        if (OperatingSystem.IsWindows())
            _provider?.Dispose();
    }
}

/// <summary>Where Windows records the preview handler of a file type (registry key paths under HKEY_CLASSES_ROOT).</summary>
internal static class PreviewHandlerKeys
{
    /// <summary>The shell extension slot of preview handlers: IPreviewHandler's interface id.</summary>
    public const string Slot = "{8895b1c6-b41f-4c1c-a562-0d564250836f}";

    /// <summary>The keys to look at, most specific first: the extension, its system association, its ProgID, its perceived type.</summary>
    public static IReadOnlyList<string> Candidates(string extension, string? progId, string? perceivedType)
    {
        ArgumentException.ThrowIfNullOrEmpty(extension);
        var keys = new List<string>(4)
        {
            $@"{extension}\ShellEx\{Slot}",
            $@"SystemFileAssociations\{extension}\ShellEx\{Slot}",
        };
        if (!string.IsNullOrWhiteSpace(progId))
            keys.Add($@"{progId}\ShellEx\{Slot}");
        if (!string.IsNullOrWhiteSpace(perceivedType))
            keys.Add($@"SystemFileAssociations\{perceivedType}\ShellEx\{Slot}");
        return keys;
    }
}

/// <summary>
/// The registered preview handler of each file type, read from the registry once per extension. Only handlers Windows
/// lists as approved (HKLM\…\PreviewHandlers) are used, as Explorer does.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class PreviewHandlerRegistry
{
    private const string ApprovedKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\PreviewHandlers";

    private readonly ConcurrentDictionary<string, Guid?> _byExtension = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lazy<HashSet<Guid>> _approved = new(ReadApproved);

    public Guid? Find(string extension)
        => string.IsNullOrEmpty(extension) ? null : _byExtension.GetOrAdd(extension, Lookup);

    private Guid? Lookup(string extension)
    {
        try
        {
            using var type = Registry.ClassesRoot.OpenSubKey(extension);
            var progId = type?.GetValue(null) as string;
            var perceived = type?.GetValue("PerceivedType") as string;
            foreach (var path in PreviewHandlerKeys.Candidates(extension, progId, perceived))
            {
                using var key = Registry.ClassesRoot.OpenSubKey(path);
                if (key?.GetValue(null) is string text && Guid.TryParse(text, out var handler) && _approved.Value.Contains(handler))
                    return handler;
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
        }

        return null;
    }

    private static HashSet<Guid> ReadApproved()
    {
        var approved = new HashSet<Guid>();
        foreach (var hive in (RegistryKey[])[Registry.LocalMachine, Registry.CurrentUser])
        {
            try
            {
                using var key = hive.OpenSubKey(ApprovedKey);
                foreach (var name in key?.GetValueNames() ?? [])
                {
                    if (Guid.TryParse(name, out var handler))
                        approved.Add(handler);
                }
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
            }
        }

        return approved;
    }
}

/// <summary>
/// Opens previews through the handlers. Every handler call happens on one STA thread with a message loop (preview
/// handlers are apartment objects that draw through window messages); handlers live in Windows' preview host process.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class PreviewHandlerProvider(PreviewHandlerRegistry registry, PluginPreferences preferences, IPluginLog log) : IPreviewProvider, IDisposable
{
    private readonly Lazy<StaWorker> _worker = new(() => new StaWorker());

    public string Id => "preview-handlers";

    public bool CanPreview(string path)
        => preferences.GetBool(PreviewHandlersPlugin.EnabledPreference, true) && registry.Find(Path.GetExtension(path)) is not null;

    public Task<IPluginPreview?> OpenAsync(string path, nint window, int width, int height, CancellationToken cancellationToken)
    {
        if (registry.Find(Path.GetExtension(path)) is not { } handler)
            return Task.FromResult<IPluginPreview?>(null);
        var worker = _worker.Value;
        return worker.RunAsync<IPluginPreview?>(() =>
        {
            if (cancellationToken.IsCancellationRequested)
                return null;
            var preview = HandlerPreview.Open(handler, path, window, width, height, worker);
            if (preview is null)
                log.Info($"The preview handler {handler:B} could not show a {Path.GetExtension(path)} file.");
            return preview;
        });
    }

    public void Dispose()
    {
        if (_worker.IsValueCreated)
            _worker.Value.Dispose();
    }
}

/// <summary>One preview: the handler object, used and released on the worker only.</summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class HandlerPreview : IPluginPreview
{
    private const uint LocalServer = 4;          // CLSCTX_LOCAL_SERVER: the handler's host process, as Explorer runs it
    private const uint ReadMode = 0;             // STGM_READ
    private const uint ReadSharing = 0x40;       // STGM_SHARE_DENY_NONE

    private static readonly Guid PreviewHandlerInterface = new("8895B1C6-B41F-4C1C-A562-0D564250836F");
    private static readonly Guid InitializeWithStream = new("B824B49D-22AC-4161-AC8A-9916E8FA3F7F");
    private static readonly Guid InitializeWithFile = new("B7D14566-0509-4CCE-A71F-0A554233BD9B");
    private static readonly Guid InitializeWithItem = new("7F73BE3F-FB79-493C-A6C7-7EE14E245841");
    private static readonly Guid ShellItemInterface = new("43826D1E-E718-42EE-BC55-A1E261C37BFE");

    private readonly StaWorker _worker;
    private nint _handler;

    private HandlerPreview(nint handler, StaWorker worker)
    {
        _handler = handler;
        _worker = worker;
    }

    /// <summary>Creates, initializes and draws the handler (on the worker). Null when any step fails.</summary>
    public static HandlerPreview? Open(Guid handlerClass, string path, nint window, int width, int height, StaWorker worker)
    {
        nint handler = 0;
        var interfaceId = PreviewHandlerInterface;
        if (CoCreateInstance(&handlerClass, 0, LocalServer, &interfaceId, &handler) < 0 || handler == 0)
            return null;
        try
        {
            if (!Initialize(handler, path))
                return null;
            var bounds = new Rect { Right = width, Bottom = height };
            var table = *(nint**)handler;
            if (((delegate* unmanaged[Stdcall]<nint, nint, Rect*, int>)table[3])(handler, window, &bounds) < 0
                || ((delegate* unmanaged[Stdcall]<nint, int>)table[5])(handler) < 0)
            {
                _ = ((delegate* unmanaged[Stdcall]<nint, int>)table[6])(handler); // Unload
                return null;
            }

            var preview = new HandlerPreview(handler, worker);
            handler = 0;
            return preview;
        }
        finally
        {
            Release(handler);
        }
    }

    public void Resize(int width, int height)
        => _worker.Post(() =>
        {
            if (_handler == 0)
                return;
            var bounds = new Rect { Right = Math.Max(1, width), Bottom = Math.Max(1, height) };
            _ = ((delegate* unmanaged[Stdcall]<nint, Rect*, int>)(*(nint**)_handler)[4])(_handler, &bounds);
        });

    public void Dispose()
        => _worker.Post(() =>
        {
            if (_handler == 0)
                return;
            _ = ((delegate* unmanaged[Stdcall]<nint, int>)(*(nint**)_handler)[6])(_handler); // Unload
            Release(_handler);
            _handler = 0;
        });

    /// <summary>Hands the file to the handler the way it asks for it: a stream (preferred, as Explorer does), a path or a shell item.</summary>
    private static bool Initialize(nint handler, string path)
    {
        if (QueryInterface(handler, InitializeWithStream) is var withStream and not 0)
        {
            try
            {
                nint stream = 0;
                if (SHCreateStreamOnFileEx(path, ReadMode | ReadSharing, 0, 0, 0, &stream) >= 0)
                {
                    try
                    {
                        return ((delegate* unmanaged[Stdcall]<nint, nint, uint, int>)(*(nint**)withStream)[3])(withStream, stream, ReadMode) >= 0;
                    }
                    finally
                    {
                        Release(stream);
                    }
                }
            }
            finally
            {
                Release(withStream);
            }
        }

        if (QueryInterface(handler, InitializeWithFile) is var withFile and not 0)
        {
            try
            {
                fixed (char* text = path)
                    return ((delegate* unmanaged[Stdcall]<nint, char*, uint, int>)(*(nint**)withFile)[3])(withFile, text, ReadMode) >= 0;
            }
            finally
            {
                Release(withFile);
            }
        }

        if (QueryInterface(handler, InitializeWithItem) is var withItem and not 0)
        {
            try
            {
                nint item = 0;
                var itemId = ShellItemInterface;
                if (SHCreateItemFromParsingName(path, 0, &itemId, &item) < 0)
                    return false;
                try
                {
                    return ((delegate* unmanaged[Stdcall]<nint, nint, uint, int>)(*(nint**)withItem)[3])(withItem, item, ReadMode) >= 0;
                }
                finally
                {
                    Release(item);
                }
            }
            finally
            {
                Release(withItem);
            }
        }

        return false;
    }

    private static nint QueryInterface(nint unknown, Guid interfaceId)
    {
        nint result = 0;
        return ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(nint**)unknown)[0])(unknown, &interfaceId, &result) >= 0 ? result : 0;
    }

    private static void Release(nint unknown)
    {
        if (unknown != 0)
            _ = ((delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)unknown)[2])(unknown);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(Guid* classId, nint outer, uint context, Guid* interfaceId, nint* instance);

    [LibraryImport("shlwapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHCreateStreamOnFileEx(string file, uint mode, uint attributes, int create, nint template, nint* stream);

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHCreateItemFromParsingName(string path, nint bindContext, Guid* interfaceId, nint* item);
}

/// <summary>
/// A single-threaded-apartment thread with a message loop: queued work runs between window messages, so handlers that
/// talk to their windows (or wait on COM calls to their host process) keep working.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class StaWorker : IDisposable
{
    private const uint Infinite = 0xFFFFFFFF;
    private const uint AllInput = 0x04FF;     // QS_ALLINPUT
    private const uint InputAvailable = 0x4;  // MWMO_INPUTAVAILABLE
    private const uint Remove = 1;            // PM_REMOVE

    private readonly ConcurrentQueue<Action> _queue = new();
    private readonly AutoResetEvent _signal = new(false);
    private volatile bool _stopping;

    public StaWorker()
    {
        var thread = new Thread(Loop) { IsBackground = true, Name = "Navigator preview handlers" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    public Task<T> RunAsync<T>(Func<T> work)
    {
        var outcome = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            try
            {
                outcome.TrySetResult(work());
            }
            catch (Exception failure)
            {
                // Boundary of the worker thread: the failure belongs to the caller; the thread keeps serving.
                outcome.TrySetException(failure);
            }
        });
        return outcome.Task;
    }

    public void Post(Action work)
    {
        if (_stopping)
            return;
        _queue.Enqueue(work);
        _signal.Set();
    }

    public void Dispose()
    {
        _stopping = true;
        _signal.Set();
    }

    private void Loop()
    {
        var initialized = OleInitialize(0) >= 0;
        try
        {
            var handle = _signal.SafeWaitHandle.DangerousGetHandle();
            while (true)
            {
                while (_queue.TryDequeue(out var work))
                    work();
                if (_stopping)
                    return;
                var result = MsgWaitForMultipleObjectsEx(1, &handle, Infinite, AllInput, InputAvailable);
                if (result == 1)
                {
                    Message message;
                    while (PeekMessageW(&message, 0, 0, 0, Remove))
                    {
                        _ = TranslateMessage(&message);
                        _ = DispatchMessageW(&message);
                    }
                }
            }
        }
        finally
        {
            if (initialized)
                OleUninitialize();
            _signal.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Id;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public int X;
        public int Y;
        public uint Private;
    }

    [LibraryImport("ole32.dll")]
    private static partial int OleInitialize(nint reserved);

    [LibraryImport("ole32.dll")]
    private static partial void OleUninitialize();

    [LibraryImport("user32.dll")]
    private static partial uint MsgWaitForMultipleObjectsEx(uint count, nint* handles, uint milliseconds, uint wakeMask, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PeekMessageW(Message* message, nint window, uint first, uint last, uint remove);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TranslateMessage(Message* message);

    [LibraryImport("user32.dll")]
    private static partial nint DispatchMessageW(Message* message);
}

/// <summary>Settings → Plugins: switch the previews off.</summary>
[SupportedOSPlatform("windows")]
internal sealed class PreviewHandlerSettings(PluginPreferences preferences, PluginStrings text) : IPluginSettingsPage
{
    public event EventHandler? Changed;

    public IReadOnlyList<PluginSetting> GetSettings()
        =>
        [
            new PluginSetting(PreviewHandlersPlugin.EnabledPreference, PluginSettingKind.Toggle, text["Previews.Settings.Enabled"], text["Previews.Settings.EnabledHint"])
            {
                IsOn = preferences.GetBool(PreviewHandlersPlugin.EnabledPreference, true),
            },
        ];

    public Task ApplyAsync(string settingId, bool? value, CancellationToken cancellationToken)
    {
        if (settingId == PreviewHandlersPlugin.EnabledPreference && value is { } on)
        {
            preferences.SetBool(PreviewHandlersPlugin.EnabledPreference, on);
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return Task.CompletedTask;
    }
}
