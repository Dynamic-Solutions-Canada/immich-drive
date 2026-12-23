using System.IO;
using System.Text;
using WinUIAppKit.Localization;

namespace ImmichDrive.Services;

/// <summary>
/// The instructions file in the <c>Upload Albums</c> folder. The app owns it: it is written in the
/// interface language, put back when missing, and rewritten when the text or the language changes.
/// </summary>
internal static class UploadReadMe
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    /// <summary>The API key permissions this folder needs, named in the file.</summary>
    private const string Permissions = "asset.upload, album.read, album.create, albumAsset.create";

    /// <summary>
    /// The attributes of a file that was asked to give up its content ("Free up space"): unpinned,
    /// offline, or fetched when opened. .NET names only the second.
    /// </summary>
    private const FileAttributes Released = (FileAttributes)0x00100000 | FileAttributes.Offline | (FileAttributes)0x00400000;

    /// <summary>A connect and a language change can both write the file at once.</summary>
    private static readonly Lock WriteLock = new();

    /// <summary>Brings the file in <paramref name="albumsUploadDir"/> up to date. Logs failures, never throws.</summary>
    public static void Write(string albumsUploadDir)
    {
        lock (WriteLock)
        {
            WriteIfNeeded(albumsUploadDir);
        }
    }

    private static void WriteIfNeeded(string albumsUploadDir)
    {
        string path = Path.Combine(albumsUploadDir, UploadFolders.ReadMeFileName);
        try
        {
            string text = UiText.Format("upload.albums-read-me", ("permissions", Permissions))
                .ReplaceLineEndings("\r\n") + "\r\n";
            if (!IsCurrent(path, text))
            {
                // A new file rather than an edit: the old one is a cloud placeholder.
                if (File.Exists(path))
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                    File.Delete(path);
                }

                // The byte-order mark lets every Windows text editor recognise UTF-8.
                File.WriteAllText(path, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
                File.SetAttributes(path, FileAttributes.ReadOnly);
            }

            // Without this, the folder would show "Sync pending" for good.
            CloudFolderState.MarkLocalFileInSync(path);
        }
        catch (Exception ex) { Logger.Warn(ex, "Writing the upload instructions failed"); }
    }

    /// <summary>
    /// True when the file is there, holds <paramref name="text"/> and has not been released. Checks the
    /// attributes first: reading a file without its content would ask the server for it.
    /// </summary>
    private static bool IsCurrent(string path, string text) =>
        File.Exists(path) && (File.GetAttributes(path) & Released) == 0 && File.ReadAllText(path) == text;
}
