using System.IO;
using WinUIAppKit.Localization;

namespace ImmichDrive.Services;

/// <summary>
/// Explains, inside a folder that stays empty because the API key lacks a permission, how to fill it.
/// Windows doesn't say when someone opens a folder, so the note waits there instead. It is in the
/// interface language, and goes away once Immich allows the area again.
/// </summary>
internal static class PermissionNotes
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    private const string FileName = "Why is this folder empty.txt";

    /// <summary>
    /// Brings the notes in line with what the last sync was refused. A folder that already holds photos
    /// gets one too: they are no longer updated. Logs failures, never throws.
    /// </summary>
    /// <param name="syncRoot">The drive folder.</param>
    /// <param name="missing">What the key lacks now (<see cref="KeyPermissions.Missing"/>).</param>
    public static void Update(string syncRoot, IReadOnlyList<KeyPermissions.Need> missing)
    {
        foreach (var need in KeyPermissions.Optional)
        {
            if (need.Folder == null)
            {
                continue;
            }

            string folder = DriveTree.Absolute(syncRoot, need.Folder);
            try
            {
                if (missing.Contains(need))
                {
                    Write(folder, need.Permission);
                }
                else
                {
                    DriveTextFile.Delete(Path.Combine(folder, FileName));
                }
            }
            catch (Exception ex) { Logger.Warn(ex, "Updating the permission note in {0} failed", need.Folder); }
        }
    }

    private static void Write(string folder, string permission)
    {
        if (Directory.Exists(folder))
        {
            // The app may have been closed while it wrote an earlier note.
            DriveSecurity.RestoreInheritance(folder);
        }

        string path = Path.Combine(folder, FileName);
        string text = UiText.Format("permission.note", ("permission", permission));
        if (DriveTextFile.IsCurrent(path, text))
        {
            return;
        }

        Directory.CreateDirectory(folder);
        using (DriveSecurity.AllowAddingFilesTo(folder))
        {
            DriveTextFile.Write(path, text);
        }

        CloudFolderState.MarkInSync(folder);
    }
}
