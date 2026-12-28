"""Seed a throwaway Immich with synthetic data and record the responses ImmichDrive reads.

Usage: python3 -I seed_and_record.py <base url> <output folder>
Synthetic only: generated images, users on example.invalid, test passwords. Run against a
throwaway server; it creates users and an API key.
"""
import json
import struct
import sys
import time
import urllib.error
import urllib.request
import uuid
import zlib
from pathlib import Path

BASE = sys.argv[1].rstrip("/") + "/api"
OUT = Path(sys.argv[2])
OUT.mkdir(parents=True, exist_ok=True)


def png(colour):
    w, h = 320, 240
    raw = b"".join(b"\x00" + bytes(colour) * w for _ in range(h))

    def chunk(kind, data):
        body = kind + data
        return struct.pack(">I", len(data)) + body + struct.pack(">I", zlib.crc32(body) & 0xFFFFFFFF)

    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 2, 0, 0, 0)) + chunk(b"IDAT", zlib.compress(raw)) + chunk(b"IEND", b"")


def call(method, path, body=None, token=None, key=None, raw=False, headers=None):
    data = None
    hdrs = {"Accept": "application/json"}
    if headers:
        hdrs.update(headers)
    if body is not None and not isinstance(body, bytes):
        data = json.dumps(body).encode()
        hdrs["Content-Type"] = "application/json"
    elif isinstance(body, bytes):
        data = body
    if token:
        hdrs["Authorization"] = f"Bearer {token}"
    if key:
        hdrs["x-api-key"] = key
    req = urllib.request.Request(BASE + path, data=data, headers=hdrs, method=method)
    try:
        with urllib.request.urlopen(req) as resp:
            content = resp.read()
            return resp.status, dict(resp.headers), (content if raw else (json.loads(content) if content else None))
    except urllib.error.HTTPError as err:
        content = err.read()
        try:
            parsed = json.loads(content)
        except Exception:
            parsed = content.decode(errors="replace")
        return err.code, dict(err.headers), parsed


def multipart(name, created, colour):
    """The body and headers of one asset upload, with the fields ImmichClient sends."""
    boundary = uuid.uuid4().hex
    parts = []
    for field, value in [("deviceAssetId", f"contract-{name}"), ("deviceId", "contract"), ("fileCreatedAt", created), ("fileModifiedAt", created)]:
        parts.append(f'--{boundary}\r\nContent-Disposition: form-data; name="{field}"\r\n\r\n{value}\r\n'.encode())
    parts.append(f'--{boundary}\r\nContent-Disposition: form-data; name="assetData"; filename="{name}"\r\nContent-Type: image/png\r\n\r\n'.encode() + png(colour) + b"\r\n")
    parts.append(f"--{boundary}--\r\n".encode())
    return b"".join(parts), {"Content-Type": f"multipart/form-data; boundary={boundary}"}


def upload(token, name, created, colour):
    data, headers = multipart(name, created, colour)
    status, _, body = call("POST", "/assets", data, token=token, headers=headers)
    assert status in (200, 201), (status, body)
    return body["id"]


def login(email, password):
    status, _, body = call("POST", "/auth/login", {"email": email, "password": password})
    assert status == 201, (status, body)
    return body["accessToken"]


# --- Seed --------------------------------------------------------------------------------------
call("POST", "/auth/admin-sign-up", {"email": "admin@example.invalid", "password": "contract-test-only", "name": "Contract Admin"})
admin = login("admin@example.invalid", "contract-test-only")
status, _, partner_user = call("POST", "/admin/users", {"email": "partner@example.invalid", "password": "contract-test-only", "name": "Contract Partner"}, token=admin)
assert status == 201, (status, partner_user)
partner = login("partner@example.invalid", "contract-test-only")

ids = [upload(admin, f"IMG_{i:02d}.png", f"2026-{9 + i % 2:02d}-{10 + i:02d}T10:00:00.000Z", (40 * i % 255, 90, 160)) for i in range(6)]
partner_ids = [upload(partner, f"PARTNER_{i}.png", f"2026-10-0{i + 1}T09:00:00.000Z", (200, 60 * i, 80)) for i in range(2)]
call("PUT", "/assets", {"ids": [ids[0]], "isFavorite": True}, token=admin)
status, _, album = call("POST", "/albums", {"albumName": "Contract Album", "assetIds": ids[:2]}, token=admin)
assert status == 201, (status, album)
status, _, me = call("GET", "/users/me", token=admin)
status, _, share = call("POST", "/partners", {"sharedWithId": me["id"]}, token=partner)
assert status in (200, 201), (status, share)

# A named person in two photos, one without a name, and a place Immich looks up from coordinates.
people = []
for person_name in ("Contract Person", ""):
    status, _, person = call("POST", "/people", {"name": person_name}, token=admin)
    assert status == 201, (status, person)
    people.append(person["id"])
for asset_id, person_id in ((ids[0], people[0]), (ids[2], people[0]), (ids[1], people[1])):
    status, _, body = call("POST", "/faces", {"assetId": asset_id, "personId": person_id, "imageWidth": 320, "imageHeight": 240,
                                              "x": 10, "y": 10, "width": 50, "height": 50}, token=admin)
    assert status in (200, 201), (status, body)
status, _, body = call("PUT", f"/assets/{ids[0]}", {"latitude": 43.6532, "longitude": -79.3832}, token=admin)
assert status == 200, (status, body)

perms = ["user.read", "asset.read", "asset.view", "asset.download", "album.read", "partner.read", "asset.upload", "album.create", "albumAsset.create", "person.read"]
status, _, key_body = call("POST", "/api-keys", {"name": "contract", "permissions": perms}, token=admin)
assert status == 201, (status, key_body)
key = key_body["secret"]
status, _, limited = call("POST", "/api-keys", {"name": "contract-limited", "permissions": ["user.read", "asset.read", "asset.view", "asset.download"]}, token=admin)
limited_key = limited["secret"]
# The seven permissions ImmichDrive listed before it could upload into albums.
status, _, no_album_writes = call("POST", "/api-keys", {"name": "contract-no-album-writes", "permissions": perms[:7]}, token=admin)
no_album_writes_key = no_album_writes["secret"]

# Thumbnails are generated by background jobs; wait until the first one answers.
for _ in range(60):
    status, _, _ = call("GET", f"/assets/{ids[0]}/thumbnail?size=preview", key=key, raw=True)
    if status == 200:
        break
    time.sleep(2)

# So does the place: the location is written beside the photo and read back before it is looked up.
for _ in range(60):
    status, _, body = call("GET", f"/assets/{ids[0]}", key=key)
    if status == 200 and (body.get("exifInfo") or {}).get("city"):
        break
    time.sleep(2)

# --- Record, with the exact queries ImmichClient sends ----------------------------------------
recorded = {}


def record(name, path, use_key=key, raw=False, headers=None, method="GET", send=None):
    status, hdrs, body = call(method, path, send, key=use_key, raw=raw, headers=headers)
    entry = {"path": path, "status": status, "content_type": hdrs.get("Content-Type", "")}
    if raw:
        entry["bytes"] = len(body) if isinstance(body, (bytes, bytearray)) else None
        entry["content_range"] = hdrs.get("Content-Range")
    else:
        entry["body"] = body
    recorded[name] = entry
    return body


query = "size=MONTH&isTrashed=false&isArchived=false"
record("users_me", "/users/me")
buckets = record("timeline_buckets", f"/timeline/buckets?{query}")
first_bucket = buckets[0]["timeBucket"]
record("timeline_bucket", f"/timeline/bucket?{query}&timeBucket={first_bucket}")
record("timeline_buckets_favorite", f"/timeline/buckets?{query}&isFavorite=true")
partner_id = record("partners", "/partners?direction=shared-with")[0]["id"]
record("timeline_buckets_partner", f"/timeline/buckets?{query}&userId={partner_id}")
album_id = record("albums", "/albums")[0]["id"]
album_buckets = record("timeline_buckets_album", f"/timeline/buckets?size=MONTH&albumId={album_id}")
record("timeline_bucket_album", f"/timeline/bucket?size=MONTH&albumId={album_id}&timeBucket={album_buckets[0]['timeBucket']}")
record("people", "/people?page=1&size=1000&withHidden=false")
person_query = f"size=MONTH&isTrashed=false&visibility=timeline&personId={people[0]}"
person_buckets = record("timeline_buckets_person", f"/timeline/buckets?{person_query}")
record("timeline_bucket_person", f"/timeline/bucket?{person_query}&timeBucket={person_buckets[0]['timeBucket']}")
record("asset", f"/assets/{ids[0]}")
record("asset_thumbnail", f"/assets/{ids[0]}/thumbnail?size=preview", raw=True)
record("asset_original_range", f"/assets/{ids[0]}/original", raw=True, headers={"Range": "bytes=0-99"})
record("users_me_bad_key", "/users/me", use_key="not-a-key")
record("partners_without_permission", "/partners?direction=shared-with", use_key=limited_key)
record("albums_without_permission", "/albums", use_key=limited_key)
record("people_without_permission", "/people?page=1&size=1000&withHidden=false", use_key=limited_key)
record("asset_upload_without_permission", "/assets", use_key=limited_key, method="POST",
       **dict(zip(("send", "headers"), multipart("REFUSED.png", "2026-10-21T10:00:00.000Z", (1, 2, 3)))))

# Uploading into albums. Last, because these change what the listings above return.
upload_body, upload_headers = multipart("UPLOAD.png", "2026-10-20T10:00:00.000Z", (10, 200, 60))
uploaded = record("asset_upload", "/assets", method="POST", send=upload_body, headers=upload_headers)["id"]
record("asset_upload_duplicate", "/assets", method="POST", send=upload_body, headers=upload_headers)
created_album = record("album_create", "/albums", method="POST", send={"albumName": "Trips - Paris"})["id"]
record("album_add_asset", f"/albums/{created_album}/assets", method="PUT", send={"ids": [uploaded]})
record("album_add_asset_again", f"/albums/{created_album}/assets", method="PUT", send={"ids": [uploaded]})
record("album_create_without_permission", "/albums", use_key=no_album_writes_key, method="POST", send={"albumName": "Refused"})
record("album_add_asset_without_permission", f"/albums/{created_album}/assets", use_key=no_album_writes_key, method="PUT", send={"ids": [uploaded]})
# An album someone else owns and shares, to show how its entry differs from the user's own.
status, _, shared = call("POST", "/albums", {"albumName": "Shared Album", "albumUsers": [{"userId": me["id"], "role": "editor"}]}, token=partner)
assert status == 201, (status, shared)
record("albums_with_shared", "/albums")

version = call("GET", "/server/version")[2]
(OUT / "responses.json").write_text(json.dumps({"server_version": version, "responses": recorded}, indent=2) + "\n")
print("recorded", len(recorded), "responses from Immich", version)
