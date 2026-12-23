using System.Net;
using System.Net.Http;

namespace ImmichDrive.Services;

/// <summary>
/// Puts uploaded assets into the user's Immich albums by name: an album they own with exactly that
/// name, or a new one. Albums shared by other people are never used. Not thread-safe; one
/// <see cref="UploadService"/> owns it and files one asset at a time.
/// </summary>
public sealed class AlbumFiler(ImmichClient client)
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    /// <summary>Album name to id for the current batch, or null until an album is needed.</summary>
    private Dictionary<string, string>? _albumIds;

    /// <summary>
    /// True once Immich has answered 403: the key lacks an album permission. Stays set for this
    /// connection, so the caller can stop re-sending whole files that could not be filed anyway.
    /// </summary>
    public bool Refused { get; private set; }

    /// <summary>
    /// Forgets the album list, so the next asset sees albums created, renamed or deleted in Immich
    /// since the last batch.
    /// </summary>
    public void StartBatch() => _albumIds = null;

    /// <summary>
    /// Adds an asset to the album called <paramref name="albumName"/>, creating the album when the
    /// user owns none by that name. Returns false, after logging why, when the asset did not get
    /// there; the caller keeps the local file, whose folder is the only record of the album.
    /// </summary>
    public async Task<bool> AddAsync(string assetId, string albumName)
    {
        try
        {
            string albumId = await FindOrCreateAsync(albumName);
            if (await client.AddToAlbumAsync(albumId, assetId))
            {
                return true;
            }

            Logger.Warn("Immich did not add asset {0} to its album", assetId);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Forbidden)
        {
            Refused = true;
            client.AreaRefused?.Invoke("album uploads", (int)HttpStatusCode.Forbidden);
        }
        catch (Exception ex) { Logger.Warn(ex, "Adding asset {0} to its album failed", assetId); }

        return false;
    }

    private async Task<string> FindOrCreateAsync(string albumName)
    {
        if (_albumIds == null)
        {
            var found = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var album in await client.GetOwnedAlbumsAsync())
            {
                found.TryAdd(album.Name, album.Id);   // Immich allows repeated names; use the first
            }

            _albumIds = found;
        }

        if (!_albumIds.TryGetValue(albumName, out string? id))
        {
            id = await client.CreateAlbumAsync(albumName);
            _albumIds[albumName] = id;
            Logger.Info("Created an album for uploaded files");
        }

        return id;
    }
}
