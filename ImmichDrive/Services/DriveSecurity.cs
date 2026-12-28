using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace ImmichDrive.Services;

/// <summary>
/// The folder half of the drive's read-only protection: a deny ACE for the current account that
/// stops new files being added and file contents being changed, while the cloud-files provider
/// keeps working (cfapi placeholder and hydration operations are performed by the cldflt filter and
/// bypass the user's ACE). Deletes and renames are not denied here: the running provider refuses
/// them (<see cref="CloudProviderService"/>), so nothing on the folder stops Windows removing the
/// placeholders when the app is uninstalled. The upload folders (<see cref="UploadFolders"/>) are excluded so
/// the user can drop files there. See <c>docs/read-only.md</c>.
/// </summary>
public static partial class DriveSecurity
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial void SHChangeNotify(int wEventId, uint uFlags, string dwItem1, IntPtr dwItem2);

    // Deny adding files (CreateFiles is FILE_ADD_FILE on a folder and FILE_WRITE_DATA on a file, so
    // it also stops edits to a downloaded file) and extended attributes. Delete is NOT denied: an
    // ACE that denies it outlives an uninstall and stops Windows removing the placeholders, leaving
    // a folder the user can't delete; the running provider refuses deletes and renames instead.
    // WriteAttributes remains available so Explorer can set the pinned/unpinned cloud-file attributes
    // for "Always keep on this device". AddSubdirectory (AD) is not denied either, so the provider can
    // create month/album/partner folders with a normal CreateDirectory (cfapi only bypasses the deny
    // for file placeholders). The only "leak" is that the user can make empty folders.
    private const FileSystemRights DeniedContentRights =
        FileSystemRights.CreateFiles | FileSystemRights.WriteExtendedAttributes;

    private static SecurityIdentifier CurrentUser => WindowsIdentity.GetCurrent().User!;
    private static string CurrentSid => CurrentUser.Value;

    /// <summary>
    /// Keep a correct deny untouched, or replace only our older content-protection ACE. Updating
    /// the root security descriptor in one step preserves unrelated rules and avoids a writable gap.
    /// It also migrates drives made by earlier versions, whose ACE also denied delete: that rule
    /// contains these rights, so it is found here and replaced, once, the next time the drive connects.
    /// </summary>
    public static void EnsureReadOnly(string syncRoot)
    {
        try
        {
            var directory = new DirectoryInfo(syncRoot);
            var security = directory.GetAccessControl();
            var rules = security
                .GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
                .OfType<FileSystemAccessRule>()
                .Where(rule => rule.AccessControlType == AccessControlType.Deny &&
                    rule.IdentityReference.Equals(CurrentUser) &&
                    (rule.FileSystemRights & DeniedContentRights) == DeniedContentRights &&
                    (rule.InheritanceFlags & (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit)) ==
                        (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit))
                .ToList();

            bool correct = rules.Count == 1 &&
                (rules[0].FileSystemRights & ~FileSystemRights.Synchronize) == DeniedContentRights &&
                rules[0].PropagationFlags == PropagationFlags.None;
            if (correct)
            {
                return;
            }

            foreach (var rule in rules)
            {
                security.RemoveAccessRuleSpecific(rule);
            }

            bool replacedOlder = rules.Any(rule => (rule.FileSystemRights & FileSystemRights.Delete) != 0);
            security.AddAccessRule(new FileSystemAccessRule(CurrentUser, DeniedContentRights,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Deny));
            directory.SetAccessControl(security);
            Logger.Info(replacedOlder
                ? "Replaced the older delete-blocking read-only ACE on {0}; deletes are now refused by the running provider"
                : "Applied read-only deny ACE to {0}", syncRoot);
        }
        catch (Exception ex) { Logger.Warn(ex, "Checking read-only ACL failed for {0}", syncRoot); }
    }

    /// <summary>Removes the read-only deny ACE (drive becomes writable again).</summary>
    public static void RemoveReadOnly(string syncRoot)
    {
        if (RunIcacls($"\"{syncRoot}\" /remove:d *{CurrentSid}"))
        {
            Logger.Info("Removed read-only deny ACE from {0}", syncRoot);
        }
    }

    /// <summary>
    /// Lets ordinary files be moved into or written in one folder until the result is disposed. The drive's deny ACE stops
    /// this app too: only creating placeholders goes around it. Changing the one folder avoids
    /// rewriting the permissions of the whole drive twice. Throws when the folder's permissions can't
    /// be changed.
    /// </summary>
    public static IDisposable AllowAddingFilesTo(string folder)
    {
        var directory = new DirectoryInfo(folder);
        var security = directory.GetAccessControl(AccessControlSections.Access);

        // Keep a copy of the inherited rules, without the deny.
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: true);
        directory.SetAccessControl(security);
        security = directory.GetAccessControl(AccessControlSections.Access);
        foreach (var rule in ExplicitRules(security).Where(rule => rule.AccessControlType == AccessControlType.Deny))
        {
            security.RemoveAccessRuleSpecific(rule);
        }

        directory.SetAccessControl(security);
        return new InheritedAccess(folder);
    }

    private static List<FileSystemAccessRule> ExplicitRules(DirectorySecurity security) =>
        [.. security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
            .OfType<FileSystemAccessRule>()];

    /// <summary>
    /// Puts a mirrored folder back to inheriting the drive's rules, and nothing else. Does nothing when it
    /// already does, so it can also repair a folder that <see cref="AllowAddingFilesTo"/> opened just before the app was
    /// closed. Never for an upload folder, whose own rules make it writable. Logs failures, never throws.
    /// </summary>
    public static void RestoreInheritance(string folder)
    {
        try
        {
            var directory = new DirectoryInfo(folder);
            var security = directory.GetAccessControl(AccessControlSections.Access);
            if (!security.AreAccessRulesProtected)
            {
                return;
            }

            foreach (var rule in ExplicitRules(security))
            {
                security.RemoveAccessRuleSpecific(rule);
            }

            security.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
            directory.SetAccessControl(security);
        }
        catch (Exception ex) { Logger.Warn(ex, "Restoring the read-only rules failed for {0}", folder); }
    }

    /// <summary>Closes a folder that <see cref="AllowAddingFilesTo"/> opened.</summary>
    private sealed class InheritedAccess(string folder) : IDisposable
    {
        public void Dispose() => RestoreInheritance(folder);
    }

    /// <summary>Creates an upload folder and makes it writable (breaks inheritance of the deny, grants full control).</summary>
    public static void EnsureUploadWritable(string uploadPath)
    {
        Directory.CreateDirectory(uploadPath);
        RunIcacls($"\"{uploadPath}\" /inheritance:r");
        RunIcacls($"\"{uploadPath}\" /grant *{CurrentSid}:(OI)(CI)F");
    }

    /// <summary>
    /// Gives the sync-root folder a custom icon in Explorer's file listing / This PC by writing a
    /// <c>desktop.ini</c> that points at the app .ico and flagging the folder ReadOnly (Explorer only
    /// honors desktop.ini on ReadOnly/System folders). The icon path is stable across upgrades,
    /// so an existing matching file does not need an ACL change or rewrite on every launch.
    /// </summary>
    public static void SetFolderIcon(string folder, string icoPath)
    {
        try
        {
            string ini = Path.Combine(folder, "desktop.ini");
            string content = $"[.ShellClassInfo]\r\nIconResource={icoPath},0\r\nConfirmFileOp=0\r\n";
            if (!File.Exists(ini) || File.ReadAllText(ini) != content)
            {
                if (File.Exists(ini))
                {
                    File.SetAttributes(ini, FileAttributes.Normal);
                }

                File.WriteAllText(ini, content);
            }
            File.SetAttributes(ini, FileAttributes.Hidden | FileAttributes.System);
            new DirectoryInfo(folder).Attributes |= FileAttributes.ReadOnly;
            NotifyFolderChanged(folder);
            Logger.Info("Set folder icon on {0}", folder);
        }
        catch (Exception ex) { Logger.Warn(ex, "SetFolderIcon failed for {0}", folder); }
    }

    /// <summary>Ask Explorer to refresh a folder after its icon or Cloud Files state changes.</summary>
    public static void NotifyFolderChanged(string folder) =>
        SHChangeNotify(0x00001000, 0x0005, folder, IntPtr.Zero); // SHCNE_UPDATEDIR, SHCNF_PATHW

    private static bool RunIcacls(string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("icacls", args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = false,
                RedirectStandardError = false,
            });
            if (p == null)
            {
                return false;
            }

            if (!p.WaitForExit(120000))
            {
                p.Kill(entireProcessTree: true);
                p.WaitForExit();
                Logger.Warn("icacls timed out: {0}", args);
                return false;
            }
            if (p.ExitCode != 0)
            {
                Logger.Warn("icacls {0} exited {1}", args, p.ExitCode);
            }

            return p.ExitCode == 0;
        }
        catch (Exception ex) { Logger.Warn(ex, "icacls failed: {0}", args); return false; }
    }
}
