using ImmichDrive.Models;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace ImmichDrive.Services;

/// <summary>Outcome of a connection probe against the Immich server.</summary>
public enum ImmichReachability
{
    /// <summary>The server answered and accepted the API key.</summary>
    Ok,
    /// <summary>The server answered but rejected the key (revoked, mistyped, or missing user.read).</summary>
    Unauthorized,
    /// <summary>No usable answer: server down, wrong URL, DNS/TLS failure, or a timeout.</summary>
    Unreachable,
}

/// <summary>
/// Thin Immich REST client: <c>x-api-key</c> auth, timeline enumeration, per-asset metadata,
/// thumbnails, and ranged original downloads. Deliberately WinUI-free and reflection-light
/// (uses <see cref="JsonDocument"/>, not typed deserialization) so it can be linked into the
/// thumbnail shell extension and stay trim-safe. See <c>docs/immich-api.md</c>.
/// </summary>
public sealed class ImmichClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly X509Certificate2? _clientCertificate;

    /// <summary>The normalized API base, e.g. <c>https://photos.example.com/api</c>.</summary>
    public string ApiBase { get; }

    /// <summary>
    /// Called with the area ("albums", "partners", "people", "uploads") and the HTTP status when the
    /// server answers with an error that the method otherwise turns into an empty list or null. A 403 usually
    /// means the key lacks that area's permission. Optional; this class stays free of logging so the
    /// thumbnail provider can link it, and the app wires this to its log.
    /// </summary>
    public Action<string, int>? AreaRefused { get; init; }

    /// <param name="serverUrl">The Immich server address, with or without the trailing <c>/api</c>.</param>
    /// <param name="apiKey">Sent as <c>x-api-key</c> on every request.</param>
    /// <param name="timeout">Per-request timeout; 100 seconds when null.</param>
    /// <param name="clientCertificateThumbprint">
    /// The client certificate (mTLS) to present, from Current User > Personal, or null or empty for
    /// none. When set, the address must be https:// and redirects are not followed. Throws
    /// <see cref="ClientCertificateException"/> when the certificate cannot be used, rather than
    /// connecting without it.
    /// </param>
    public ImmichClient(string serverUrl, string apiKey, TimeSpan? timeout = null, string? clientCertificateThumbprint = null)
    {
        ApiBase = NormalizeApiBase(serverUrl);
        var handler = new HttpClientHandler { ClientCertificateOptions = ClientCertificateOption.Manual };
        try
        {
            if (!string.IsNullOrWhiteSpace(clientCertificateThumbprint))
            {
                if (!Uri.TryCreate(ApiBase, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                {
                    throw new ClientCertificateException(ClientCertificateProblem.RequiresHttps);
                }

                // Keep the selected client identity and API key on the configured server.
                handler.AllowAutoRedirect = false;
                _clientCertificate = ClientCertificates.Load(clientCertificateThumbprint);
                handler.ClientCertificates.Add(_clientCertificate);
            }
            // Default Windows server certificate and hostname verification remain enabled.
            _http = new HttpClient(handler) { Timeout = timeout ?? TimeSpan.FromSeconds(100) };
        }
        catch
        {
            handler.Dispose();
            _clientCertificate?.Dispose();
            throw;
        }
        _http.DefaultRequestHeaders.Add("x-api-key", apiKey);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    /// <summary>Strips a trailing slash and ensures exactly one <c>/api</c> suffix.</summary>
    public static string NormalizeApiBase(string serverUrl)
    {
        string s = (serverUrl ?? "").Trim().TrimEnd('/');
        if (s.Length == 0)
        {
            return s;
        }

        if (!s.EndsWith("/api", StringComparison.OrdinalIgnoreCase))
        {
            s += "/api";
        }

        return s;
    }

    /// <summary>
    /// Pings <c>/users/me</c> and reports whether the server answered and accepted the key.
    /// Never throws (except on caller cancellation); the two failure modes are deliberately
    /// distinguished so the UI can say "server is down" (retry later) rather than
    /// "check your API key" (the user has to act). See <see cref="ImmichReachability"/>.
    /// </summary>
    public async Task<(ImmichReachability Reachability, string? User)> ProbeAsync(CancellationToken ct = default)
    {
        try
        {
            using var resp = await _http.GetAsync($"{ApiBase}/users/me", ct);
            if (resp.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            {
                return (ImmichReachability.Unauthorized, null);
            }

            if (!resp.IsSuccessStatusCode)
            {
                return (ImmichReachability.Unreachable, null);
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var root = doc.RootElement;
            return (ImmichReachability.Ok, GetStr(root, "name") ?? GetStr(root, "email") ?? "(connected)");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return (ImmichReachability.Unreachable, null); }
    }

    /// <summary>Verifies the URL + key by calling <c>/users/me</c>. Returns the display name, or null.</summary>
    public async Task<string?> TestConnectionAsync(CancellationToken ct = default) =>
        (await ProbeAsync(ct)).User;

    /// <summary>One month bucket: the raw API key (passed back verbatim), its parsed date, and count.</summary>
    public readonly record struct BucketRef(string Raw, DateTimeOffset Date, int Count);

    private static string BucketQuery(string? userId, bool? isFavorite, string? albumId = null, string? personId = null)
    {
        // Like Immich's own person page: archived photos are left out.
        if (!string.IsNullOrEmpty(personId))
        {
            return "size=MONTH&isTrashed=false&visibility=timeline&personId=" + Uri.EscapeDataString(personId);
        }

        // An album timeline is scoped by albumId alone: the isArchived/isTrashed filters would drop
        // assets the album legitimately contains, so its count wouldn't match the album's assetCount.
        if (!string.IsNullOrEmpty(albumId))
        {
            return "size=MONTH&albumId=" + Uri.EscapeDataString(albumId);
        }

        string q = "size=MONTH&isTrashed=false&isArchived=false";
        if (!string.IsNullOrEmpty(userId))
        {
            q += "&userId=" + Uri.EscapeDataString(userId);
        }

        if (isFavorite == true)
        {
            q += "&isFavorite=true";
        }

        return q;
    }

    /// <summary>Month buckets, newest first. <paramref name="userId"/> targets a partner's library;
    /// <paramref name="isFavorite"/> restricts to favorites; <paramref name="albumId"/> scopes to one album and
    /// <paramref name="personId"/> to one person.</summary>
    public async Task<List<BucketRef>> GetBucketsAsync(string? userId = null, bool? isFavorite = null, string? albumId = null, string? personId = null, CancellationToken ct = default)
    {
        var result = new List<BucketRef>();
        using var resp = await _http.GetAsync($"{ApiBase}/timeline/buckets?{BucketQuery(userId, isFavorite, albumId, personId)}", ct);
        resp.EnsureSuccessStatusCode();
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);

        foreach (var el in doc.RootElement.EnumerateArray())
        {
            string? tb = el.TryGetProperty("timeBucket", out var t) ? t.GetString() : null;
            int count = el.TryGetProperty("count", out var c) && c.TryGetInt32(out var ci) ? ci : 0;
            if (tb != null && DateTimeOffset.TryParse(tb, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var dto))
            {
                result.Add(new BucketRef(tb, dto, count));
            }
        }
        // Newest first (the API usually returns this order already).
        result.Sort((a, b) => b.Date.CompareTo(a.Date));
        return result;
    }

    /// <summary>
    /// Assets in a month bucket, normalized from either the columnar (struct-of-arrays) or
    /// the legacy array response shape. <paramref name="rawTimeBucket"/> MUST be the exact key
    /// returned by <see cref="GetBucketsAsync"/>: reformatting it (e.g. shifting to UTC) makes
    /// the server return an empty bucket.
    /// </summary>
    public async Task<List<ImmichAsset>> GetBucketAssetsAsync(string rawTimeBucket, string? userId = null, bool? isFavorite = null, string? albumId = null, string? personId = null, CancellationToken ct = default)
    {
        string url = $"{ApiBase}/timeline/bucket?{BucketQuery(userId, isFavorite, albumId, personId)}&timeBucket={Uri.EscapeDataString(rawTimeBucket)}";
        using var resp = await _http.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var root = doc.RootElement;

        return root.ValueKind == JsonValueKind.Array
            ? ParseLegacyArray(root)
            : ParseColumnar(root);
    }

    private static List<ImmichAsset> ParseLegacyArray(JsonElement arr)
    {
        var list = new List<ImmichAsset>();
        foreach (var el in arr.EnumerateArray())
        {
            var a = new ImmichAsset
            {
                Id = GetStr(el, "id") ?? "",
                Type = GetStr(el, "type") ?? "IMAGE",
                OriginalFileName = GetStr(el, "originalFileName") ?? "",
                IsArchived = IsArchive(GetStr(el, "visibility")),
            };
            if (DateTimeOffset.TryParse(GetStr(el, "fileCreatedAt"), out var dto))
            {
                a.FileCreatedAt = dto;
            }

            if (el.TryGetProperty("exifInfo", out var exif) && exif.ValueKind == JsonValueKind.Object)
            {
                a.City = GetStr(exif, "city");
                a.Country = GetStr(exif, "country");
                if (exif.TryGetProperty("fileSizeInByte", out var sz) && sz.TryGetInt64(out var szv))
                {
                    a.FileSizeBytes = szv;
                }
            }

            if (!string.IsNullOrEmpty(a.Id))
            {
                list.Add(a);
            }
        }
        return list;
    }

    private static List<ImmichAsset> ParseColumnar(JsonElement obj)
    {
        var list = new List<ImmichAsset>();
        if (!obj.TryGetProperty("id", out var ids) || ids.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        var idArr = ids.EnumerateArray().ToArray();
        string[]? created = GetArray(obj, "fileCreatedAt");
        JsonElement[]? isImage = GetRawArray(obj, "isImage");
        string?[]? names = GetNullableArray(obj, "originalFileName"); // present in some versions
        JsonElement[]? durations = GetRawArray(obj, "duration");
        string?[]? cities = GetNullableArray(obj, "city");
        string?[]? countries = GetNullableArray(obj, "country");
        string?[]? visibilities = GetNullableArray(obj, "visibility");

        for (int i = 0; i < idArr.Length; i++)
        {
            var a = new ImmichAsset { Id = idArr[i].GetString() ?? "" };
            if (a.Id.Length == 0)
            {
                continue;
            }

            if (created != null && i < created.Length && DateTimeOffset.TryParse(created[i], out var dto))
            {
                a.FileCreatedAt = dto;
            }

            bool image = true;
            if (isImage != null && i < isImage.Length && isImage[i].ValueKind == JsonValueKind.False)
            {
                image = false;
            }
            else if (durations != null && i < durations.Length && durations[i].ValueKind == JsonValueKind.String &&
                     durations[i].GetString() is { Length: > 0 } d && d != "0:00:00.00000")
            {
                image = false;
            }

            a.Type = image ? "IMAGE" : "VIDEO";

            if (names != null && i < names.Length && !string.IsNullOrEmpty(names[i]))
            {
                a.OriginalFileName = names[i]!;
            }

            a.City = cities?.ElementAtOrDefault(i);
            a.Country = countries?.ElementAtOrDefault(i);
            a.IsArchived = IsArchive(visibilities?.ElementAtOrDefault(i));

            list.Add(a);
        }
        return list;
    }

    /// <summary>True for Immich's "archive" visibility.</summary>
    private static bool IsArchive(string? visibility) =>
        string.Equals(visibility, "archive", StringComparison.OrdinalIgnoreCase);

    /// <summary>A partner who shares their library with this user.</summary>
    public readonly record struct PartnerRef(string Id, string Name);

    /// <summary>Partners who share their library with the current user.</summary>
    public async Task<List<PartnerRef>> GetPartnersAsync(CancellationToken ct = default)
    {
        var result = new List<PartnerRef>();
        using var resp = await _http.GetAsync($"{ApiBase}/partners?direction=shared-with", ct);
        if (!resp.IsSuccessStatusCode)
        {
            AreaRefused?.Invoke("partners", (int)resp.StatusCode);
            return result;
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var el in doc.RootElement.EnumerateArray())
        {
            string? id = GetStr(el, "id");
            string name = GetStr(el, "name") ?? GetStr(el, "email") ?? "Partner";
            if (!string.IsNullOrEmpty(id))
            {
                result.Add(new PartnerRef(id, name));
            }
        }
        return result;
    }

    /// <summary>One Immich album.</summary>
    public readonly record struct AlbumRef(string Id, string Name);

    /// <summary>All albums (id + name).</summary>
    public async Task<List<AlbumRef>> GetAlbumsAsync(CancellationToken ct = default)
    {
        var result = new List<AlbumRef>();
        using var resp = await _http.GetAsync($"{ApiBase}/albums", ct);
        if (!resp.IsSuccessStatusCode)
        {
            AreaRefused?.Invoke("albums", (int)resp.StatusCode);
            return result;
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var el in doc.RootElement.EnumerateArray())
        {
            string? id = GetStr(el, "id");
            string? name = GetStr(el, "albumName");
            if (!string.IsNullOrEmpty(id))
            {
                result.Add(new AlbumRef(id, name ?? "Album"));
            }
        }
        return result;
    }

    /// <summary>
    /// Assets of an album, newest first. Immich v3 dropped the embedded <c>assets</c> array from
    /// <c>GET /albums/{id}</c> (even with <c>withoutAssets=false</c>), so the source is now the
    /// album-scoped timeline (<c>/timeline/bucket?albumId=</c>). That payload is columnar: it carries
    /// no size and usually no name, so the caller resolves those from the index (the album asset's
    /// timeline copy) or enriches over the network.
    /// </summary>
    public async Task<List<ImmichAsset>> GetAlbumAssetsAsync(string albumId, CancellationToken ct = default)
    {
        var all = new List<ImmichAsset>();
        var buckets = await GetBucketsAsync(albumId: albumId, ct: ct);
        foreach (var b in buckets)
        {
            ct.ThrowIfCancellationRequested();
            all.AddRange(await GetBucketAssetsAsync(b.Raw, albumId: albumId, ct: ct));
        }
        return all;
    }

    /// <summary>A person Immich has recognised and the user has named.</summary>
    public readonly record struct PersonRef(string Id, string Name);

    /// <summary>
    /// The people the user has named and not hidden, or null when the server refuses the request (a key
    /// without <c>person.read</c>). Null is not "nobody": the caller must leave existing folders alone.
    /// </summary>
    public async Task<List<PersonRef>?> GetNamedPeopleAsync(CancellationToken ct = default)
    {
        const int pageSize = 1000;   // the most Immich allows
        var result = new List<PersonRef>();
        for (int page = 1; ; page++)
        {
            using var resp = await _http.GetAsync($"{ApiBase}/people?page={page}&size={pageSize}&withHidden=false", ct);
            if (!resp.IsSuccessStatusCode)
            {
                AreaRefused?.Invoke("people", (int)resp.StatusCode);
                return null;
            }

            using var doc = await ReadJsonAsync(resp, ct);
            if (!doc.RootElement.TryGetProperty("people", out var people) || people.ValueKind != JsonValueKind.Array)
            {
                throw new JsonException("Immich returned no list of people");
            }

            foreach (var el in people.EnumerateArray())
            {
                string? id = GetStr(el, "id");
                string name = GetStr(el, "name")?.Trim() ?? "";
                if (!string.IsNullOrEmpty(id) && name.Length > 0 && !IsTrue(el, "isHidden"))
                {
                    result.Add(new PersonRef(id, name));
                }
            }

            if (!IsTrue(doc.RootElement, "hasNextPage"))
            {
                return result;
            }
        }
    }

    /// <summary>
    /// The photos a person is in. Fetches a few months at a time: a person can span hundreds. Throws if
    /// any month fails, so a partial list is never mistaken for the whole one.
    /// </summary>
    public async Task<List<ImmichAsset>> GetPersonAssetsAsync(string personId, CancellationToken ct = default)
    {
        const int monthsAtOnce = 4;
        var buckets = await GetBucketsAsync(personId: personId, ct: ct);
        var months = new List<ImmichAsset>[buckets.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, buckets.Count),
            new ParallelOptions { MaxDegreeOfParallelism = monthsAtOnce, CancellationToken = ct },
            async (i, token) => months[i] = await GetBucketAssetsAsync(buckets[i].Raw, personId: personId, ct: token));
        return [.. months.SelectMany(month => month)];
    }

    /// <summary>Fills <see cref="ImmichAsset.OriginalFileName"/> / size from <c>/assets/{id}</c>.</summary>
    public async Task EnrichAsync(ImmichAsset a, CancellationToken ct = default)
    {
        try
        {
            using var resp = await _http.GetAsync($"{ApiBase}/assets/{a.Id}", ct);
            if (!resp.IsSuccessStatusCode)
            {
                return;
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var el = doc.RootElement;
            if (string.IsNullOrEmpty(a.OriginalFileName))
            {
                a.OriginalFileName = GetStr(el, "originalFileName") ?? a.OriginalFileName;
            }

            if (a.FileSizeBytes == 0 && el.TryGetProperty("exifInfo", out var exif) && exif.ValueKind == JsonValueKind.Object &&
                exif.TryGetProperty("fileSizeInByte", out var sz) && sz.TryGetInt64(out var szv))
            {
                a.FileSizeBytes = szv;
            }
        }
        catch { /* best effort */ }
    }

    /// <summary>
    /// The albums the current user owns. Albums other people share with them are left out. Unlike
    /// <see cref="GetAlbumsAsync"/>, throws when the server refuses the request: a caller about to
    /// create a missing album must never mistake "not allowed to look" for "no such album".
    /// </summary>
    public async Task<List<AlbumRef>> GetOwnedAlbumsAsync(CancellationToken ct = default)
    {
        using var meDoc = await GetJsonAsync($"{ApiBase}/users/me", ct);
        string? userId = GetStr(meDoc.RootElement, "id");

        using var doc = await GetJsonAsync($"{ApiBase}/albums", ct);
        var result = new List<AlbumRef>();
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            string? id = GetStr(el, "id");
            string? name = GetStr(el, "albumName");

            // An entry without an owner counts as the user's: skipping it would create the album again.
            string? ownerId = AlbumOwnerId(el);
            if (!string.IsNullOrEmpty(id) && name != null && (ownerId == null || ownerId == userId))
            {
                result.Add(new AlbumRef(id, name));
            }
        }
        return result;
    }

    /// <summary>
    /// The owner's user id from an album list entry: <c>ownerId</c> before Immich v3, and the
    /// <c>albumUsers</c> entry whose role is "owner" since. Null when neither is present.
    /// </summary>
    private static string? AlbumOwnerId(JsonElement album)
    {
        if (GetStr(album, "ownerId") is { } ownerId)
        {
            return ownerId;
        }

        if (!album.TryGetProperty("albumUsers", out var users) || users.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var entry in users.EnumerateArray())
        {
            if (GetStr(entry, "role") == "owner" && entry.TryGetProperty("user", out var user))
            {
                return GetStr(user, "id");
            }
        }
        return null;
    }

    /// <summary>Creates an empty album owned by the current user and returns its id. Throws when refused.</summary>
    public async Task<string> CreateAlbumAsync(string name, CancellationToken ct = default)
    {
        using var content = JsonBody(writer => writer.WriteString("albumName", name));
        using var resp = await _http.PostAsync($"{ApiBase}/albums", content, ct);
        using var doc = await ReadJsonAsync(resp, ct);
        return GetStr(doc.RootElement, "id") ?? throw new JsonException("Immich returned no id for the new album");
    }

    /// <summary>
    /// Adds an asset to an album. True when the asset is in the album afterwards, including when it
    /// already was. Throws when the server refuses the whole request.
    /// </summary>
    public async Task<bool> AddToAlbumAsync(string albumId, string assetId, CancellationToken ct = default)
    {
        using var content = JsonBody(writer =>
        {
            writer.WriteStartArray("ids");
            writer.WriteStringValue(assetId);
            writer.WriteEndArray();
        });
        using var resp = await _http.PutAsync($"{ApiBase}/albums/{Uri.EscapeDataString(albumId)}/assets", content, ct);
        using var doc = await ReadJsonAsync(resp, ct);

        // One result per asset: { id, success, error? }, where error "duplicate" means already there.
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            bool added = el.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.True;
            if (added || GetStr(el, "error") == "duplicate")
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>GETs a URL as JSON; throws <see cref="HttpRequestException"/> with the status on an error answer.</summary>
    private async Task<JsonDocument> GetJsonAsync(string url, CancellationToken ct)
    {
        using var resp = await _http.GetAsync(url, ct);
        return await ReadJsonAsync(resp, ct);
    }

    /// <summary>Reads a response as JSON; throws <see cref="HttpRequestException"/> with the status on an error answer.</summary>
    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        resp.EnsureSuccessStatusCode();
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }

    /// <summary>A JSON object body; <paramref name="writeProperties"/> writes what goes inside the braces.</summary>
    private static ByteArrayContent JsonBody(Action<Utf8JsonWriter> writeProperties)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writeProperties(writer);
            writer.WriteEndObject();
        }

        var content = new ByteArrayContent(buffer.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    /// <summary>
    /// Uploads a local file to Immich. Returns the asset's id, which for a file Immich already has is
    /// the existing asset's, or null when the upload failed. A success status without an id (a
    /// proxy's login page, for example) counts as a failure, so the caller keeps the local file.
    /// </summary>
    public async Task<string?> UploadAssetAsync(string filePath, CancellationToken ct = default)
    {
        try
        {
            var info = new FileInfo(filePath);
            using var fileStream = File.OpenRead(filePath);
            using var content = new MultipartFormDataContent();
            var fileContent = new StreamContent(fileStream);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            content.Add(fileContent, "assetData", info.Name);
            content.Add(new StringContent($"ImmichDrive-{info.Name}-{info.Length}-{info.LastWriteTimeUtc.Ticks}"), "deviceAssetId");
            content.Add(new StringContent("ImmichDrive"), "deviceId");
            content.Add(new StringContent(info.CreationTimeUtc.ToString("o")), "fileCreatedAt");
            content.Add(new StringContent(info.LastWriteTimeUtc.ToString("o")), "fileModifiedAt");

            using var resp = await _http.PostAsync($"{ApiBase}/assets", content, ct);
            if (resp.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                AreaRefused?.Invoke("uploads", (int)resp.StatusCode);
                return null;
            }

            using var doc = await ReadJsonAsync(resp, ct);
            return GetStr(doc.RootElement, "id") is { Length: > 0 } id ? id : null;
        }
        catch { return null; }
    }

    /// <summary>Small thumbnail bytes for an asset. <paramref name="size"/> is "thumbnail" or "preview".</summary>
    public async Task<byte[]?> GetThumbnailBytesAsync(string assetId, string size = "preview", CancellationToken ct = default)
    {
        try
        {
            using var resp = await _http.GetAsync($"{ApiBase}/assets/{assetId}/thumbnail?size={size}", ct);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            return await resp.Content.ReadAsByteArrayAsync(ct);
        }
        catch { return null; }
    }

    /// <summary>
    /// Opens the original asset stream for hydration. When <paramref name="offset"/>/<paramref name="length"/>
    /// are given, sends an HTTP Range request so we can satisfy partial cfapi fetches.
    /// Caller disposes the returned response.
    /// </summary>
    public async Task<HttpResponseMessage> GetOriginalAsync(string assetId, long? offset = null, long? length = null, CancellationToken ct = default)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, $"{ApiBase}/assets/{assetId}/original");
        if (offset is { } o)
        {
            long end = length is { } l && l > 0 ? o + l - 1 : long.MaxValue;
            req.Headers.Range = new RangeHeaderValue(o, end == long.MaxValue ? null : end);
        }
        return await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    // ── JSON helpers ────────────────────────────────────────────────
    private static string? GetStr(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool IsTrue(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static string[]? GetArray(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Select(e => e.GetString() ?? "").ToArray() : null;

    private static string?[]? GetNullableArray(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : null).ToArray() : null;

    private static JsonElement[]? GetRawArray(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().ToArray() : null;

    public void Dispose()
    {
        _http.Dispose();
        _clientCertificate?.Dispose();
    }
}
