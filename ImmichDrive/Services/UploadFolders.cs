using System.IO;

namespace ImmichDrive.Services;

/// <summary>
/// The drive's writable folders, and the rules every part of the app shares about them: which paths
/// belong to one, which files in them are waiting to be uploaded, and which album a file's folder
/// means. Everything else in the drive is a read-only mirror. See <c>docs/read-only.md</c>.
/// </summary>
internal static class UploadFolders
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    /// <summary>Files dropped here are uploaded without an album.</summary>
    public const string Upload = "Upload";

    /// <summary>Files dropped here are uploaded and added to the album their folder names.</summary>
    public const string UploadAlbums = "Upload Albums";

    /// <summary>The instructions the app keeps in <see cref="UploadAlbums"/>. Never uploaded.</summary>
    public const string ReadMeFileName = "How to upload to albums.txt";

    /// <summary>Files Windows keeps in a folder for itself: its appearance and cached thumbnails.</summary>
    private static readonly string[] SystemFileNames = ["desktop.ini", "Thumbs.db"];

    /// <summary>Joins nested folder names into one album name; Immich has no nested albums.</summary>
    private const string AlbumNameSeparator = " - ";

    /// <summary>Every writable folder, by its name directly under the sync root.</summary>
    public static IReadOnlyList<string> All { get; } = [Upload, UploadAlbums];

    /// <summary>True when <paramref name="path"/> is one of the writable folders itself.</summary>
    public static bool IsUploadFolder(string syncRoot, string path) =>
        All.Any(name => path.Equals(Path.Combine(syncRoot, name), StringComparison.OrdinalIgnoreCase));

    /// <summary>True for a path, relative to the sync root, that is a writable folder or inside one.</summary>
    public static bool Contains(string relativePath) =>
        All.Any(name => relativePath.Equals(name, StringComparison.OrdinalIgnoreCase) ||
            relativePath.StartsWith(name + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));

    /// <summary>True for the app's own instructions file, wherever the user may have moved it.</summary>
    public static bool IsReadMe(string path) =>
        Path.GetFileName(path).Equals(ReadMeFileName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True for a file Windows made for a folder rather than one the user put there. Immich refuses
    /// these, so they are never uploaded, and a folder holding nothing else counts as empty.
    /// </summary>
    public static bool IsSystemFile(string path) =>
        SystemFileNames.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>True for a file to send to Immich: not the instructions, and not one of Windows' own.</summary>
    public static bool IsUpload(string path) => !IsReadMe(path) && !IsSystemFile(path);

    /// <summary>
    /// The files under a folder that still have to reach Immich, at any depth. Lazy, so it can throw
    /// <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> while being enumerated.
    /// </summary>
    public static IEnumerable<string> PendingFiles(string folder) =>
        Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Where(IsUpload);

    /// <summary>
    /// The album for a file in <see cref="UploadAlbums"/>: the names of the folders it is in, outermost
    /// first, joined with " - " ("Trips\Paris" gives "Trips - Paris"). Null for a file directly in
    /// <paramref name="uploadDir"/>, which has no album.
    /// </summary>
    public static string? AlbumNameFor(string uploadDir, string filePath)
    {
        string relative = Path.GetRelativePath(uploadDir, Path.GetDirectoryName(filePath)!);
        return relative == "."
            ? null
            : string.Join(AlbumNameSeparator, relative.Split(Path.DirectorySeparatorChar).Select(name => name.Trim()));
    }

    /// <summary>
    /// Moves files still waiting to be uploaded from one drive folder to another, so relocating the
    /// drive doesn't lose them. Keeps their subfolders, which name the album they belong in. Returns
    /// false when any file could not be moved: it is the user's only copy, so the caller must keep it.
    /// </summary>
    public static bool MovePendingFiles(string oldRoot, string newRoot)
    {
        bool allMoved = true;
        foreach (string name in All)
        {
            string oldFolder = Path.Combine(oldRoot, name);
            try
            {
                if (!Directory.Exists(oldFolder))
                {
                    continue;
                }

                foreach (string file in PendingFiles(oldFolder).ToList())
                {
                    allMoved &= MoveToFreeName(file, Path.Combine(newRoot, name, Path.GetRelativePath(oldFolder, file)));
                }
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "Rescuing pending uploads from {0} failed", oldFolder);
                allMoved = false;
            }
        }

        return allMoved;
    }

    /// <summary>
    /// Moves one file, adding " (2)", " (3)" and so on when the destination name is taken. False, after
    /// logging why, when it is still in the old place.
    /// </summary>
    private static bool MoveToFreeName(string file, string destination)
    {
        try
        {
            string folder = Path.GetDirectoryName(destination)!;
            string free = destination;
            for (int n = 2; File.Exists(free); n++)
            {
                free = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(destination)} ({n}){Path.GetExtension(destination)}");
            }

            File.SetAttributes(file, FileAttributes.Normal);
            MoveIntoNewFolder(file, free);
            Logger.Info("Rescued pending upload {0} -> {1}", file, free);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Rescuing pending upload {0} failed", file);
            return false;
        }
    }

    /// <summary>
    /// Creates the destination's folder and moves the file in. The new drive's upload service removes
    /// empty folders as it starts, which can take the folder away in between, so that is tried again.
    /// </summary>
    private static void MoveIntoNewFolder(string file, string destination)
    {
        const int attempts = 5;
        for (int attempt = 1; ; attempt++)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            try
            {
                File.Move(file, destination);
                return;
            }
            catch (DirectoryNotFoundException) when (attempt < attempts)
            {
                // The folder was removed before the file reached it.
            }
        }
    }
}
