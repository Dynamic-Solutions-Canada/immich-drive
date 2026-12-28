using ImmichDrive.Models;

namespace ImmichDrive.Services;

/// <summary>
/// The <c>Explore</c> folder: a folder per named person, and per country and city, as in Immich's
/// Explore view. Every photo here is another copy of one the drive already lists, with the same id.
/// </summary>
internal sealed class ExploreFolders(ImmichClient client, DriveTree tree)
{
    /// <summary>Removes the whole folder, for a user who has turned it off.</summary>
    public void Remove() => tree.RemoveFolder(DriveFolders.Explore);

    /// <summary>
    /// Fills <c>Places</c> as country, then city. A photo with a country but no city goes in the
    /// country's folder. <paramref name="library"/> must be the user's whole timeline.
    /// </summary>
    public async Task PopulatePlacesAsync(IReadOnlyCollection<ImmichAsset> library, CancellationToken ct)
    {
        // By folder rather than by name: two names can make the same folder name.
        var places = new Dictionary<string, List<ImmichAsset>>(StringComparer.OrdinalIgnoreCase);
        foreach (var asset in library.Where(asset => !asset.IsArchived))
        {
            if (PlaceFolder(asset) is not { } place)
            {
                continue;
            }

            // The country exists even when all its photos are in cities, so it gets tidied up too.
            string country = DriveTree.Combine(DriveFolders.Places, place.Split('\\')[0]);
            places.TryAdd(country, []);
            string folder = DriveTree.Combine(DriveFolders.Places, place);
            places.TryAdd(folder, []);
            places[folder].Add(asset);
        }

        int failures = tree.Failures;
        tree.EnsureFolder(DriveFolders.Places);
        foreach (var (folder, assets) in places)
        {
            ct.ThrowIfCancellationRequested();
            await tree.MirrorAsync(folder, assets, ct);
        }

        // Places that no photo is from any more, first whole countries and then cities.
        var current = new HashSet<string>(places.Keys, StringComparer.OrdinalIgnoreCase);
        tree.RemoveOtherFolders(DriveFolders.Places, current);
        foreach (string country in current.Where(folder => DriveTree.FolderOf(folder) == DriveFolders.Places))
        {
            tree.RemoveOtherFolders(country, current);
        }

        MarkReadyUnlessFailed(DriveFolders.Places, failures);
    }

    /// <summary>The photo's folder inside <c>Places</c>, or null when Immich doesn't know where it was taken.</summary>
    private static string? PlaceFolder(ImmichAsset asset)
    {
        string?[] names = [asset.Country, asset.City];
        var folders = names.Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => DriveTree.SanitizeFolderName(name!));
        string place = string.Join('\\', folders);
        return place.Length == 0 ? null : place;
    }

    /// <summary>
    /// Fills <c>People</c> with a folder per person the user has named and not hidden. Leaves it as it
    /// is when the API key may not list people. Returns false when it has to be tried again, which for a
    /// refused key is one small request.
    /// </summary>
    public async Task<bool> PopulatePeopleAsync(CancellationToken ct)
    {
        List<ImmichClient.PersonRef>? people;
        try { people = await client.GetNamedPeopleAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { tree.Fail(ex, "Listing people"); return false; }
        if (people == null)
        {
            return false;
        }

        int failures = tree.Failures;
        tree.EnsureFolder(DriveFolders.People);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var current = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // By id, so two people with one name keep their own folder from one pass to the next.
        foreach (var person in people.OrderBy(person => person.Id, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            string name = DriveTree.Disambiguate(DriveTree.SanitizeFolderName(person.Name), names);
            string folder = DriveTree.Combine(DriveFolders.People, name);

            // Before fetching, so a failure can't make the folder look like one to remove.
            current.Add(folder);
            try
            {
                await tree.MirrorAsync(folder, await client.GetPersonAssetsAsync(person.Id, ct), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { tree.Fail(ex, $"Syncing person {person.Id}"); }
        }

        tree.RemoveOtherFolders(DriveFolders.People, current);
        MarkReadyUnlessFailed(DriveFolders.People, failures);
        return tree.Failures == failures;
    }

    private void MarkReadyUnlessFailed(string folder, int failuresBefore)
    {
        if (tree.Failures == failuresBefore)
        {
            tree.MarkReady(folder);
            tree.MarkReady(DriveFolders.Explore);
        }
    }
}
