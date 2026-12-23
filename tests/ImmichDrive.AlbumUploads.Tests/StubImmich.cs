using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ImmichDrive.AlbumUploads.Tests;

/// <summary>
/// The part of Immich that uploading into albums needs, in memory on a loopback port. The answers copy
/// the shapes and status codes recorded from a real server in tests/fake-immich/contract. Uploading
/// the same bytes twice gives the same asset, as Immich's checksum does.
/// </summary>
internal sealed class StubImmich : IDisposable
{
    public const string Me = "user-me";
    public const string SomeoneElse = "user-else";

    private readonly HttpListener _listener = new();
    private readonly Dictionary<string, string> _assetByHash = [];

    /// <summary>An album with its owner and the assets in it.</summary>
    public sealed record Album(string Id, string Name, string Owner, HashSet<string> Assets);

    public string Url { get; }
    public List<Album> Albums { get; } = [];

    /// <summary>How many times each endpoint was called, by "METHOD /path" with ids left out.</summary>
    public Dictionary<string, int> Calls { get; } = [];

    /// <summary>Permissions the key lacks; those requests get Immich's 403.</summary>
    public HashSet<string> Denied { get; } = [];

    /// <summary>True for the album shape before Immich v3 (ownerId), false for v3's albumUsers.</summary>
    public bool OldAlbumShape { get; set; }

    /// <summary>True to answer uploads like a proxy's login page: 200 with HTML.</summary>
    public bool LoginPage { get; set; }

    public int AssetCount => _assetByHash.Count;

    public StubImmich()
    {
        int port = Random.Shared.Next(20000, 60000);
        Url = $"http://127.0.0.1:{port}";
        _listener.Prefixes.Add(Url + "/");
        _listener.Start();
        _ = ServeAsync();
    }

    public int Count(string call) => Calls.GetValueOrDefault(call);

    public Album Add(string name, string owner)
    {
        var album = new Album($"album-{Albums.Count + 1}", name, owner, []);
        Albums.Add(album);
        return album;
    }

    public void Dispose() => _listener.Close();

    /// <summary>Answers one request at a time, which is enough for one uploading service.</summary>
    private async Task ServeAsync()
    {
        try
        {
            while (true)
            {
                var context = await _listener.GetContextAsync();
                var (status, body, type) = await AnswerAsync(context.Request);
                byte[] data = Encoding.UTF8.GetBytes(body);
                context.Response.StatusCode = status;
                context.Response.ContentType = type;
                await context.Response.OutputStream.WriteAsync(data);
                context.Response.Close();
            }
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { }
    }

    private async Task<(int Status, string Body, string Type)> AnswerAsync(HttpListenerRequest request)
    {
        using var buffer = new MemoryStream();
        await request.InputStream.CopyToAsync(buffer);
        string[] path = request.Url!.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);   // api, area, id, part
        string call = request.HttpMethod + " /" + path[1] + (path.Length > 3 ? "/" + path[3] : "");
        Calls[call] = Count(call) + 1;

        string? permission = call switch
        {
            "POST /assets" => "asset.upload",
            "GET /albums" => "album.read",
            "POST /albums" => "album.create",
            "PUT /albums/assets" => "albumAsset.create",
            _ => null,
        };
        if (permission != null && Denied.Contains(permission))
        {
            return Json(403, new { message = "Missing required permission: " + permission });
        }

        switch (call)
        {
            case "GET /users":
                return Json(200, new { id = Me, name = "Test User" });
            case "POST /assets":
                return LoginPage ? (200, "<html>Sign in</html>", "text/html") : Upload(buffer.ToArray());
            case "GET /albums":
                return Json(200, Albums.Select(Describe));
            case "POST /albums":
                using (var doc = JsonDocument.Parse(buffer.ToArray()))
                {
                    var album = Add(doc.RootElement.GetProperty("albumName").GetString()!, Me);
                    return Json(201, Describe(album));
                }
            case "PUT /albums/assets":
                using (var doc = JsonDocument.Parse(buffer.ToArray()))
                {
                    var album = Albums.Single(a => a.Id == path[2]);
                    var results = doc.RootElement.GetProperty("ids").EnumerateArray().Select(e => e.GetString()!)
                        .Select(id => album.Assets.Add(id)
                            ? (object)new { id, success = true }
                            : new { id, success = false, error = "duplicate" }).ToList();
                    return Json(200, results);
                }
            default:
                return Json(404, new { message = "Not found" });
        }
    }

    /// <summary>201 for new bytes, 200 with the first asset's id for bytes already here.</summary>
    private (int, string, string) Upload(byte[] multipart)
    {
        // The boundary differs on every request, so hash the file part's bytes only.
        string text = Encoding.Latin1.GetString(multipart);
        int start = text.IndexOf("\r\n\r\n", text.IndexOf("assetData", StringComparison.Ordinal), StringComparison.Ordinal) + 4;
        int end = text.IndexOf("\r\n--", start, StringComparison.Ordinal);
        string hash = Convert.ToHexString(SHA1.HashData(multipart.AsSpan(start, end - start)));
        if (_assetByHash.TryGetValue(hash, out string? known))
        {
            return Json(200, new { id = known, status = "duplicate" });
        }

        string id = $"asset-{_assetByHash.Count + 1}";
        _assetByHash[hash] = id;
        return Json(201, new { id, status = "created" });
    }

    private object Describe(Album album) => OldAlbumShape
        ? new { id = album.Id, albumName = album.Name, assetCount = album.Assets.Count, ownerId = album.Owner }
        : new
        {
            id = album.Id,
            albumName = album.Name,
            assetCount = album.Assets.Count,
            albumUsers = album.Owner == Me
                ? new[] { new { user = new { id = Me }, role = "owner" } }
                : [new { user = new { id = Me }, role = "editor" }, new { user = new { id = album.Owner }, role = "owner" }],
        };

    private static (int, string, string) Json(int status, object body) =>
        (status, JsonSerializer.Serialize(body), "application/json");
}
