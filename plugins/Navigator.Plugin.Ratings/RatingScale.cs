namespace Navigator.Plugin.Ratings;

/// <summary>
/// System.Rating stores 0–99; Explorer shows stars: 1–12 → 1, 13–37 → 2, 38–62 → 3, 63–87 → 4, 88–99 → 5, and writes
/// 1, 25, 50, 75 and 99. Which files can carry a rating is decided by their type (property handlers of Windows).
/// </summary>
internal static class RatingScale
{
    public const int MaxStars = 5;

    /// <summary>Types whose Windows property handler stores System.Rating (photos, music, video, Office).</summary>
    private static readonly HashSet<string> RateableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jpe", ".jfif", ".tif", ".tiff", ".heic", ".heif", ".dng", ".jxr", ".wdp",
        ".mp3", ".wma", ".flac", ".m4a", ".aac",
        ".mp4", ".m4v", ".mov", ".wmv", ".asf", ".3gp",
        ".docx", ".docm", ".xlsx", ".xlsm", ".pptx", ".pptm",
    };

    public static bool CanRate(string path) => RateableExtensions.Contains(Path.GetExtension(path));

    public static int ToStars(uint value) => value switch
    {
        0 => 0,
        <= 12 => 1,
        <= 37 => 2,
        <= 62 => 3,
        <= 87 => 4,
        _ => 5,
    };

    public static uint FromStars(int stars) => stars switch
    {
        <= 0 => 0,
        1 => 1,
        2 => 25,
        3 => 50,
        4 => 75,
        _ => 99,
    };

    /// <summary>"★★★☆☆" for three stars; empty for none.</summary>
    public static string Text(int stars)
        => stars <= 0 ? string.Empty : new string('★', Math.Min(stars, MaxStars)) + new string('☆', MaxStars - Math.Min(stars, MaxStars));
}
