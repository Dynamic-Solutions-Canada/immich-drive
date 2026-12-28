using ImmichDrive.Models;
using System.IO;

namespace ImmichDrive.Services;

/// <summary>
/// The mirrored folders on disk and their rows in the <see cref="AssetIndex"/>, kept in step: creating
/// and removing online-only files, filling a folder from a list of photos, and marking finished folders
/// in sync. What goes where is the callers' business. Folder arguments are relative to the drive, with
/// backslashes. One instance serves one sync pass and is not thread-safe.
/// </summary>
internal sealed class DriveTree(ImmichClient client, AssetIndex index, string syncRoot,
    IReadOnlyDictionary<string, (long Size, bool IsVideo, string Name)>? metaCache = null)
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();
    private const int EnrichConcurrency = 10;

    private readonly HashSet<string> _readyFolders = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _checkedAccess = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _names = new(StringComparer.OrdinalIgnoreCase);

    public AssetIndex Index => index;

    public string SyncRoot => syncRoot;

    /// <summary>What has gone wrong in this pass so far. Anything above zero means a later pass has work left.</summary>
    public int Failures { get; private set; }

    /// <summary>Counts and logs something that a later pass has to try again.</summary>
    public void Fail(Exception ex, string what)
    {
        Failures++;
        Logger.Warn(ex, "{0} failed", what);
    }

    /// <inheritdoc cref="Fail(Exception, string)"/>
    public void Fail(string what)
    {
        Failures++;
        Logger.Warn(what);
    }

    // ── Paths and names ─────────────────────────────────────────────

    /// <summary>Joins two drive-relative parts; an empty folder is the drive itself.</summary>
    public static string Combine(string folder, string name) => folder.Length == 0 ? name : folder + "\\" + name;

    /// <summary>The folder a drive-relative path is in, or empty for the drive itself.</summary>
    public static string FolderOf(string relPath)
    {
        int slash = relPath.LastIndexOf('\\');
        return slash < 0 ? "" : relPath[..slash];
    }

    /// <summary>The last part of a drive-relative path.</summary>
    public static string NameOf(string relPath) => relPath[(relPath.LastIndexOf('\\') + 1)..];

    /// <summary>Where a drive-relative path is on disk.</summary>
    public string Absolute(string relPath) => Absolute(syncRoot, relPath);

    /// <inheritdoc cref="Absolute(string)"/>
    public static string Absolute(string syncRoot, string relPath) =>
        relPath.Length == 0 ? syncRoot : Path.Combine(syncRoot, relPath.Replace('\\', Path.DirectorySeparatorChar));

    /// <summary>A name from Immich as a folder name Windows accepts.</summary>
    public static string SanitizeFolderName(string name)
    {
        foreach (char c in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(c, '_');
        }

        name = name.Replace('\\', '_').Trim().TrimEnd('.', ' ');
        return name.Length == 0 ? "Unnamed" : name;
    }

    /// <summary>Returns a name unique within <paramref name="used"/>, adding " (2)", " (3)", … on collision.</summary>
    public static string Disambiguate(string baseName, HashSet<string> used)
    {
        if (used.Add(baseName))
        {
            return baseName;
        }

        string stem = Path.GetFileNameWithoutExtension(baseName);
        string ext = Path.GetExtension(baseName);
        for (int i = 2; ; i++)
        {
            string candidate = $"{stem} ({i}){ext}";
            if (used.Add(candidate))
            {
                return candidate;
            }
        }
    }

    /// <summary>
    /// Reserves a free file name in a folder. Several months can share one folder, so the names taken
    /// are remembered for the whole pass.
    /// </summary>
    public string ReserveName(string folder, string wanted)
    {
        if (!_names.TryGetValue(folder, out var used))
        {
            used = new HashSet<string>(index.RowsIn(folder).Select(row => NameOf(row.RelPath)), StringComparer.OrdinalIgnoreCase);
            _names[folder] = used;
        }

        return Disambiguate(wanted, used);
    }

    /// <summary>Forgets the names taken in a folder, after something other than this class changed it.</summary>
    public void ForgetNames(string folder) => _names.Remove(folder);

    // ── Folders ─────────────────────────────────────────────────────

    /// <summary>
    /// Creates a mirrored folder when it isn't there. Once per pass it also makes sure that the folder
    /// and those above it are read-only: the app may have been closed while one was open for a move.
    /// </summary>
    public void EnsureFolder(string folder)
    {
        Directory.CreateDirectory(Absolute(folder));
        for (string at = folder; at.Length > 0 && _checkedAccess.Add(at); at = FolderOf(at))
        {
            DriveSecurity.RestoreInheritance(Absolute(at));
        }
    }

    /// <summary>Records that a folder's contents are complete, so it can show as in sync.</summary>
    public void MarkReady(string folder) => _readyFolders.Add(folder);

    /// <summary>Removes a mirrored folder with everything in it, on disk and in the index.</summary>
    public void RemoveFolder(string folder)
    {
        string path = Absolute(folder);
        try
        {
            if (Directory.Exists(path))
            {
                foreach (string file in Directory.GetFiles(path, "*", SearchOption.AllDirectories))
                {
                    try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
                }

                Directory.Delete(path, recursive: true);
                Logger.Info("Removed folder {0}", DriveFolders.ForLog(folder));
            }

            index.DeleteByPathPrefix(folder + "\\");
        }
        catch (Exception ex) { Fail(ex, $"Removing folder {DriveFolders.ForLog(folder)}"); }
    }

    /// <summary>
    /// Removes the folders directly inside <paramref name="parent"/> that aren't in
    /// <paramref name="current"/> (drive-relative): an album, partner, person or place that was deleted
    /// or renamed in Immich.
    /// </summary>
    public void RemoveOtherFolders(string parent, HashSet<string> current)
    {
        string path = Absolute(parent);
        if (!Directory.Exists(path))
        {
            return;
        }

        foreach (string child in Directory.GetDirectories(path))
        {
            string folder = Combine(parent, Path.GetFileName(child));
            if (!current.Contains(folder))
            {
                RemoveFolder(folder);
            }
        }
    }

    /// <summary>
    /// Shows the finished folders as in sync. Children are marked before their parents, so a folder
    /// that can't be marked never leaves its parent looking finished.
    /// </summary>
    public void UpdateFolderSyncStates()
    {
        var failed = new List<string>();
        foreach (string folder in _readyFolders.OrderByDescending(path => path.Length))
        {
            string inside = folder.Length == 0 ? "" : folder + "\\";
            bool childFailed = failed.Any(path => path.StartsWith(inside, StringComparison.OrdinalIgnoreCase));
            if (childFailed || !CloudFolderState.MarkInSync(Absolute(folder)))
            {
                failed.Add(folder);
            }
        }

        Failures += failed.Count;
    }

    // ── Files ───────────────────────────────────────────────────────

    /// <summary>Creates an online-only file. Throws when the photo's size is unknown or Windows refuses.</summary>
    public void CreateFile(string folder, string name, ImmichAsset asset, long size) =>
        CloudPlaceholders.CreateFile(Absolute(folder), name, asset.Id, size, asset.FileCreatedAt);

    /// <summary>Puts an online-only file back when it is missing from disk.</summary>
    public void RestoreFile(string relPath, ImmichAsset asset, long size)
    {
        if (!File.Exists(Absolute(relPath)))
        {
            CreateFile(FolderOf(relPath), NameOf(relPath), asset, size);
        }
    }

    /// <summary>Deletes a file and its index row.</summary>
    public void RemoveFile(string relPath)
    {
        try
        {
            string path = Absolute(relPath);
            if (File.Exists(path))
            {
                try { File.SetAttributes(path, FileAttributes.Normal); } catch { }
                File.Delete(path);
            }
        }
        catch (Exception ex) { Logger.Warn(ex, "Delete placeholder failed for {0}", DriveFolders.ForLog(relPath)); }

        index.DeleteByRelPath(relPath);
    }

    /// <summary>
    /// Creates the photos in a folder, naming them first. Returns false when any of them failed; the
    /// next pass tries those again.
    /// </summary>
    public bool AddFiles(string folder, IEnumerable<ImmichAsset> assets, CancellationToken ct, Action? onAsset = null)
    {
        bool ok = true;
        var rows = new List<(string, string, bool, long)>();
        try
        {
            foreach (var asset in assets)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    string name = ReserveName(folder, asset.BuildFileName());
                    CreateFile(folder, name, asset, asset.FileSizeBytes);
                    rows.Add((Combine(folder, name), asset.Id, asset.IsVideo, asset.FileSizeBytes));
                }
                catch (Exception ex)
                {
                    ok = false;
                    Logger.Warn(ex, "Placeholder failed for asset {0} in {1}", asset.Id, DriveFolders.ForLog(folder));
                }

                onAsset?.Invoke();
            }
        }
        finally
        {
            // Also when cancelled: files without a row would get a second copy on the next pass.
            if (rows.Count > 0)
            {
                index.UpsertMany(rows);
            }
        }

        return ok;
    }

    /// <summary>
    /// Fills in names and sizes, which the timeline doesn't send: from the previous index, then from
    /// another copy of the photo in the drive when <paramref name="useIndex"/> is set, then from Immich.
    /// </summary>
    public async Task ResolveMetadataAsync(IEnumerable<ImmichAsset> assets, bool useIndex, CancellationToken ct)
    {
        var unknown = assets.Where(a => !TryResolveFromCache(a) && !(useIndex && TryResolveFromIndex(a))).ToList();
        await Parallel.ForEachAsync(unknown,
            new ParallelOptions { MaxDegreeOfParallelism = EnrichConcurrency, CancellationToken = ct },
            async (asset, token) => await client.EnrichAsync(asset, token));
    }

    private bool TryResolveFromCache(ImmichAsset asset)
    {
        if (metaCache == null || !metaCache.TryGetValue(asset.Id, out var known) || known.Size <= 0)
        {
            return false;
        }

        asset.FileSizeBytes = known.Size;
        asset.Type = known.IsVideo ? "VIDEO" : "IMAGE";
        if (string.IsNullOrEmpty(asset.OriginalFileName))
        {
            asset.OriginalFileName = known.Name;
        }

        return true;
    }

    /// <summary>Prefers the copy in the date folders, whose name is closest to the original.</summary>
    private bool TryResolveFromIndex(ImmichAsset asset)
    {
        var rows = index.RowsForAsset(asset.Id).Where(row => row.Size > 0).ToList();
        if (rows.Count == 0)
        {
            return false;
        }

        var best = rows.OrderByDescending(row => DriveFolders.IsOwnTimeline(row.RelPath)).First();
        asset.OriginalFileName = NameOf(best.RelPath);
        asset.FileSizeBytes = best.Size;
        asset.Type = best.IsVideo ? "VIDEO" : "IMAGE";
        return true;
    }

    /// <summary>
    /// Makes a folder hold exactly these photos, side by side: adds new ones, puts missing files back
    /// and removes the rest. Subfolders are left alone. <paramref name="assets"/> must be the complete
    /// list; a caller that couldn't fetch all of it must not call this. Returns false, after counting
    /// the failure, when some photos couldn't be added.
    /// </summary>
    public async Task<bool> MirrorAsync(string folder, IReadOnlyCollection<ImmichAsset> assets, CancellationToken ct)
    {
        EnsureFolder(folder);
        var here = index.RowsIn(folder).ToLookup(row => row.AssetId, StringComparer.OrdinalIgnoreCase);
        var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var added = new List<ImmichAsset>();
        bool ok = true;

        foreach (var asset in assets)
        {
            ct.ThrowIfCancellationRequested();
            if (!wanted.Add(asset.Id))
            {
                continue;
            }

            if (!here.Contains(asset.Id))
            {
                added.Add(asset);
                continue;
            }

            foreach (var row in here[asset.Id])
            {
                try { RestoreFile(row.RelPath, asset, row.Size); }
                catch (Exception ex) { ok = false; Logger.Warn(ex, "Restoring {0} failed", DriveFolders.ForLog(row.RelPath)); }
            }
        }

        await ResolveMetadataAsync(added, useIndex: true, ct);
        ok &= AddFiles(folder, added, ct);

        foreach (var row in here.Where(rows => !wanted.Contains(rows.Key)).SelectMany(rows => rows))
        {
            RemoveFile(row.RelPath);
        }

        if (ok)
        {
            MarkReady(folder);
        }
        else
        {
            Fail($"{DriveFolders.ForLog(folder)} is incomplete");
        }

        return ok;
    }
}
