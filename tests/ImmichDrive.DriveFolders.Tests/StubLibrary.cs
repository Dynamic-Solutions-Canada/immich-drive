using System.Net;
using System.Text;
using System.Text.Json;

namespace ImmichDrive.DriveFolders.Tests;

/// <summary>
/// The part of Immich that filling the drive needs, in memory on a loopback port, in the shapes that
/// tests/fake-immich/contract recorded from a real server.
/// </summary>
internal sealed class StubLibrary : IDisposable
{
    public const string Me = "me";

    /// <summary>A photo. Change <see cref="Photos"/> between passes to act like the user in Immich.</summary>
    public sealed record Photo(string Id, string Taken, string? Name = null, string Owner = Me, bool Favorite = false,
        string? Album = null, string[]? People = null, string? City = null, string? Country = null, string Visibility = "timeline");

    private readonly HttpListener _listener;

    public string Url { get; }
    public List<Photo> Photos { get; } = [];

    /// <summary>Partner id to name.</summary>
    public Dictionary<string, string> Partners { get; } = [];

    /// <summary>Person id to name; an empty name is someone the user hasn't named.</summary>
    public Dictionary<string, string> People { get; } = [];

    /// <summary>Months ("2026-12-01") that answer with a server error.</summary>
    public HashSet<string> FailingMonths { get; } = [];

    /// <summary>A month that is listed although its last photo is gone, as when it is deleted between two requests.</summary>
    public string? EmptiedMonth { get; set; }

    /// <summary>Lists the key may not read: "albums", "partners" or "people".</summary>
    public HashSet<string> Denied { get; } = [];

    /// <summary>How often a photo was asked about by id.</summary>
    public int Lookups { get; private set; }

    public StubLibrary()
    {
        (_listener, Url) = StartOnFreePort();
        _ = ServeAsync();
    }

    /// <summary>
    /// Starts a listener on a random local port. HttpListener can't ask the system for a free one, so a port that
    /// something else holds is skipped; the last failure is thrown when ten in a row are taken.
    /// </summary>
    private static (HttpListener Listener, string Url) StartOnFreePort()
    {
        for (int attempt = 1; ; attempt++)
        {
            string url = $"http://127.0.0.1:{Random.Shared.Next(20000, 60000)}";
            var listener = new HttpListener();
            listener.Prefixes.Add(url + "/");

            try
            {
                listener.Start();
                return (listener, url);
            }
            catch (HttpListenerException) when (attempt < 10)
            {
                listener.Close();
            }
        }
    }

    public void Dispose() => _listener.Close();

    /// <summary>Replaces one photo, as an edit in Immich would.</summary>
    public void Edit(string id, Func<Photo, Photo> change)
    {
        int at = Photos.FindIndex(photo => photo.Id == id);
        Photos[at] = change(Photos[at]);
    }

    private async Task ServeAsync()
    {
        try
        {
            while (true)
            {
                var context = await _listener.GetContextAsync();
                var (status, body) = Answer(context.Request);
                byte[] data = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body));
                context.Response.StatusCode = status;
                context.Response.ContentType = "application/json";
                await context.Response.OutputStream.WriteAsync(data);
                context.Response.Close();
            }
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { }
    }

    private (int Status, object Body) Answer(HttpListenerRequest request)
    {
        string path = request.Url!.AbsolutePath["/api/".Length..];
        if (Denied.Contains(path))
        {
            return (403, new { message = "Missing required permission" });
        }

        switch (path)
        {
            case "timeline/buckets":
                var months = Select(request).GroupBy(MonthOf).Select(month => new { timeBucket = month.Key, count = month.Count() });
                if (EmptiedMonth != null)
                {
                    months = months.Append(new { timeBucket = EmptiedMonth, count = 1 });
                }

                return (200, months.OrderByDescending(month => month.timeBucket));
            case "timeline/bucket":
                string wanted = request.QueryString["timeBucket"]!;
                return FailingMonths.Contains(wanted)
                    ? (500, new { message = "Internal server error" })
                    : (200, Columns([.. Select(request).Where(photo => MonthOf(photo) == wanted)]));
            case "albums":
                return (200, Photos.Select(photo => photo.Album).OfType<string>().Distinct()
                    .Select(name => new { id = name, albumName = name }));
            case "partners":
                return (200, Partners.Select(partner => new { id = partner.Key, name = partner.Value }));
            case "people":
                return (200, new
                {
                    people = People.Select(person => new { id = person.Key, name = person.Value, isHidden = false }),
                    hasNextPage = false,
                });
            default:
                Lookups++;
                var photo = Photos.Single(one => path == "assets/" + one.Id);
                return (200, new
                {
                    id = photo.Id,
                    originalFileName = photo.Name ?? photo.Id + ".jpg",
                    type = "IMAGE",
                    exifInfo = new { fileSizeInByte = 1000 },
                });
        }
    }

    private IEnumerable<Photo> Select(HttpListenerRequest request)
    {
        var query = request.QueryString;
        if (query["albumId"] is { } album)
        {
            return Photos.Where(photo => photo.Album == album);
        }

        if (query["personId"] is { } person)
        {
            return Photos.Where(photo => photo.People?.Contains(person) == true && photo.Visibility == query["visibility"]);
        }

        string owner = query["userId"] ?? Me;
        return Photos.Where(photo => photo.Owner == owner && (query["isFavorite"] != "true" || photo.Favorite));
    }

    private static string MonthOf(Photo photo) => photo.Taken[..7] + "-01";

    private static object Columns(List<Photo> photos) => new
    {
        id = photos.Select(photo => photo.Id),
        fileCreatedAt = photos.Select(photo => photo.Taken + "T12:00:00.000Z"),
        isImage = photos.Select(_ => true),
        city = photos.Select(photo => photo.City),
        country = photos.Select(photo => photo.Country),
        visibility = photos.Select(photo => photo.Visibility),
    };
}
