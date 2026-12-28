using System.IO;
using System.Text;

namespace ImmichDrive.Services;

/// <summary>
/// A text file the app writes in the drive for the user to read, such as the upload instructions.
/// </summary>
internal static class DriveTextFile
{
    /// <summary>
    /// The attributes of a file that was asked to give up its content ("Free up space"): unpinned,
    /// offline, or fetched when opened. .NET names only the second.
    /// </summary>
    private const FileAttributes Released = PinState.Unpinned | FileAttributes.Offline | (FileAttributes)0x00400000;

    /// <summary>
    /// True when the file is there, holds <paramref name="text"/> and has not been released. Checks the
    /// attributes first: reading a file without its content would ask the server for it.
    /// </summary>
    public static bool IsCurrent(string path, string text) =>
        File.Exists(path) && (File.GetAttributes(path) & Released) == 0 && File.ReadAllText(path) == Normalize(text);

    /// <summary>
    /// Writes the file and shows it as in sync; without that, Explorer would show its folder as pending
    /// for good. The folder must accept new files. Throws when it can't be written.
    /// </summary>
    public static void Write(string path, string text)
    {
        // A new file rather than an edit: the old one is a cloud placeholder.
        Delete(path);

        // The byte-order mark lets every Windows text editor recognise UTF-8.
        File.WriteAllText(path, Normalize(text), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        File.SetAttributes(path, FileAttributes.ReadOnly);
        CloudFolderState.MarkLocalFileInSync(path);
    }

    /// <summary>Removes the file when it is there. Throws when it can't be removed.</summary>
    public static void Delete(string path)
    {
        if (File.Exists(path))
        {
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
        }
    }

    private static string Normalize(string text) => text.ReplaceLineEndings("\r\n") + "\r\n";
}
