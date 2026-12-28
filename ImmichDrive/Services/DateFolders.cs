using ImmichDrive.Models;
using System.IO;

namespace ImmichDrive.Services;

/// <summary>
/// Mirrors one library's timeline into date folders (<see cref="FolderLayout"/>): the user's own in
/// <c>Photos</c>, or one partner's. When the settings change, or a photo's date does, files are moved
/// rather than created again, so downloaded copies and "Always keep on this device" survive.
/// </summary>
/// <param name="client">The connected Immich client.</param>
/// <param name="tree">The drive being filled in this pass.</param>
/// <param name="layout">How to arrange the date folders.</param>
/// <param name="root">The folder to fill, relative to the drive.</param>
/// <param name="userId">The partner whose library this is, or null for the user's own.</param>
internal sealed class DateFolders(ImmichClient client, DriveTree tree, FolderLayout layout, string root, string? userId = null)
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    /// <summary>
    /// Where this library's date folders can be: here, and for the user's own library also the top of
    /// the drive, where versions before 0.4.0 kept them.
    /// </summary>
    private readonly string[] _roots = userId == null ? [root, ""] : [root];

    /// <summary>Each photo seen in this pass, with the folder it belongs in.</summary>
    private readonly Dictionary<string, string> _placed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The folders a photo is missing from, or couldn't be moved into, in this pass.</summary>
    private readonly HashSet<string> _incomplete = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Fills the date folders, newest month first, and returns every photo in the library, or null when
    /// a month couldn't be fetched, which also leaves photos that are gone in place. Throws when the
    /// list of months can't be read.
    /// </summary>
    /// <param name="onStart">Told how many photos to expect.</param>
    /// <param name="onAsset">Called once per photo handled.</param>
    /// <param name="ct">Cancels the pass; what is done so far stays.</param>
    public async Task<List<ImmichAsset>?> PopulateAsync(Action<int>? onStart, Action? onAsset, CancellationToken ct)
    {
        var buckets = await client.GetBucketsAsync(userId: userId, ct: ct);
        onStart?.Invoke(buckets.Sum(bucket => bucket.Count));
        tree.EnsureFolder(root);

        var all = new List<ImmichAsset>();
        int failed = 0;
        foreach (var bucket in buckets)
        {
            ct.ThrowIfCancellationRequested();
            var assets = await PopulateMonthAsync(bucket, onAsset, ct);
            if (assets == null)
            {
                failed++;
            }
            else
            {
                all.AddRange(assets);
            }
        }

        if (_incomplete.Count > 0)
        {
            tree.Fail($"{_incomplete.Count} folders in {DriveFolders.ForLog(root)} are incomplete");
        }

        // Only prune with the complete picture, so a network error can never remove the library.
        if (failed > 0)
        {
            tree.Fail($"{failed} months of {DriveFolders.ForLog(root)} could not be fetched");
            return null;
        }

        Prune();
        RemoveEmptyFolders();
        MarkFoldersReady();
        return all;
    }

    /// <summary>Fills just the newest month, to pick up new photos quickly. Never removes anything.</summary>
    public async Task PopulateNewestAsync(CancellationToken ct)
    {
        var buckets = await client.GetBucketsAsync(userId: userId, ct: ct);
        if (buckets.Count > 0)
        {
            await PopulateMonthAsync(buckets[0], null, ct);
        }
    }

    /// <summary>
    /// Fills one month and returns its photos, or null when they couldn't be fetched. Photos that
    /// couldn't be added or moved are noted in <see cref="_incomplete"/>, and tried again next time.
    /// </summary>
    private async Task<List<ImmichAsset>?> PopulateMonthAsync(ImmichClient.BucketRef bucket, Action? onAsset, CancellationToken ct)
    {
        List<ImmichAsset> assets;
        try { assets = await client.GetBucketAssetsAsync(bucket.Raw, userId, ct: ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { Logger.Warn(ex, "Month {0} failed", bucket.Raw); return null; }

        string folder = DriveTree.Combine(root, layout.FolderFor(bucket.Date));
        MoveMonthFolder(bucket.Date, folder);
        tree.EnsureFolder(folder);

        // Sort the photos into those already in this folder, those in another date folder, and new ones.
        var here = tree.Index.RowsIn(folder).ToLookup(row => row.AssetId, StringComparer.OrdinalIgnoreCase);
        var elsewhere = new List<(ImmichAsset Asset, string From, long Size)>();
        var added = new List<ImmichAsset>();
        bool ok = true;
        foreach (var asset in assets)
        {
            ct.ThrowIfCancellationRequested();
            _placed[asset.Id] = folder;
            if (here.Contains(asset.Id))
            {
                foreach (var row in here[asset.Id])
                {
                    try { tree.RestoreFile(row.RelPath, asset, row.Size); }
                    catch (Exception ex) { ok = false; Logger.Warn(ex, "Restoring {0} failed", DriveFolders.ForLog(row.RelPath)); }
                }

                onAsset?.Invoke();
            }
            else if (FindElsewhere(asset.Id) is (var from, var size))
            {
                elsewhere.Add((asset, from, size));
            }
            else
            {
                added.Add(asset);
            }
        }

        ok &= MoveFiles(folder, elsewhere, onAsset, ct);
        await tree.ResolveMetadataAsync(added, useIndex: false, ct);
        ok &= tree.AddFiles(folder, added, ct, onAsset);

        if (!ok)
        {
            _incomplete.Add(folder);
        }
        else if (assets.Count > 0 && layout.Organization != FolderOrganization.Year)
        {
            // A year folder holds other months too, so only the full pass knows when it is complete. A
            // month whose last photo was deleted since the months were listed is about to be removed.
            tree.MarkReady(folder);
        }

        return assets;
    }

    // ── Moving ──────────────────────────────────────────────────────

    /// <summary>
    /// Moves a whole month folder from the name it had under other settings. Quick at any size, and
    /// everything inside keeps its state. Does nothing when there is no such folder, or the new one
    /// already exists; any photos left over are then moved one by one.
    /// </summary>
    private void MoveMonthFolder(DateTimeOffset month, string folder)
    {
        string target = tree.Absolute(folder);
        if (layout.Organization == FolderOrganization.Year || Directory.Exists(target))
        {
            return;
        }

        var candidates =
            from oldRoot in _roots
            from name in FolderLayout.SingleMonthFolders(month)
            select DriveTree.Combine(oldRoot, name);
        if (candidates.FirstOrDefault(old => old != folder && Directory.Exists(tree.Absolute(old))) is not { } from)
        {
            return;
        }

        try
        {
            string source = tree.Absolute(from);
            bool pinned = IsPinned(source);
            tree.EnsureFolder(DriveTree.FolderOf(folder));
            Directory.Move(source, target);
            tree.Index.MoveFolder(from, folder);
            tree.ForgetNames(folder);

            // The pin may have been on a year folder it is no longer in.
            if (pinned)
            {
                Pin(target);
            }

            Logger.Info("Moved folder {0} to {1}", DriveFolders.ForLog(from), DriveFolders.ForLog(folder));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Something in it is open, for example. The photos are moved one by one instead.
            Logger.Warn(ex, "Moving folder {0} to {1} failed", DriveFolders.ForLog(from), DriveFolders.ForLog(folder));
        }
    }

    /// <summary>A photo's file in this library's date folders, or null when it has none.</summary>
    private (string From, long Size)? FindElsewhere(string assetId)
    {
        foreach (var row in tree.Index.RowsForAsset(assetId))
        {
            if (IsInLibrary(row.RelPath) && row.Size > 0)
            {
                return (row.RelPath, row.Size);
            }
        }

        return null;
    }

    private bool IsInLibrary(string relPath) => userId == null
        ? DriveFolders.IsOwnTimeline(relPath)
        : relPath.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Moves single files into a folder: between year and month folders, or after a photo's date was
    /// corrected in Immich. Returns false when some couldn't be moved, such as an open file; those stay
    /// where they are until the next pass.
    /// </summary>
    private bool MoveFiles(string folder, List<(ImmichAsset Asset, string From, long Size)> files, Action? onAsset, CancellationToken ct)
    {
        if (files.Count == 0)
        {
            return true;
        }

        // Until a file has moved, its old folder is the right one, so the prune leaves it alone.
        foreach (var (asset, from, _) in files)
        {
            _placed[asset.Id] = DriveTree.FolderOf(from);
        }

        bool ok = true;
        try
        {
            using var writable = DriveSecurity.AllowAddingFilesTo(tree.Absolute(folder));
            foreach (var (asset, from, size) in files)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    MoveFile(folder, asset, from, size);
                    _placed[asset.Id] = folder;
                }
                catch (Exception ex) { ok = false; Logger.Warn(ex, "Moving {0} to {1} failed", DriveFolders.ForLog(from), DriveFolders.ForLog(folder)); }

                onAsset?.Invoke();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn(ex, "Could not move files into {0}", DriveFolders.ForLog(folder));
            return false;
        }

        return ok;
    }

    private void MoveFile(string folder, ImmichAsset asset, string from, long size)
    {
        string name = tree.ReserveName(folder, DriveTree.NameOf(from));
        string to = DriveTree.Combine(folder, name);
        string source = tree.Absolute(from);
        if (File.Exists(source))
        {
            bool pinned = IsPinned(source);
            string target = tree.Absolute(to);
            File.Move(source, target);
            if (pinned)
            {
                Pin(target);
            }

            CloudFolderState.MarkFileInSync(target);
        }
        else
        {
            tree.CreateFile(folder, name, asset, size);
        }

        tree.Index.MoveFile(from, to);
    }

    /// <summary>True when "Always keep on this device" covers the item, itself or through a folder above it.</summary>
    private bool IsPinned(string path)
    {
        try { return PinState.IsPinned(tree.SyncRoot, path, File.GetAttributes(path)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static void Pin(string path)
    {
        try { File.SetAttributes(path, File.GetAttributes(path) | PinState.Pinned); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn(ex, "Keeping the pin on {0} failed", path);
        }
    }

    // ── After a complete pass ───────────────────────────────────────

    /// <summary>Removes files whose photo has left the library, or now belongs in another folder.</summary>
    private void Prune()
    {
        int removed = 0;
        foreach (var (rel, assetId) in tree.Index.AllRows())
        {
            if (!IsInLibrary(rel) ||
                (_placed.TryGetValue(assetId, out string? folder) &&
                    folder.Equals(DriveTree.FolderOf(rel), StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            tree.RemoveFile(rel);
            removed++;
        }

        if (removed > 0)
        {
            Logger.Info("Pruned {0} photos from {1}", removed, DriveFolders.ForLog(root));
        }
    }

    /// <summary>
    /// Removes date folders left empty by a move or a prune. Only names this app gives, and only when
    /// nothing at all is in them.
    /// </summary>
    private void RemoveEmptyFolders()
    {
        foreach (string path in _roots.Select(tree.Absolute))
        {
            foreach (string dateFolder in FoldersNamed(path, FolderLayout.IsDateFolderName))
            {
                foreach (string month in FoldersNamed(dateFolder, FolderLayout.IsMonthInYearName))
                {
                    RemoveIfEmpty(month);
                }

                RemoveIfEmpty(dateFolder);
            }
        }
    }

    private static IEnumerable<string> FoldersNamed(string path, Func<string, bool> matches) =>
        Directory.GetDirectories(path).Where(folder => matches(Path.GetFileName(folder)));

    private static void RemoveIfEmpty(string path)
    {
        try
        {
            if (!Directory.EnumerateFileSystemEntries(path).Any())
            {
                Directory.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Debug(ex, "Could not remove the empty folder {0}", path);
        }
    }

    /// <summary>Marks the library's folder and every folder between it and the photos as complete.</summary>
    private void MarkFoldersReady()
    {
        if (_incomplete.Count > 0)
        {
            return;
        }

        tree.MarkReady(root);
        foreach (string folder in _placed.Values.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            for (string at = folder; at.Length > root.Length; at = DriveTree.FolderOf(at))
            {
                tree.MarkReady(at);
            }
        }
    }
}
