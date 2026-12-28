namespace ImmichDrive.Services;

/// <summary>
/// The parts of the drive Immich refuses because the API key lacks a permission, so the app can say
/// which one to add. Immich tells a key nothing about its own permissions, so this is learned from
/// refused requests (HTTP 403) and forgotten when the same part works again. Thread-safe.
/// </summary>
internal sealed class KeyPermissions
{
    /// <summary>One part of the drive and what the key needs for it.</summary>
    /// <param name="Area">The name <see cref="ImmichClient.AreaRefused"/> reports.</param>
    /// <param name="Permission">The permission identifiers, as Immich writes them.</param>
    /// <param name="TextKey">The catalog key naming what it is for, shared with the Connection page.</param>
    /// <param name="Folder">The folder that stays empty without it, or null when a file explains it already.</param>
    public sealed record Need(string Area, string Permission, string TextKey, string? Folder);

    /// <summary>Every permission the app can do without, in the Connection page's order.</summary>
    public static IReadOnlyList<Need> Optional { get; } =
    [
        new("albums", "album.read", "connection.albums", DriveFolders.Albums),
        new("partners", "partner.read", "connection.partners", DriveFolders.Partners),
        new("people", "person.read", "connection.people", DriveFolders.People),
        new("uploads", "asset.upload", "connection.upload", null),
        new("album uploads", "album.create, albumAsset.create", "connection.album-uploads", null),
    ];

    /// <summary>Between permissions, in <see cref="Need.Permission"/> and in the saved list.</summary>
    private const string Separator = ", ";

    private readonly Lock _lock = new();
    private readonly HashSet<string> _refused = [];

    /// <summary>What the key is known to lack, in a fixed order. Empty when nothing has been refused.</summary>
    public IReadOnlyList<Need> Missing
    {
        get
        {
            lock (_lock)
            {
                return [.. Optional.Where(need => _refused.Contains(need.Area))];
            }
        }
    }

    /// <summary>
    /// True when something is missing that the user hasn't closed the notice about. Compares single
    /// permissions, not whole lists: upload permissions are only learned when a file is uploaded, so what
    /// is known to be missing changes from one start to the next.
    /// </summary>
    /// <param name="missing">What the key lacks now (<see cref="Missing"/>).</param>
    /// <param name="dismissed">The saved permissions the user has closed the notice about.</param>
    public static bool AnyNew(IReadOnlyList<Need> missing, string dismissed) =>
        Names(missing).Except(dismissed.Split(Separator)).Any();

    /// <summary>The value to save when the user closes the notice: what was dismissed before, and what is missing now.</summary>
    public static string Dismiss(IReadOnlyList<Need> missing, string dismissed) =>
        string.Join(Separator, dismissed.Split(Separator, StringSplitOptions.RemoveEmptyEntries).Union(Names(missing)));

    private static IEnumerable<string> Names(IReadOnlyList<Need> needs) =>
        needs.SelectMany(need => need.Permission.Split(Separator));

    /// <summary>Notes that Immich refused an area for lack of a permission.</summary>
    public void Refuse(string area)
    {
        lock (_lock)
        {
            _refused.Add(area);
        }
    }

    /// <summary>
    /// Forgets the areas a sync asks for, just before one asks again. Uploads are only tried when there
    /// is a file, so those stay until the next connect.
    /// </summary>
    public void ExpectSync()
    {
        lock (_lock)
        {
            _refused.ExceptWith(Optional.Where(need => need.Folder != null).Select(need => need.Area));
        }
    }

    /// <summary>Forgets everything, for a new connection.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _refused.Clear();
        }
    }
}
