using System.IO;
using WinUIAppKit.Localization;

namespace ImmichDrive.Services;

/// <summary>
/// The instructions file in the <c>Upload</c> folder. The app owns it: it is written in the
/// interface language, put back when missing, and rewritten when the text or the language changes.
/// </summary>
internal static class UploadReadMe
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    /// <summary>The API key permissions uploading needs, named in the file.</summary>
    private const string UploadPermissions = "asset.upload";

    /// <summary>The further ones the <c>Albums</c> folder in it needs.</summary>
    private const string AlbumPermissions = "album.read, album.create, albumAsset.create";

    /// <summary>A connect and a language change can both write the file at once.</summary>
    private static readonly Lock WriteLock = new();

    /// <summary>Brings the file in <paramref name="uploadDir"/> up to date. Logs failures, never throws.</summary>
    public static void Write(string uploadDir)
    {
        lock (WriteLock)
        {
            WriteIfNeeded(uploadDir);
        }
    }

    private static void WriteIfNeeded(string uploadDir)
    {
        string path = Path.Combine(uploadDir, UploadFolders.ReadMeFileName);
        try
        {
            string text = UiText.Format("upload.read-me",
                ("permissions", UploadPermissions), ("albumPermissions", AlbumPermissions));
            if (!DriveTextFile.IsCurrent(path, text))
            {
                DriveTextFile.Write(path, text);
            }
            else
            {
                // Without this, the folder would show "Sync pending" for good.
                CloudFolderState.MarkLocalFileInSync(path);
            }
        }
        catch (Exception ex) { Logger.Warn(ex, "Writing the upload instructions failed"); }
    }
}
