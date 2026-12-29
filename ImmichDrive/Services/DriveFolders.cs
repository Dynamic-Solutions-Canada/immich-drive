namespace ImmichDrive.Services;

/// <summary>
/// The names of the read-only folders at the top of the drive. Installed copies depend on them, so they
/// never change and stay English in every language. The writable ones are in <see cref="UploadFolders"/>.
/// </summary>
internal static class DriveFolders
{
    /// <summary>The drive's name in File Explorer.</summary>
    public const string DriveName = "ImmichDrive";

    /// <summary>The user's own library by date, as in Immich's Photos view.</summary>
    public const string Photos = "Photos";
    public const string Albums = "Albums";
    public const string Favorites = "Favorites";
    public const string Partners = "Partners";

    /// <summary>People and places, as in Immich's Explore view.</summary>
    public const string Explore = "Explore";
    public const string People = Explore + "\\People";
    public const string Places = Explore + "\\Places";

    /// <summary>The folders whose subfolders are named after the user's people, places, albums and partners.</summary>
    private static readonly string[] Personal = [Albums, Partners, People, Places];

    /// <summary>
    /// A drive-relative path as it may appear in a log. Names from the user's library are left out:
    /// a log can end up in a support request, and says who and where they photograph.
    /// </summary>
    public static string ForLog(string relPath)
    {
        string? personal = Personal.FirstOrDefault(folder => relPath.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase));
        return personal == null ? relPath : personal + "\\...";
    }

    private static readonly string[] BesidesTimeline = [Albums, Favorites, Partners, Explore];

    /// <summary>
    /// True for a file in the user's own date folders: in <see cref="Photos"/>, or directly at the top
    /// of the drive, where versions before 0.4.0 kept the month folders.
    /// </summary>
    public static bool IsOwnTimeline(string relPath) =>
        !BesidesTimeline.Any(folder => relPath.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase));
}
