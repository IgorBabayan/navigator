namespace Navigator.Core.Platform;

/// <summary>
/// How to start this Navigator again from outside (login items, desktop shortcuts, the applications menu entry): the
/// AppImage file (its mount point changes on every run), the dotnet host with the app's assembly (development), or the
/// executable itself.
/// </summary>
public sealed record AppLaunchCommand(string Executable, IReadOnlyList<string> Prefix)
{
    /// <summary>The command for the running process.</summary>
    public static AppLaunchCommand Current()
        => Resolve(Environment.GetEnvironmentVariable, Environment.ProcessPath, EntryAssemblyPath());

    /// <summary>The app's main assembly under the dotnet host (development runs); single-file builds never need it.</summary>
    private static string? EntryAssemblyPath()
        => System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name is { Length: > 0 } name ? Path.Combine(AppContext.BaseDirectory, name + ".dll") : null;

    internal static AppLaunchCommand Resolve(Func<string, string?> environment, string? processPath, string? entryAssembly)
    {
        ArgumentNullException.ThrowIfNull(environment);
        if (environment("APPIMAGE") is { Length: > 0 } appImage)
            return new AppLaunchCommand(appImage, []);
        var process = processPath ?? throw new InvalidOperationException("The program path is unknown.");
        if (Path.GetFileNameWithoutExtension(process).Equals("dotnet", StringComparison.OrdinalIgnoreCase) && entryAssembly is { Length: > 0 })
            return new AppLaunchCommand(process, [entryAssembly]);
        return new AppLaunchCommand(process, []);
    }
}
