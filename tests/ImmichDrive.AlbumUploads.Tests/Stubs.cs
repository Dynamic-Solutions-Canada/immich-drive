// Stand-ins for production types that need Windows or a package this harness doesn't use. They must
// use the production namespaces.
#pragma warning disable IDE0130
namespace ImmichDrive.Services
{
    /// <summary>Records the last sync state reported for the upload folder.</summary>
    internal static class CloudFolderState
    {
        public static bool? Last;

        public static bool SetInSync(string path, bool inSync)
        {
            Last = inSync;
            return true;
        }
    }
}

namespace NLog
{
    public class Logger
    {
        public void Debug(Exception ex, string message, params object[] args) { }
        public void Info(string message, params object[] args) { }
        public void Warn(string message, params object[] args) { }
        public void Warn(Exception ex, string message, params object[] args) { }
    }

    public static class LogManager
    {
        public static Logger GetCurrentClassLogger() => new();
    }
}
#pragma warning restore IDE0130
