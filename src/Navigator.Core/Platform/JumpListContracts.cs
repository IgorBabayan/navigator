namespace Navigator.Core.Platform;

/// <summary>A folder entry of the taskbar jump list: opening it starts (or activates) Navigator at <paramref name="Path"/>.</summary>
public sealed record JumpListFolder(string Path, string Title);

/// <summary>A titled group of the jump list ("Pinned", "Frequent").</summary>
public sealed record JumpListCategory(string Title, IReadOnlyList<JumpListFolder> Folders);

/// <summary>The taskbar jump list (Windows). Elsewhere nothing happens.</summary>
public interface IJumpList
{
    bool IsSupported { get; }

    /// <summary>
    /// Replaces the jump list's categories. Returns the folders the user removed from the list since the last update
    /// (Windows must not get them back, so the caller forgets them); those are left out of this update too. Blocking:
    /// call it off the UI thread.
    /// </summary>
    IReadOnlyList<string> Update(IReadOnlyList<JumpListCategory> categories);
}

public sealed class UnsupportedJumpList : IJumpList
{
    public static UnsupportedJumpList Instance { get; } = new();

    public bool IsSupported => false;

    public IReadOnlyList<string> Update(IReadOnlyList<JumpListCategory> categories) => [];
}

/// <summary>Command lines of jump list entries: the folder is Navigator's only argument.</summary>
public static class JumpListArguments
{
    /// <summary>
    /// Quotes a folder for a Windows command line. A trailing backslash is doubled so it does not escape the closing
    /// quote ("C:\" → "C:\\").
    /// </summary>
    public static string Quote(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.EndsWith('\\') ? $"\"{path}\\\"" : $"\"{path}\"";
    }

    /// <summary>The folder back from <see cref="Quote"/>'s output; null when it is not one quoted argument.</summary>
    public static string? Unquote(string? arguments)
    {
        var text = arguments?.Trim();
        if (string.IsNullOrEmpty(text))
            return null;
        if (text.Length < 2 || text[0] != '"' || text[^1] != '"')
            return text.Contains('"', StringComparison.Ordinal) ? null : text;
        var inner = text[1..^1];
        if (inner.Contains('"', StringComparison.Ordinal))
            return null;
        return inner.EndsWith(@"\\", StringComparison.Ordinal) ? inner[..^1] : inner;
    }
}
