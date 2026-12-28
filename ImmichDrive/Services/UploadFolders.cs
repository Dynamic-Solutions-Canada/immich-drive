using System.IO;

namespace ImmichDrive.Services;

/// <summary>
/// The drive's writable <c>Upload</c> folder, and the rules every part of the app shares about it: which
/// paths belong to it, which files in it are waiting to be uploaded, and which album a file's folder
/// means. Everything else in the drive is a read-only mirror. See <c>docs/read-only.md</c>.
/// </summary>
internal static class UploadFolders
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    /// <summary>
    /// The writable folder. Anything dropped in it is uploaded, without an album unless it is in
    /// <see cref="Albums"/>.
    /// </summary>
    public const string Upload = "Upload";

    /// <summary>Inside <see cref="Upload"/>: files here are uploaded without an album.</summary>
    public const string Photos = "Photos";

    /// <summary>Inside <see cref="Upload"/>: files here are also added to the album their folder names.</summary>
    public const string Albums = "Albums";

    /// <summary>
    /// Where version 0.3.0 kept <see cref="Albums"/>, at the top of the drive. Still treated as
    /// writable, because it stays for as long as it holds a file that couldn't be moved.
    /// </summary>
    public const string LegacyAlbums = "Upload Albums";

    /// <summary>The instructions the app keeps in <see cref="Upload"/>. Never uploaded.</summary>
    public const string ReadMeFileName = "How to upload.txt";

    /// <summary>The instructions version 0.3.0 kept in <see cref="LegacyAlbums"/>. Never uploaded either.</summary>
    private const string LegacyReadMeFileName = "How to upload to albums.txt";

    /// <summary>Files Windows keeps in a folder for itself: its appearance and cached thumbnails.</summary>
    private static readonly string[] SystemFileNames = ["desktop.ini", "Thumbs.db"];

    /// <summary>Joins nested folder names into one album name; Immich has no nested albums.</summary>
    private const string AlbumNameSeparator = " - ";

    /// <summary>Connecting and a sync can both reach for the old albums folder.</summary>
    private static readonly Lock LegacyLock = new();

    /// <summary>Every writable folder that can exist, by its name directly under the sync root.</summary>
    public static IReadOnlyList<string> All { get; } = [Upload, LegacyAlbums];

    /// <summary>The folders that are always in <see cref="Upload"/>, even when empty.</summary>
    public static IReadOnlyList<string> Standing { get; } = [Photos, Albums];

    /// <summary>True when <paramref name="folder"/> is one of the <see cref="Standing"/> folders.</summary>
    public static bool IsStanding(string uploadDir, string folder) =>
        Standing.Any(name => folder.Equals(Path.Combine(uploadDir, name), StringComparison.OrdinalIgnoreCase));

    /// <summary>True when <paramref name="path"/> is one of the writable folders itself.</summary>
    public static bool IsUploadFolder(string syncRoot, string path) =>
        All.Any(name => path.Equals(Path.Combine(syncRoot, name), StringComparison.OrdinalIgnoreCase));

    /// <summary>True for a path, relative to the sync root, that is a writable folder or inside one.</summary>
    public static bool Contains(string relativePath) =>
        All.Any(name => relativePath.Equals(name, StringComparison.OrdinalIgnoreCase) ||
            relativePath.StartsWith(name + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));

    /// <summary>True for the app's own instructions file, wherever the user may have moved it.</summary>
    public static bool IsReadMe(string path) =>
        Path.GetFileName(path) is var name &&
        (name.Equals(ReadMeFileName, StringComparison.OrdinalIgnoreCase) ||
            name.Equals(LegacyReadMeFileName, StringComparison.OrdinalIgnoreCase));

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
    /// The album for a file waiting in <paramref name="uploadDir"/>: inside <see cref="Albums"/>, the
    /// names of the folders it is in, outermost first, joined with " - " ("Albums\Trips\Paris" gives
    /// "Trips - Paris"). Null for a file directly in <see cref="Albums"/>, or anywhere else.
    /// </summary>
    public static string? AlbumNameFor(string uploadDir, string filePath)
    {
        string[] folders = Path.GetRelativePath(uploadDir, Path.GetDirectoryName(filePath)!).Split(Path.DirectorySeparatorChar);
        return folders.Length < 2 || !folders[0].Equals(Albums, StringComparison.OrdinalIgnoreCase)
            ? null
            : string.Join(AlbumNameSeparator, folders.Skip(1).Select(name => name.Trim()));
    }

    /// <summary>
    /// Moves files still waiting to be uploaded from one drive folder to another, so relocating the
    /// drive doesn't lose them. Keeps their subfolders, which name the album they belong in. Returns
    /// false when any file could not be moved: it is the user's only copy, so the caller must keep it.
    /// </summary>
    public static bool MovePendingFiles(string oldRoot, string newRoot)
    {
        // Both are always tried, whatever happens to the first.
        bool moved = MoveFiles(Path.Combine(oldRoot, Upload), Path.Combine(newRoot, Upload));
        return MoveFiles(Path.Combine(oldRoot, LegacyAlbums), Path.Combine(newRoot, Upload, Albums)) && moved;
    }

    /// <summary>
    /// Replaces version 0.3.0's <see cref="LegacyAlbums"/> folder: its waiting files go to
    /// <see cref="Albums"/>, and the folder is removed once none are left. Does nothing when there is no
    /// such folder. Never throws. Called at connect and before every full sync, so a file that couldn't
    /// be moved, or was dropped there since, is tried again.
    /// </summary>
    public static void MoveLegacyAlbums(string root)
    {
        lock (LegacyLock)
        {
            string legacy = Path.Combine(root, LegacyAlbums);
            if (!Directory.Exists(legacy) || !MoveFiles(legacy, Path.Combine(root, Upload, Albums)))
            {
                return;
            }

            try
            {
                RemoveWithoutUploads(legacy);
                Logger.Info("Replaced {0} with {1}", LegacyAlbums, Path.Combine(Upload, Albums));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Warn(ex, "Removing the old {0} folder failed", LegacyAlbums);
            }
        }
    }

    /// <summary>
    /// Removes a folder that holds only the app's instructions, Windows' own files and empty folders.
    /// Deletes those by name and each folder only once it is empty, so a file the user drops in
    /// meanwhile, which may be their only copy, stops this with an <see cref="IOException"/> instead of
    /// being deleted.
    /// </summary>
    private static void RemoveWithoutUploads(string folder)
    {
        foreach (string file in Directory.GetFiles(folder).Where(file => !IsUpload(file)))
        {
            File.SetAttributes(file, FileAttributes.Normal);
            File.Delete(file);
        }

        foreach (string child in Directory.GetDirectories(folder))
        {
            RemoveWithoutUploads(child);
        }

        // Explorer marks a folder that has a desktop.ini read-only, which blocks deleting it.
        new DirectoryInfo(folder).Attributes &= ~FileAttributes.ReadOnly;
        Directory.Delete(folder);
    }

    /// <summary>Moves the waiting files in one folder to another, keeping their subfolders. False when any is left.</summary>
    private static bool MoveFiles(string oldFolder, string newFolder)
    {
        try
        {
            bool allMoved = true;
            if (Directory.Exists(oldFolder))
            {
                foreach (string file in PendingFiles(oldFolder).ToList())
                {
                    allMoved &= MoveToFreeName(file, Path.Combine(newFolder, Path.GetRelativePath(oldFolder, file)));
                }
            }

            return allMoved;
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Rescuing pending uploads from {0} failed", oldFolder);
            return false;
        }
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
