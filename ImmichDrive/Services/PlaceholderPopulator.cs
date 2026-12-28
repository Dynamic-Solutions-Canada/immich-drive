using ImmichDrive.Models;
using System.IO;

namespace ImmichDrive.Services;

/// <summary>What the user chose to see in the drive (the Folders settings).</summary>
/// <param name="Layout">How the date folders are arranged.</param>
/// <param name="Explore">Whether the drive has an <c>Explore</c> folder.</param>
internal readonly record struct DriveContents(FolderLayout Layout, bool Explore);

/// <summary>
/// Fills the drive with online-only files that mirror Immich: <c>Photos</c> by date, <c>Albums</c>,
/// <c>Favorites</c>, <c>Explore</c> and <c>Partners</c>. Each pass is incremental and repairs itself:
/// known photos are skipped, missing files are put back without the network, and what has left Immich is
/// removed, but only when the relevant list was fetched completely. See <c>docs/cloud-files.md</c>.
/// </summary>
internal sealed class PlaceholderPopulator
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    private const string LegacyRecentFolder = "Recent";

    private readonly ImmichClient _client;
    private readonly AssetIndex _index;
    private readonly DriveContents _contents;
    private readonly DriveTree _tree;

    /// <param name="client">The connected Immich client.</param>
    /// <param name="index">The index of what is in the drive.</param>
    /// <param name="syncRootPath">The drive folder.</param>
    /// <param name="contents">What to show, from the user's settings.</param>
    /// <param name="metaCache">
    /// Sizes and names by asset id from the index before a rebuild, so it doesn't ask Immich about the
    /// whole library again. Null otherwise.
    /// </param>
    public PlaceholderPopulator(ImmichClient client, AssetIndex index, string syncRootPath, DriveContents contents,
        IReadOnlyDictionary<string, (long Size, bool IsVideo, string Name)>? metaCache = null)
    {
        _client = client;
        _index = index;
        _contents = contents;
        _tree = new DriveTree(client, index, syncRootPath, metaCache);
    }

    /// <summary>
    /// Result of a full pass. Any failure needs a retry. <paramref name="PeopleDone"/> is true when
    /// people were asked for and need nothing more until they are next due.
    /// </summary>
    public readonly record struct PopulateResult(int Processed, int Failures, bool PeopleDone);

    /// <summary>
    /// Fills the whole drive, newest photos first. Reports (processed, expected) as it goes.
    /// <paramref name="includePeople"/> also refreshes <c>Explore\People</c>, which takes several
    /// requests per person, so it isn't done on every pass.
    /// </summary>
    public async Task<PopulateResult> PopulateAsync(bool includePeople, IProgress<(int Done, int Total)>? progress = null, CancellationToken ct = default)
    {
        Prepare();
        if (Directory.Exists(_tree.Absolute(LegacyRecentFolder)))
        {
            _tree.RemoveFolder(LegacyRecentFolder);
        }

        int total = 0, done = 0;
        void OnPhoto()
        {
            done++;
            progress?.Report((done, total));
        }

        var library = await OwnPhotos().PopulateAsync(expected => total = expected, OnPhoto, ct);

        await PopulateAlbumsAsync(ct);
        await PopulateFavoritesAsync(ct);
        bool peopleDone = await PopulateExploreAsync(library, includePeople, ct);
        await PopulatePartnersAsync(ct);

        ct.ThrowIfCancellationRequested();
        if (_tree.Failures == 0 && NothingToUpload())
        {
            _tree.MarkReady("");
        }

        _tree.UpdateFolderSyncStates();

        if (total != done)
        {
            Logger.Warn("Timeline count changed or assets were skipped: {0} processed of {1} estimated", done, total);
        }

        Logger.Info("Populate complete: {0} processed, {1} indexed ({2} failures)", done, _index.Count(), _tree.Failures);
        return new PopulateResult(done, _tree.Failures, peopleDone);
    }

    /// <summary>
    /// Lightweight refresh of just the newest month: picks up freshly-added photos quickly without
    /// re-walking the whole timeline.
    /// </summary>
    public async Task PopulateNewestAsync(CancellationToken ct = default)
    {
        Prepare();
        await OwnPhotos().PopulateNewestAsync(ct);
        ct.ThrowIfCancellationRequested();
        _tree.UpdateFolderSyncStates();
    }

    private void Prepare()
    {
        _index.EnsureCreated();
        _tree.EnsureFolder("");
    }

    private DateFolders OwnPhotos() => new(_client, _tree, _contents.Layout, DriveFolders.Photos);

    /// <summary>Mirrors every album into <c>Albums\&lt;album name&gt;\</c>.</summary>
    private async Task PopulateAlbumsAsync(CancellationToken ct)
    {
        List<ImmichClient.AlbumRef> albums;
        try { albums = await _client.GetAlbumsAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { _tree.Fail(ex, "Listing albums"); return; }

        await PopulateNamedFoldersAsync(DriveFolders.Albums, albums, album => album.Name, ct,
            async (album, folder) => await _tree.MirrorAsync(folder, await _client.GetAlbumAssetsAsync(album.Id, ct), ct));
    }

    /// <summary>Mirrors each partner's library into <c>Partners\&lt;name&gt;\</c>, arranged like <c>Photos</c>.</summary>
    private async Task PopulatePartnersAsync(CancellationToken ct)
    {
        List<ImmichClient.PartnerRef> partners;
        try { partners = await _client.GetPartnersAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { _tree.Fail(ex, "Listing partners"); return; }

        await PopulateNamedFoldersAsync(DriveFolders.Partners, partners, partner => partner.Name, ct,
            (partner, folder) => new DateFolders(_client, _tree, _contents.Layout, folder, partner.Id).PopulateAsync(null, null, ct));
    }

    /// <summary>
    /// Fills one folder per item inside <paramref name="parent"/>, named after it, and removes the
    /// folders of items that are gone. An empty list changes nothing: it can also mean the request was
    /// refused. One item failing doesn't stop the others.
    /// </summary>
    private async Task PopulateNamedFoldersAsync<T>(string parent, List<T> items, Func<T, string> nameOf,
        CancellationToken ct, Func<T, string, Task> fill)
    {
        if (items.Count == 0)
        {
            return;
        }

        int failures = _tree.Failures;
        _tree.EnsureFolder(parent);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var current = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            string folder = DriveTree.Combine(parent, DriveTree.Disambiguate(DriveTree.SanitizeFolderName(nameOf(item)), names));

            // Before filling, so a failure can't make the folder look like one to remove.
            current.Add(folder);
            _tree.EnsureFolder(folder);
            try { await fill(item, folder); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { _tree.Fail(ex, $"Syncing {DriveFolders.ForLog(folder)}"); }
        }

        _tree.RemoveOtherFolders(parent, current);
        if (_tree.Failures == failures)
        {
            _tree.MarkReady(parent);
        }
    }

    /// <summary>Mirrors favorited photos into a flat <c>Favorites\</c> folder.</summary>
    private async Task PopulateFavoritesAsync(CancellationToken ct)
    {
        try
        {
            var favorites = new List<ImmichAsset>();
            foreach (var bucket in await _client.GetBucketsAsync(isFavorite: true, ct: ct))
            {
                ct.ThrowIfCancellationRequested();
                favorites.AddRange(await _client.GetBucketAssetsAsync(bucket.Raw, isFavorite: true, ct: ct));
            }

            await _tree.MirrorAsync(DriveFolders.Favorites, favorites, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { _tree.Fail(ex, "Syncing favorites"); }
    }

    /// <summary>
    /// Fills or removes <c>Explore</c>. <paramref name="library"/> is null when the timeline was
    /// incomplete; places then stay as they are. Returns true when people were refreshed.
    /// </summary>
    private async Task<bool> PopulateExploreAsync(List<ImmichAsset>? library, bool includePeople, CancellationToken ct)
    {
        var explore = new ExploreFolders(_client, _tree);
        if (!_contents.Explore)
        {
            explore.Remove();
            return false;
        }

        if (library != null)
        {
            await explore.PopulatePlacesAsync(library, ct);
        }

        return includePeople && await explore.PopulatePeopleAsync(ct);
    }

    /// <summary>False while a writable upload folder holds files still waiting to reach Immich.</summary>
    private bool NothingToUpload()
    {
        try
        {
            return !UploadFolders.All
                .Select(name => Path.Combine(_tree.SyncRoot, name))
                .Any(folder => Directory.Exists(folder) && UploadFolders.PendingFiles(folder).Any());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn(ex, "Could not inspect pending uploads before updating root state");
            return false;
        }
    }
}
