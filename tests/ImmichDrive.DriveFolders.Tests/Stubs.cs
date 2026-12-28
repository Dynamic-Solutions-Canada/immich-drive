// Stand-ins for production types that need Windows, the kit or a package this harness doesn't use. They
// must use the production namespaces.
#pragma warning disable IDE0130
namespace ImmichDrive.Services
{
    /// <summary>Writes an ordinary file instead of an online-only one, and counts them.</summary>
    internal static class CloudPlaceholders
    {
        /// <summary>How many files were created, so a check can tell a move from a new copy.</summary>
        public static int Created;

        /// <summary>Asset ids that can't be created.</summary>
        public static readonly HashSet<string> Failing = [];

        public static void CreateFile(string baseDir, string fileName, string assetId, long size, DateTimeOffset createdAt)
        {
            if (size <= 0 || Failing.Contains(assetId))
            {
                throw new InvalidOperationException($"Asset {assetId} can't be created");
            }

            File.WriteAllText(Path.Combine(baseDir, fileName), assetId);
            Created++;
        }
    }

    /// <summary>Records which folders were reported as in sync.</summary>
    internal static class CloudFolderState
    {
        public static readonly HashSet<string> InSync = [];

        public static bool MarkInSync(string path)
        {
            if (!Directory.Exists(path))
            {
                return false;
            }

            InSync.Add(path);
            return true;
        }

        public static bool MarkFileInSync(string path) => true;

        public static bool MarkLocalFileInSync(string path) => true;
    }

    /// <summary>Records the folders that were opened for new files, and that each was closed again.</summary>
    internal static class DriveSecurity
    {
        public static readonly List<string> Opened = [];
        public static int OpenNow;

        /// <summary>The folders that were checked for rules left by an interrupted pass.</summary>
        public static readonly HashSet<string> Restored = [];

        public static void RestoreInheritance(string folder) => Restored.Add(folder);

        public static IDisposable AllowAddingFilesTo(string folder)
        {
            Opened.Add(folder);
            OpenNow++;
            return new Closer();
        }

        private sealed class Closer : IDisposable
        {
            public void Dispose() => OpenNow--;
        }
    }
}

namespace WinUIAppKit.Localization
{
    /// <summary>Answers with the key and the values, which is enough to see what a text would name.</summary>
    internal static class UiText
    {
        public static string Format(string key, params (string Name, string Value)[] values) =>
            key + ": " + string.Join(", ", values.Select(value => value.Value));
    }
}

namespace NLog
{
    public class Logger
    {
        public void Debug(Exception ex, string message, params object?[] args) { }
        public void Info(string message, params object?[] args) { }
        public void Warn(string message, params object?[] args) { }
        public void Warn(Exception ex, string message, params object?[] args) { }
    }

    public static class LogManager
    {
        public static Logger GetCurrentClassLogger() => new();
    }
}
#pragma warning restore IDE0130
