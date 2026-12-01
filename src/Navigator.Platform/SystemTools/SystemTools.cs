using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Navigator.Core.Platform;

namespace Navigator.Platform.SystemTools;

/// <summary>
/// Windows: the format dialog (SHFormatDrive), Disk Cleanup, Optimize Drives and the BitLocker control panel; printing
/// and pinning to Start through the files' shell verbs, as Explorer's menu does.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed partial class WindowsSystemTools : IDriveTools, IItemVerbs
{
    private const uint FormatDefaultSize = 0xFFFF; // SHFMT_ID_DEFAULT

    private static readonly string System32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
    private static readonly Lazy<bool> HasCleanup = new(() => File.Exists(Path.Combine(System32, "cleanmgr.exe")));
    private static readonly Lazy<bool> HasOptimize = new(() => File.Exists(Path.Combine(System32, "dfrgui.exe")));
    private static readonly Lazy<bool> HasBitLocker = new(() => File.Exists(Path.Combine(System32, "fvecpl.dll")));

    private static char SystemDrive => char.ToUpperInvariant(System32.Length > 0 ? System32[0] : 'C');

    public IReadOnlyList<DriveTool> GetTools(VolumeInfo volume)
        => DriveToolRules.ForWindows(volume, SystemDrive, HasCleanup.Value, HasOptimize.Value, HasBitLocker.Value);

    public Task<bool> RunAsync(VolumeInfo volume, DriveTool tool, nint ownerWindow, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(volume);
        if (DriveToolRules.DriveLetter(volume.RootPath) is not { } letter)
            return Task.FromResult(false);
        return tool switch
        {
            DriveTool.Format => FormatAsync(letter, ownerWindow),
            DriveTool.CleanUp => Task.FromResult(ProcessRunner.Start(Path.Combine(System32, "cleanmgr.exe"), ["/d", letter.ToString()])),
            DriveTool.Optimize => Task.FromResult(ProcessRunner.Start(Path.Combine(System32, "dfrgui.exe"))),
            DriveTool.BitLocker => Task.FromResult(ProcessRunner.Start(Path.Combine(System32, "control.exe"), ["/name", "Microsoft.BitLockerDriveEncryption"])),
            _ => Task.FromResult(false),
        };
    }

    public bool CanPrint(string path) => !Directory.Exists(path) && HasVerb(path, "print");

    public Task<bool> PrintAsync(string path, CancellationToken cancellationToken = default)
        => Task.FromResult(ProcessRunner.StartWithVerb(path, "print", Path.GetDirectoryName(path)));

    public bool CanPinToStart(string path, bool isDirectory) => DriveToolRules.IsPinnableToStart(path, isDirectory);

    public Task<bool> PinToStartAsync(string path, CancellationToken cancellationToken = default)
        => Task.FromResult(ProcessRunner.StartWithVerb(path, "pintostartscreen", Path.GetDirectoryName(path)));

    /// <summary>The format dialog is modal and pumps its own messages: it runs on its own STA thread, owned by the window.</summary>
    private static Task<bool> FormatAsync(char letter, nint ownerWindow)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            // Any result but "failed" (cancelled, no format possible) is the user's answer, not an error to report.
            var result = SHFormatDrive(ownerWindow, (uint)(letter - 'A'), FormatDefaultSize, 0);
            done.TrySetResult(result != 0xFFFFFFFF);
        }) { IsBackground = true, Name = "Format drive" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    /// <summary>
    /// The file type registers the verb (HKCR\&lt;type&gt;\shell\&lt;verb&gt;); read once per type. A failed lookup
    /// only hides the menu entry: it never takes the context menu down with it.
    /// </summary>
    private static bool HasVerb(string path, string verb)
    {
        var extension = Path.GetExtension(path);
        if (extension.Length == 0)
            return false;
        return VerbCache.GetOrAdd((extension.ToLowerInvariant(), verb), static key => QueryVerb(key.Extension, key.Verb));
    }

    private static unsafe bool QueryVerb(string extension, string verb)
    {
        uint length = 0;
        try
        {
            // ASSOCSTR_COMMAND with the verb and no buffer: S_OK/S_FALSE with the required length when the command exists.
            var result = AssocQueryStringW(0x400 /* ASSOCF_INIT_IGNOREUNKNOWN */, 1 /* ASSOCSTR_COMMAND */, extension, verb, null, &length);
            return result is 0 or 1 && length > 0;
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
        {
            return false;
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Extension, string Verb), bool> VerbCache = new();

    [LibraryImport("shell32.dll")]
    private static partial uint SHFormatDrive(nint window, uint drive, uint formatId, uint options);

    /// <summary>shlwapi exports only the A/W pair: LibraryImport binds the exact name, so the Unicode one is named.</summary>
    [LibraryImport("shlwapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int AssocQueryStringW(uint flags, uint kind, string association, string? extra, char* output, uint* length);
}

/// <summary>Linux: GNOME Disks for formatting, the Disk Usage Analyzer for cleaning up, CUPS (lp) for printing.</summary>
[SupportedOSPlatform("linux")]
internal sealed class LinuxSystemTools : IDriveTools, IItemVerbs
{
    private readonly Lazy<string?> _disks = new(() => ProcessRunner.FindOnPath("gnome-disks"));
    private readonly Lazy<string?> _usage = new(() => ProcessRunner.FindOnPath("baobab"));
    private readonly Lazy<string?> _lp = new(() => ProcessRunner.FindOnPath("lp"));

    public IReadOnlyList<DriveTool> GetTools(VolumeInfo volume)
    {
        ArgumentNullException.ThrowIfNull(volume);
        var isBlockDevice = _disks.Value is not null && ItemActions.UnixMounts.FindDevice(volume.RootPath) is { } device && device.StartsWith("/dev/", StringComparison.Ordinal);
        return DriveToolRules.ForLinux(volume, _disks.Value is not null, _usage.Value is not null, isBlockDevice);
    }

    public Task<bool> RunAsync(VolumeInfo volume, DriveTool tool, nint ownerWindow, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(volume);
        return Task.FromResult(tool switch
        {
            DriveTool.Format when _disks.Value is { } disks && ItemActions.UnixMounts.FindDevice(volume.RootPath) is { } device
                => ProcessRunner.Start(disks, [$"--block-device={device}", "--format-device"]),
            DriveTool.CleanUp when _usage.Value is { } usage => ProcessRunner.Start(usage, [volume.RootPath]),
            _ => false,
        });
    }

    public bool CanPrint(string path) => _lp.Value is not null && DriveToolRules.IsPrintableByCups(path);

    public async Task<bool> PrintAsync(string path, CancellationToken cancellationToken = default)
        => _lp.Value is { } lp
           && await ProcessRunner.RunCapturingAsync(lp, ["--", path], TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false) is { ExitCode: 0 };

    public bool CanPinToStart(string path, bool isDirectory) => false;

    public Task<bool> PinToStartAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(false);
}

/// <summary>macOS: Disk Utility for formatting, CUPS (lp) for printing.</summary>
[SupportedOSPlatform("macos")]
internal sealed class MacSystemTools : IDriveTools, IItemVerbs
{
    public IReadOnlyList<DriveTool> GetTools(VolumeInfo volume)
    {
        ArgumentNullException.ThrowIfNull(volume);
        return volume.Kind is VolumeKind.Removable or VolumeKind.Fixed && volume.RootPath != "/" ? [DriveTool.Format] : [];
    }

    public Task<bool> RunAsync(VolumeInfo volume, DriveTool tool, nint ownerWindow, CancellationToken cancellationToken = default)
        => Task.FromResult(tool == DriveTool.Format && ProcessRunner.Start("/usr/bin/open", ["-a", "Disk Utility"]));

    public bool CanPrint(string path) => DriveToolRules.IsPrintableByCups(path);

    public async Task<bool> PrintAsync(string path, CancellationToken cancellationToken = default)
        => await ProcessRunner.RunCapturingAsync("/usr/bin/lp", ["--", path], TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false) is { ExitCode: 0 };

    public bool CanPinToStart(string path, bool isDirectory) => false;

    public Task<bool> PinToStartAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(false);
}
