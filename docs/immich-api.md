> **Scope:** Every Immich REST endpoint the app calls, with parameters, auth, permissions and response shapes.
> **Governs:** `ImmichDrive/Services/ImmichClient.cs`, `ImmichDrive/Models/ImmichAsset.cs`

# Immich REST API: surface used by ImmichDrive

Base URL is the user's server with `/api` appended (e.g. `https://photos.example.com/api`).

## Authentication

All requests send the header **`x-api-key: <API_KEY>`**. The user creates the key in Immich under *Account Settings → API Keys*. Also send `Accept: application/json` for JSON endpoints.

Validate the key/URL with `GET /api/users/me` (200 + a user object); see `ImmichClient.ProbeAsync`, behind the "Test connection" button, the connect path, and the offline watchdog. (`GET /api/server/ping` returns `{ "res": "pong" }` but does not verify the key, so prefer `users/me`.) `ProbeAsync` maps the response to `Ok` / `Unauthorized` (401/403, including missing `user.read`; the user must fix the key) / `Unreachable` (anything else, including transport failures); `DriveManager` treats those as two very different states, so keep the distinction when adding callers.

## API key permissions

The minimum for browsing photos with thumbnails and opening originals is `user.read`, `asset.read`, `asset.view`, and `asset.download`. Add `album.read` for Albums, `partner.read` for Partners, `person.read` for `Explore\People`, and `asset.upload` for the Upload folder. `Upload\Albums` needs `album.create` and `albumAsset.create` besides `album.read` and `asset.upload`. All ten cover all app features; no delete, update, API key management, or admin permissions are used.

| Endpoint | Permission |
| --- | --- |
| `GET /api/users/me` | `user.read` |
| `GET /api/timeline/buckets`, `GET /api/timeline/bucket` | `asset.read` |
| `GET /api/assets/{id}` | `asset.read` |
| `GET /api/assets/{id}/thumbnail` | `asset.view` |
| `GET /api/assets/{id}/original` | `asset.download` |
| `GET /api/albums` | `album.read` |
| `GET /api/partners` | `partner.read` |
| `GET /api/people` | `person.read` |
| `POST /api/assets` | `asset.upload` |
| `POST /api/albums` | `album.create` |
| `PUT /api/albums/{id}/assets` | `albumAsset.create` |

Verified against [Immich's controllers](https://github.com/immich-app/immich/tree/main/server/src/controllers) and [permission enum](https://github.com/immich-app/immich/blob/main/server/src/enum.ts). Recheck these declarations when changing endpoints; timeline endpoints are internal APIs.

`user.read` is required by every connection probe, even for a read-only library key. A 401/403 can mean an incorrect/revoked key or missing `user.read`. The Connection page uses `ProbeAsync` to distinguish that rejection from an unreachable server and shows the permission checklist beside the key. A successful Test connection checks only `/users/me`, not permission coverage for other features. Without `asset.upload`, upload failures leave local files in Upload for retry; omitting album, partner or person permissions prevents those mirrors. If the key is rejected (401) during a sync, `DriveManager` moves the drive to the same "key rejected" error state, logs one line, and skips the periodic polls until **Try again** or **Connect** reconnects with the current key, instead of logging the same 401 on every poll. A 403 is a missing permission for one area, not a bad key: the album and partner lists come back empty and the people list null (`ImmichClient.AreaRefused` reports them, and a refused upload), a timeline 403 becomes a sync issue, and each area is logged once per connection while the rest of the drive keeps working. `KeyPermissions` turns those into the notice on the Home and Connection pages and the note in the empty folder. Immich has no request that tells a key its own permissions, so a missing one is known only after it is refused. The notice links to `<server>/user-settings?isOpen=api-keys`, which opens the API Keys section (checked in the web source of v1.137, v2.7.5 and v3.4.3).

## Optional client certificates (mTLS)

For servers behind a proxy that requires a client certificate (nginx, Caddy, Cloudflare Access), the Connection page offers the usable certificates in Windows' Current User > Personal store. `ClientCertificates` lists those that are in date, have a private key and allow client authentication: when an enhanced key usage extension is present it must name Client Authentication, as HttpClient requires; "any purpose" alone is not enough. The app never picks a certificate by itself. Settings keep only the thumbprint; the private key stays in the Windows store and is never exported.

`ImmichClient` presents the selected certificate on every request: the connection test, sync, uploads, opening files and the thumbnail provider. A selected certificate that is missing, expired or unusable fails with `ClientCertificateException` instead of connecting without it, and so does an `http://` address. Server certificate checks stay as they are. Redirects are not followed while a certificate is selected, so the certificate and the API key go only to the configured address; users enter the server's final address. With no certificate selected, nothing changes. After a renewal, the user refreshes the list, selects the new certificate and connects again.

Certificates whose key asks for anything when used are not supported: strong private key protection (a password, or a confirmation), smart cards and other PINs. Explorer's thumbnails are fetched in a background process, so each one would raise its own prompt, and most time out. `ClientCertificateKeyCheck` (main app only) refuses such a certificate when it is picked, without saving it, and again before Test connection and Connect. It opens the key and makes one throwaway signature with Windows' silent flags, which fail with `NTE_SILENT_CONTEXT` when the key would prompt, and it also reads the CNG key's UI policy and whether the key is on removable hardware, since a PIN entered earlier in the same process can be cached.

Checked in the Windows 11 test VM on Dec 1, 2026, with keys created there: a CNG key with a password, a CNG key that asks only for confirmation and a legacy CSP key with medium protection were all refused, with the UI policy read and, separately, with the silent signature alone; unprotected RSA, ECDSA and legacy CSP keys passed; and no prompt appeared during any check. Not checked: smart cards, Windows Hello and TPM-backed keys, which have no test hardware.

Also checked in that VM, the same day, through a Caddy proxy requiring a client certificate in front of the fake Immich server: with a plain certificate the drive connected and synced, Explorer showed thumbnails through the thumbnail provider, and opening the 12 MB photo downloaded it in full. A certificate from another CA gave "Could not connect" with the certificate hint on Test connection and "Can't reach the Immich server" on Connect, since a refused handshake looks like an unreachable server; a removed certificate gave the "wasn't found" message and the picker showed it as not found.

`tests/ImmichDrive.ClientCertificates.Tests` checks the certificate filter and runs `ImmichClient` against a local proxy that requires a client certificate; its README says what it leaves out.

## Timeline (the source of the date layout)

1. **Buckets**: `GET /api/timeline/buckets?size=MONTH` Optional: `isArchived=false`, `isFavorite`, `isTrashed=false`, `withPartners`, `withStacked`. Returns an array of `{ timeBucket: "2026-06-01T00:00:00.000Z", count: N }`, **newest first**.

2. **Bucket contents**: `GET /api/timeline/bucket?size=MONTH&timeBucket=<key>` ⚠️ **Pass the `timeBucket` key back EXACTLY as returned by `/buckets`** (e.g. `2026-06-01` or `2026-06-01T00:00:00.000Z`). Do **not** re-parse to a `DateTimeOffset` and reformat to UTC: a non-midnight-UTC value like `2026-06-01T04:00:00.000Z` returns **0 assets** (the server matches the bucket key literally). `GetBucketsAsync` returns a `BucketRef(Raw, Date, Count)`; `GetBucketAssetsAsync` takes the **raw** string. (This was the "no files" bug.)

   Both `/buckets` and `/bucket` are sent with a shared filter (`BucketQuery`): `size=MONTH&isTrashed=false&isArchived=false`, plus optional `userId=<partner id>` (target a partner's library) and `isFavorite=true` (favorites only). A person's timeline is `size=MONTH&isTrashed=false&visibility=timeline&personId=<id>`, which leaves out archived photos as Immich's person page does.

   The response shape changed across versions:
   - **Newer (≈ v1.133+)**: a **columnar / struct-of-arrays** object with parallel arrays. Confirmed fields on a live v1.x server: `id`, `fileCreatedAt`, `ownerId`, `isImage`, `isFavorite`, `isTrashed`, `duration` (null for images), `thumbhash`, `ratio`, `livePhotoVideoId`, `city`, `country`, `visibility`, `status`, `projectionType`, `localOffsetHours`. `ParseColumnar` reads `id`, `fileCreatedAt`, `originalFileName` (present in some versions; optional), `city` and `country` (each null when unknown; a country can come without a city) and `visibility`, and derives IMAGE/VIDEO from `isImage` (falling back to a non-zero `duration` string). File **size** is never in this payload, and the name often isn't either → enrich via `/assets/{id}`. Index `i` across the arrays describes asset `i`.
   - **Older**: a plain JSON **array of asset objects** (`{ id, type, fileCreatedAt, originalFileName, exifInfo.fileSizeInByte, … }`); parsed by `ParseLegacyArray`. `ImmichClient.GetBucketAssetsAsync` detects which shape it got (JSON array → legacy, else columnar) and normalizes both to `List<ImmichAsset>`.

We do not need full per-asset metadata for placeholders: id + createdAt + a name + type are enough. If `originalFileName` isn't in the bucket payload, fall back to `GET /api/assets/{id}`.

## Per-asset

- **Metadata (enrich)**: `GET /api/assets/{id}` → `{ id, originalFileName, exifInfo { fileSizeInByte, … }, … }`. `EnrichAsync` reads only `originalFileName` and `exifInfo.fileSizeInByte`, and only fills them if still empty/zero. Used when the columnar bucket payload omits the name and size. Best-effort: failures are swallowed.
- **Thumbnail**: `GET /api/assets/{id}/thumbnail?size=<size>` where `size` is `thumbnail` (small) or `preview` (larger; the client default). Returns a JPEG/WebP image. Used by the thumbnail shell extension, with **no original download**.
- **Original**: `GET /api/assets/{id}/original` → the full original bytes. `GetOriginalAsync` sends an HTTP `Range` header when given an offset/length, to satisfy partial cfapi `FETCH_DATA` ranges. Used only when the user opens/attaches a file (hydration).
- **Upload**: `POST /api/assets`, `multipart/form-data` with parts: `assetData` (the file bytes, `application/octet-stream`), `deviceAssetId` (a synthesized `ImmichDrive-<name>-<len>-<ticks>` key), `deviceId` (`ImmichDrive`), `fileCreatedAt`, `fileModifiedAt` (both ISO‑8601 UTC). The answer is `{ id, status }`: 201 `created`, or 200 `duplicate` with the existing asset's id when Immich already has the same bytes. `UploadAssetAsync` returns the id for both, and null for an error or for a success answer without an id (a proxy's login page), so the local file is kept.

## Albums

- **List**: `GET /api/albums` → array of `{ id, albumName, assetCount, … }`.
- **Album contents**: **`GET /api/timeline/bucket?size=MONTH&albumId={id}`** (+ its `/timeline/buckets?…&albumId={id}` to enumerate the months). ⚠️ **Immich v3 removed the embedded `assets` array from `GET /api/albums/{id}`**: it now returns only album metadata (identical keys to the list entry), even with `?withoutAssets=false`. Older versions returned `{ …, assets: [ full asset objects ] }`; relying on that shape silently yielded **empty album folders** on v3 (the call is a 200, so nothing logs). `GetAlbumAssetsAsync` now walks the album-scoped timeline instead. Scope the query by `albumId` **alone** (no `isArchived`/`isTrashed` filter; those would drop assets the album legitimately contains, so the bucket count wouldn't match `assetCount`).
- The album timeline is **columnar** (same struct-of-arrays as the main timeline: no size, usually no name). Album assets are duplicates of the timeline copy, so `DriveTree` resolves name/size/type from the **index** (`TryResolveFromIndex`, the asset's timeline row) and only network-enriches the few not indexed (e.g. an archived asset absent from the main timeline). It mirrors them into `Albums\<album name>\`; placeholders reuse the asset id, so thumbnails + hydration work the same as the timeline copy.

- **Uploading into albums** (`AlbumFiler`, for `Upload\Albums`): `GetOwnedAlbumsAsync` lists the albums the user owns, `POST /api/albums` with `{ albumName }` creates a missing one (201, the album), and `PUT /api/albums/{id}/assets` with `{ ids: [assetId] }` adds the asset. That answers 200 with one `{ id, success, error? }` per asset; `error: "duplicate"` means it was already in the album and counts as success. The owner is `ownerId` in the list before Immich v3, and the `albumUsers` entry with `role: "owner"` since; the list also holds albums other people share, which are never used. Immich allows several albums with one name, so the first match is taken. These calls throw on an error status, unlike `GetAlbumsAsync`: an unreadable album list must not look like an empty one, or every upload would create its album again. Permission names checked in Immich's source from v1.137 to v3.4.1, and the calls against a real v3.4.1 (`tests/fake-immich/contract`).

## Partners

- **List**: `GET /api/partners?direction=shared-with` → array of partners who share their library **with** the current user. `GetPartnersAsync` reads `id` and `name` (falling back to `email`, then `"Partner"`). The partner `id` is fed back as the `userId` filter on the timeline queries above to enumerate that partner's assets. Non-200 → empty list.

## People

- **List**: `GET /api/people?page=<n>&size=1000&withHidden=false` → `{ people: [{ id, name, isHidden, … }], hasNextPage, total, hidden }`. 1000 is the most Immich allows per page. A person nobody has named has an empty `name` and is skipped; names can repeat. `GetNamedPeopleAsync` returns null for an error status, so a refused list never looks like "nobody".
- **A person's photos** come from the timeline with `personId`, four months at a time (`GetPersonAssetsAsync`). Since v3 they can include photos from shared albums that other people own.

People, places and their 403 were checked against a real v3.4.1 (`tests/fake-immich/contract`).

## Notes

- Asset times are UTC ISO-8601. Date folders use the timeline bucket's own year/month without a local-time conversion. Files keep their original names; capture times are stored on the placeholders for Explorer sorting.
- Videos are included; the layout treats them the same (placeholder + thumbnail + hydrate).
- Be tolerant of extra/missing JSON fields: Immich evolves quickly. Deserialize loosely.
