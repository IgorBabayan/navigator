namespace Navigator.Core.Operations;

/// <summary>Removes one empty folder (or a folder link itself).</summary>
internal static class FolderRemoval
{
    private const int AccessDenied = unchecked((int)0x80070005);

    /// <summary>COR_E_IO, what an <see cref="IOException"/> carries when no reason was given.</summary>
    private const int NoReason = unchecked((int)0x80131620);

    /// <summary>
    /// Windows refuses to remove a read-only folder, and folders with their own icon (desktop.ini) are marked that way.
    /// As Explorer does, the mark is cleared first; it is put back when the folder cannot be removed after all.
    /// </summary>
    public static void Delete(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.Delete(path, recursive: false);
            return;
        }

        var attributes = File.GetAttributes(path);
        var readOnly = (attributes & FileAttributes.ReadOnly) != 0;
        if (readOnly)
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        try
        {
            Directory.Delete(path, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (readOnly)
                TryRestore(path, attributes);
            if (ex is IOException refused)
                SupplyReason(refused);
            throw;
        }
    }

    /// <summary>
    /// Directory.Delete reports "access denied", and only that, without its error code; with the code the failure is
    /// recognized, and the programs using the folder are looked up.
    /// </summary>
    internal static void SupplyReason(IOException exception)
    {
        if (exception.HResult == NoReason)
            exception.HResult = AccessDenied;
    }

    private static void TryRestore(string path, FileAttributes attributes)
    {
        try
        {
            File.SetAttributes(path, attributes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The removal failure is what matters to the user.
        }
    }
}
