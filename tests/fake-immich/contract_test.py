#!/usr/bin/env python3
"""Contract test: the fake Immich server against a recorded real Immich release.

One spec says what ImmichDrive reads from each endpoint (ImmichClient: the fields, their JSON types,
the response shapes, the status codes, the month-key format). The test checks the recorded real
responses (contract/immich-v<version>.json, from contract/record_immich.py) against the spec, which
shows the spec still describes Immich, and then starts the fake in-process and checks it against the
same spec, which shows the fake has not drifted. The fake is checked twice: with its synthetic library,
and with a small sample library in the --library format (written to a temporary folder, the photos
being placeholder bytes), so the Store screenshots' mode keeps the same shapes. Run by
`npm run validate` as `check:fake-immich`.

Standard library only; no server, no Docker. Exits 1 and lists every mismatch.
"""
from __future__ import annotations

import importlib.util
import json
import re
import sys
import tempfile
import threading
import urllib.error
import urllib.request
from pathlib import Path

HERE = Path(__file__).resolve().parent
RECORDING = HERE / "contract" / "immich-v3.4.1.json"
# The Store screenshots' per-language sample data and the listing locales it must cover.
SAMPLE_DATA = HERE.parent.parent / "store-assets" / "capture" / "sample-data.json"
LISTINGS = HERE.parent.parent / "store-assets" / "microsoft" / "listings.json"

# What ImmichDrive reads. "?" after a type name means the field may be null; a list type means a
# columnar array whose elements have that type.
OBJECT = dict
SPEC: dict[str, dict] = {
    "users_me": {"status": 200, "fields": {"id": "str", "name": "str", "email": "str"}},
    "timeline_buckets": {"status": 200, "list_of": {"timeBucket": "month", "count": "int"}},
    "timeline_buckets_favorite": {"status": 200, "list_of": {"timeBucket": "month", "count": "int"}},
    "timeline_buckets_partner": {"status": 200, "list_of": {"timeBucket": "month", "count": "int"}},
    "timeline_buckets_album": {"status": 200, "list_of": {"timeBucket": "month", "count": "int"}},
    "timeline_bucket": {"status": 200, "columnar": {"id": "str", "fileCreatedAt": "str", "isImage": "bool", "duration": "str?",
                                                    "city": "str?", "country": "str?", "visibility": "str"}},
    "timeline_bucket_album": {"status": 200, "columnar": {"id": "str", "fileCreatedAt": "str", "isImage": "bool", "duration": "str?"}},
    "timeline_buckets_person": {"status": 200, "list_of": {"timeBucket": "month", "count": "int"}},
    "timeline_bucket_person": {"status": 200, "columnar": {"id": "str", "fileCreatedAt": "str", "isImage": "bool", "duration": "str?"}},
    "people": {"status": 200, "fields": {"hasNextPage": "bool"}, "list_in": ("people", {"id": "str", "name": "str", "isHidden": "bool"})},
    "partners": {"status": 200, "list_of": {"id": "str", "name": "str", "email": "str"}},
    "albums": {"status": 200, "list_of": {"id": "str", "albumName": "str", "assetCount": "int"}, "album_owner": True},
    "asset": {"status": 200, "fields": {"id": "str", "originalFileName": "str", "type": "str", "fileCreatedAt": "str"},
              "exif": {"fileSizeInByte": "int"}},
    "asset_thumbnail": {"status": 200, "image": True},
    "asset_original_range": {"status": 206, "range": True},
    "users_me_bad_key": {"status": 401, "fields": {"message": "str"}},
    "partners_without_permission": {"status": 403, "fields": {"message": "str"}},
    "albums_without_permission": {"status": 403, "fields": {"message": "str"}},
    "people_without_permission": {"status": 403, "fields": {"message": "str"}},
    "asset_upload_without_permission": {"status": 403, "fields": {"message": "str"}},
    "asset_upload": {"status": 201, "fields": {"id": "str", "status": "str"}},
    "asset_upload_duplicate": {"status": 200, "fields": {"id": "str", "status": "str"}},
    "album_create": {"status": 201, "fields": {"id": "str", "albumName": "str"}},
    "album_add_asset": {"status": 200, "list_of": {"id": "str", "success": "bool"}, "first": {"success": True}},
    "album_add_asset_again": {"status": 200, "list_of": {"id": "str", "success": "bool", "error": "str"},
                              "first": {"success": False, "error": "duplicate"}},
    "album_create_without_permission": {"status": 403, "fields": {"message": "str"}},
    "album_add_asset_without_permission": {"status": 403, "fields": {"message": "str"}},
    "albums_with_shared": {"status": 200, "list_of": {"id": "str", "albumName": "str"}, "album_owner": True},
}

TYPES = {"str": str, "int": int, "bool": bool}


def type_ok(value, expected: str) -> bool:
    nullable = expected.endswith("?")
    name = expected.rstrip("?")
    if value is None:
        return nullable
    if name == "month":
        return isinstance(value, str) and re.fullmatch(r"\d{4}-\d{2}-01", value) is not None
    if name == "int":
        return isinstance(value, int) and not isinstance(value, bool)
    return isinstance(value, TYPES[name])


def check(source: str, name: str, entry: dict, problems: list[str]) -> None:
    """One response (status, content type, body or byte facts) against the spec."""
    spec = SPEC[name]
    where = f"{source} {name}"
    if entry["status"] != spec["status"]:
        problems.append(f"{where}: status {entry['status']}, expected {spec['status']}")
        return
    body = entry.get("body")
    if "fields" in spec or "exif" in spec:
        if not isinstance(body, OBJECT):
            problems.append(f"{where}: expected an object")
            return
        for field, kind in spec.get("fields", {}).items():
            if not type_ok(body.get(field), kind):
                problems.append(f"{where}: {field} is {body.get(field)!r}, expected {kind}")
        exif = body.get("exifInfo") if "exif" in spec else None
        for field, kind in spec.get("exif", {}).items():
            if not isinstance(exif, OBJECT) or not type_ok(exif.get(field), kind):
                problems.append(f"{where}: exifInfo.{field} missing or not {kind}")
    if "list_in" in spec:
        key, item_fields = spec["list_in"]
        items = body.get(key)
        if not isinstance(items, list) or not items:
            problems.append(f"{where}: {key} is not a non-empty array")
            return
        for item in items:
            for field, kind in item_fields.items():
                if not type_ok(item.get(field), kind):
                    problems.append(f"{where}: {key}[].{field} is {item.get(field)!r}, expected {kind}")
    if "list_of" in spec:
        if not isinstance(body, list) or not body:
            problems.append(f"{where}: expected a non-empty array")
            return
        for item in body:
            for field, kind in spec["list_of"].items():
                if not isinstance(item, OBJECT) or not type_ok(item.get(field), kind):
                    problems.append(f"{where}: an item's {field} is {item.get(field)!r}, expected {kind}")
                    return
        for field, value in spec.get("first", {}).items():
            if body[0].get(field) != value:
                problems.append(f"{where}: the first item's {field} is {body[0].get(field)!r}, expected {value!r}")
        # ImmichClient tells the user's own albums from shared ones by the one albumUsers entry with this role.
        if spec.get("album_owner") and any(
                [type_ok(u["user"].get("id"), "str") for u in item.get("albumUsers", []) if u["role"] == "owner"] != [True] for item in body):
            problems.append(f"{where}: an album does not have exactly one owner in albumUsers")
    if "columnar" in spec:
        if not isinstance(body, OBJECT):
            problems.append(f"{where}: expected a columnar object (struct of arrays)")
            return
        lengths = {len(body[f]) for f in spec["columnar"] if isinstance(body.get(f), list)}
        if len(lengths) != 1:
            problems.append(f"{where}: columnar arrays missing or of unequal length")
            return
        for field, kind in spec["columnar"].items():
            if not all(type_ok(v, kind) for v in body[field]):
                problems.append(f"{where}: {field}[] not all {kind}")
    if spec.get("image") and not entry["content_type"].startswith("image/"):
        problems.append(f"{where}: content type {entry['content_type']!r}, expected an image")
    if spec.get("range") and not re.fullmatch(r"bytes 0-99/\d+", entry.get("content_range") or ""):
        problems.append(f"{where}: Content-Range {entry.get('content_range')!r}, expected bytes 0-99/<size>")


def load_fake():
    spec = importlib.util.spec_from_file_location("fake_immich", HERE / "fake_immich.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def write_sample_library(folder: Path) -> None:
    """A minimal library in the --library format: two of the user's photos in an album, one partner's.

    The bytes are not real JPEGs; the contract covers response shapes, not image decoding.
    """
    assets = [
        {"file": "a.jpg", "name": "IMG_0001.jpg", "created": "2026-10-03T09:15:00.000Z", "favorite": True, "albums": ["Trip"],
         "people": ["Sample Person"], "city": "Toronto", "country": "Canada"},
        {"file": "b.jpg", "name": "IMG_0002.jpg", "created": "2026-09-20T17:40:00.000Z", "albums": ["Trip"]},
        {"file": "c.jpg", "name": "IMG_0003.jpg", "created": "2026-10-11T12:00:00.000Z", "owner": "partner"},
    ]
    for entry in assets:
        (folder / entry["file"]).write_bytes(b"\xff\xd8\xff\xe0" + entry["name"].encode() * 20 + b"\xff\xd9")
    library = {
        "user": {"name": "Sample User", "email": "sample.user@example.invalid"},
        "partner": {"name": "Sample Partner", "email": "sample.partner@example.invalid"},
        "albums": ["Trip"],
        "people": ["Sample Person"],
        "assets": assets,
    }
    (folder / "library.json").write_text(json.dumps(library), encoding="utf-8")


def serve(fake, denied: set[str], library_folder: Path | None = None, names: dict | None = None):
    """Start the fake on a free local port; returns its base URL."""
    handler = type("ContractHandler", (fake.Handler,), {
        "library": fake.Library(library_folder, names), "api_key": "test-key", "failing_thumbnails": set(), "denied_areas": denied,
        "log_message": lambda self, *args: None,
    })
    server = fake.Server(("127.0.0.1", 0), handler)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    return f"http://127.0.0.1:{server.server_address[1]}/api", server


def fetch(base: str, path: str, key: str = "test-key", headers: dict | None = None, raw: bool = False,
          method: str = "GET", send: bytes | dict | None = None) -> dict:
    """One request and what the spec needs of its answer. A dict in `send` goes as JSON."""
    headers = {"x-api-key": key, **(headers or {})}
    if isinstance(send, dict):
        send = json.dumps(send).encode()
        headers["Content-Type"] = "application/json"
    request = urllib.request.Request(base + path, data=send, headers=headers, method=method)
    try:
        with urllib.request.urlopen(request) as response:
            status, content_type, content_range, data = response.status, response.headers.get("Content-Type", ""), response.headers.get("Content-Range"), response.read()
    except urllib.error.HTTPError as error:
        status, content_type, content_range, data = error.code, error.headers.get("Content-Type", ""), error.headers.get("Content-Range"), error.read()
    entry = {"status": status, "content_type": content_type, "content_range": content_range}
    if not raw:
        entry["body"] = json.loads(data) if data else None
    return entry


def album_uploads(base: str, denied_base: str) -> dict[str, dict]:
    """The fake's answers to uploading into an album, in the order the recording made the requests."""
    form = {"Content-Type": "multipart/form-data; boundary=contract"}
    photo = (b'--contract\r\nContent-Disposition: form-data; name="assetData"; filename="UPLOAD.png"\r\n\r\n'
             b"contract upload\r\n--contract--\r\n")
    uploaded = fetch(base, "/assets", method="POST", send=photo, headers=form)
    again = fetch(base, "/assets", method="POST", send=photo, headers=form)
    album = fetch(base, "/albums", method="POST", send={"albumName": "Trips - Paris"})
    members, ids = f"/albums/{album['body']['id']}/assets", {"ids": [uploaded["body"]["id"]]}
    return {
        "asset_upload": uploaded,
        "asset_upload_duplicate": again,
        "album_create": album,
        "album_add_asset": fetch(base, members, method="PUT", send=ids),
        "album_add_asset_again": fetch(base, members, method="PUT", send=ids),
        "album_create_without_permission": fetch(denied_base, "/albums", method="POST", send={"albumName": "Refused"}),
        "album_add_asset_without_permission": fetch(denied_base, members, method="PUT", send=ids),
        "albums_with_shared": fetch(base, "/albums"),
    }


def fake_responses(fake, library_folder: Path | None = None, names: dict | None = None) -> dict[str, dict]:
    """The fake's answers to the same requests the recording made, with the fake's own ids."""
    base, server = serve(fake, set(), library_folder, names)
    denied_base, denied_server = serve(fake, {"albums", "partners", "people", "uploads", "album-uploads"}, library_folder, names)
    query = "size=MONTH&isTrashed=false&isArchived=false"
    try:
        buckets = fetch(base, f"/timeline/buckets?{query}")
        month = buckets["body"][0]["timeBucket"]
        person_query = "size=MONTH&isTrashed=false&visibility=timeline&personId=person-0001"
        person_buckets = fetch(base, f"/timeline/buckets?{person_query}")
        refused_form = {"Content-Type": "multipart/form-data; boundary=contract"}
        album_buckets = fetch(base, f"/timeline/buckets?size=MONTH&albumId={fake.ALBUM_ID}")
        return {
            "users_me": fetch(base, "/users/me"),
            "timeline_buckets": buckets,
            "timeline_bucket": fetch(base, f"/timeline/bucket?{query}&timeBucket={month}"),
            "timeline_buckets_favorite": fetch(base, f"/timeline/buckets?{query}&isFavorite=true"),
            "timeline_buckets_partner": fetch(base, f"/timeline/buckets?{query}&userId={fake.PARTNER_ID}"),
            "timeline_buckets_person": person_buckets,
            "timeline_bucket_person": fetch(base, f"/timeline/bucket?{person_query}&timeBucket={person_buckets['body'][0]['timeBucket']}"),
            "people": fetch(base, "/people?page=1&size=1000&withHidden=false"),
            "people_without_permission": fetch(denied_base, "/people?page=1&size=1000&withHidden=false"),
            "asset_upload_without_permission": fetch(denied_base, "/assets", method="POST", send=b"--contract--\r\n", headers=refused_form),
            "partners": fetch(base, "/partners?direction=shared-with"),
            "albums": fetch(base, "/albums"),
            "timeline_buckets_album": album_buckets,
            "timeline_bucket_album": fetch(base, f"/timeline/bucket?size=MONTH&albumId={fake.ALBUM_ID}&timeBucket={album_buckets['body'][0]['timeBucket']}"),
            "asset": fetch(base, "/assets/asset-0000"),
            "asset_thumbnail": fetch(base, "/assets/asset-0000/thumbnail?size=preview", raw=True),
            "asset_original_range": fetch(base, "/assets/asset-0000/original", headers={"Range": "bytes=0-99"}, raw=True),
            "users_me_bad_key": fetch(base, "/users/me", key="not-a-key"),
            "partners_without_permission": fetch(denied_base, "/partners?direction=shared-with"),
            "albums_without_permission": fetch(denied_base, "/albums"),
            **album_uploads(base, denied_base),
        }
    finally:
        server.shutdown()
        denied_server.shutdown()


def check_sample_names(fake, problems: list[str]) -> None:
    """The Store screenshots' sample data names everything the sample library shows, in every language.

    Every listing locale with its own record in listings.json needs the server, the user, the partner
    and each album of sample-library.json, with no em dash; and the fake, given one locale's names,
    must serve them (checked in the --library mode with a translated album and user).
    """
    data = json.loads(SAMPLE_DATA.read_text(encoding="utf-8"))["locales"]
    albums = json.loads((HERE / "sample-library.json").read_text(encoding="utf-8"))["albums"]
    listings = json.loads(LISTINGS.read_text(encoding="utf-8"))["locales"]
    own = [locale for locale, record in listings.items() if "copyFrom" not in record]

    # Completeness, the way the capture flow will use it.
    for locale in own:
        names = data.get(locale)
        if names is None:
            problems.append(f"sample-data.json: no entry for listing locale {locale}")
            continue
        for field in ("server", "user", "partner"):
            if not names.get(field):
                problems.append(f"sample-data.json: {locale} has no {field}")
        missing = [album for album in albums if not names.get("albums", {}).get(album)]
        if missing:
            problems.append(f"sample-data.json: {locale} has no name for album(s) {missing}")
        if "\u2014" in json.dumps(names, ensure_ascii=False):
            problems.append(f"sample-data.json: {locale} has an em dash")

    # The fake applies one locale's names: a minimal library with album "Trip", named in German.
    names = {"user": {"name": "Lena Schneider", "email": "lena@example.invalid"},
             "partner": {"name": "Jonas Weber", "email": "jonas@example.invalid"},
             "albums": {"Trip": "Reise"}}
    with tempfile.TemporaryDirectory() as folder:
        write_sample_library(Path(folder))
        served = fake_responses(fake, Path(folder), names)
    if served["users_me"]["body"].get("name") != "Lena Schneider":
        problems.append("fake --locale: /users/me does not carry the localized user name")
    if [album["albumName"] for album in served["albums"]["body"]] != ["Reise"]:
        problems.append("fake --locale: /albums does not carry the localized album name")


def main() -> int:
    recording = json.loads(RECORDING.read_text())
    real = recording["responses"]
    version = "{major}.{minor}.{patch}".format(**recording["server_version"])
    problems: list[str] = []

    missing = set(SPEC) - set(real)
    if missing:
        problems.append(f"recording lacks {sorted(missing)}; re-record with contract/record_immich.py")
    for name in sorted(set(SPEC) & set(real)):
        check(f"Immich {version}", name, real[name], problems)

    module = load_fake()
    fake = fake_responses(module)
    for name in sorted(SPEC):
        check("fake", name, fake[name], problems)

    with tempfile.TemporaryDirectory() as folder:
        write_sample_library(Path(folder))
        sample = fake_responses(module, Path(folder))
    for name in sorted(SPEC):
        check("fake --library", name, sample[name], problems)

    check_sample_names(module, problems)

    for problem in problems:
        print("error:", problem, file=sys.stderr)
    print(f"check:fake-immich: {'failed' if problems else 'passed'} ({len(SPEC)} endpoints against Immich {version}, {len(problems)} problem(s))")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
