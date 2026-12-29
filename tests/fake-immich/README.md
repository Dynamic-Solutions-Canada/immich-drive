# Fake Immich server

A small stand-in for the Immich server, for checking ImmichDrive in a test VM (`win10` or `win11`, the Proxmox VMs from windows-build-tools) without a real server. A real Immich needs about 4 GB even without machine learning, which doesn't fit beside a test VM on the development machine; this needs about 45 MB.

## What it serves

Only the endpoints ImmichDrive calls ([docs/immich-api.md](../../docs/immich-api.md)), in the shapes `ImmichClient` parses:

- **Library:** 41 of the test user's photos over September to November 2026, including one 12 MB photo (`IMG_LARGE.png`, random noise) so that opening it takes several Cloud Files fetches; every fifth photo is a favourite; one album ("Test Album", the first five); one partner ("Test Partner") sharing 4 photos; one named person ("Test Person", six photos) and one without a name; and places in turn: Toronto in Canada, Paris in France, Canada without a city, and none.
- **Timeline:** month buckets, newest first, filtered by `userId`, `isFavorite`, `albumId` and `personId`; month contents in the newer columnar shape, without `originalFileName`, so ImmichDrive's enrich step (`GET /api/assets/{id}`) runs.
- **Assets:** metadata with `exifInfo.fileSizeInByte`, a small PNG thumbnail, and the original with HTTP Range support (206).
- **Upload:** `POST /api/assets` multipart; the file joins the newest month, and the same bytes again answer with the same asset. `POST /api/albums` and `PUT /api/albums/{id}/assets` create an album and add to it, for `Upload\Albums`.
- **Failures on purpose:** the thumbnail of `asset-0007` returns 500, so the thumbnail provider logs a failure to `thumbnail-provider.log` (FIX-063). `--deny-area albums partners people` answers those lists with Immich's 403, as for a key without that permission, `uploads` does so for uploading, and `album-uploads` for creating and adding to albums. Restart it with another `--key` to see a rejected key (401). Stop the container to test the offline state and recovery.

Everything is generated in memory at start: synthetic images, a test user and partner on `example.invalid` addresses, and the API key `test-key`, which is a test value, not a secret. Nothing is written to disk.

## Sample library

For the Store screenshots, `--library DIR` serves real photos instead of the synthetic set, through the same endpoints and shapes. [sample-library.json](sample-library.json) lists them: 48 CC0 photos from Wikimedia Commons (landscapes, a seaside trip, a garden, cats and a dog, food), none with recognisable people, dated June to November 2026, with three albums ("Summer Trip", "Garden", "Pets"), ten favourites, and a partner ("Jordan Lee") sharing six. The user is "Alex Rivera". Both people are synthetic, on `example.invalid` addresses. Each photo records its Commons page, the download URL, the licence, the author and the file's SHA-256.

The photos are never committed. Download them, then start the fake with the override file:

```bash
python3 -I tests/fake-immich/fetch_sample_library.py          # into .artifacts/sample-library, hashes checked
tests/fake-immich/vm-link.sh up win11 --sample en-US                  # add --https for the proxy (below)
```

A photo whose download no longer matches its recorded hash fails the fetch, so a changed upstream file is noticed. The fake keeps the library in memory (about 32 MB, inside the same 128 MB cap), and each photo's JPEG is also its thumbnail, as Immich's "preview" size is a JPEG of about that size. No thumbnail fails on purpose in this mode.

Each Store listing language shows its own people and album names: with `--sample-data ../../store-assets/capture/sample-data.json --locale de-DE`, the fake names the user, the partner and the albums from that file's `de-DE` entry, while assets keep referring to albums by their English names. `compose.sample.yml` passes both, with the locale from `SAMPLE_LOCALE` (default `en-US`). It refuses to start when the locale or one of its album names is missing, so English never shows in another language's screenshot by accident; `check:fake-immich` checks that every listing locale has a complete entry.

`library.json`, which the fetch writes beside the photos, is the format `--library` reads: `user` and `partner` (`name`, `email`), `albums` (names), an optional `people` (names), and `assets`, each with `file`, `name` (the original file name ImmichDrive shows), `created` (ISO UTC), and optional `favorite`, `albums` and `people` (names), `city`, `country` and `owner` (`user`, the default, or `partner`). The fake ignores `source`. The contract check runs the fake in this mode too, against a small generated library.

To change the set, edit `sample-library.json` (a new photo needs CC0 or public domain, no recognisable people, and its source fields), delete the photo's local copy, and fetch again; the fetch prints the SHA-256 it got when it differs.

## Contract with real Immich

`contract_test.py` (`npm run check:fake-immich`, part of `validate`) holds one spec of what ImmichDrive reads from each endpoint: fields and their JSON types, response shapes, status codes and the month-key format. It checks the recorded responses of a real Immich release (`contract/immich-v3.4.1.json`) against the spec, then starts the fake in-process and checks it against the same spec, so the fake cannot drift from Immich silently. It needs no server or Docker.

Recorded 2026-11-17 from Immich v3.4.1, and again on 2026-12-21 from the same release with the upload and album calls added, and on 2026-12-28 with people, places and their refusals. What the recording changed in the fake: month keys are `YYYY-MM-01` (not midnight UTC timestamps), and error bodies are `{"message": ...}` with Immich's wording. Immich serves JPEG thumbnails and the fake PNG; ImmichDrive decodes both.

To re-record for a new Immich release, when no test VM is running and at least 7 GB is free:

```bash
cd tests/fake-immich/contract
docker compose -f compose.yml up -d            # throwaway Immich, capped, loopback only, no machine learning
python3 -I record_immich.py http://127.0.0.1:22283 /tmp/immich-recording
docker compose -f compose.yml down -v          # removes the server and all its data
```

Update the image tag in `compose.yml` first, copy the new `responses.json` over `immich-v<version>.json` (and the path in `contract_test.py`), and fix the fake until `npm run check:fake-immich` passes. The recording seeds only synthetic data: generated images, users on `example.invalid`, and a throwaway password used nowhere else.

## What it does not prove

It is not Immich. It proves ImmichDrive's Windows-side behaviour (placeholders, thumbnails, hydration, upload, the drive's states) against the shapes in docs/immich-api.md, not compatibility with a real Immich release. The contract check above, against recorded responses from a real Immich release, does that.

## Use

The test VMs run on the Proxmox server, which cannot reach this machine, so the fake runs here and `vm-link.sh` carries it into the guest: the fake listens on this machine's loopback (`127.0.0.1:2283`), and an SSH reverse tunnel into the guest (Windows OpenSSH allows them on its loopback) makes it the guest's own `127.0.0.1:2283`. Nothing is published beyond this machine and nothing changes on the Proxmox server. Take and start a VM first (in windows-build-tools' `vm/app-test/app-test.sh`, `app_test_use win10` and `app_test_lock`, then `vm/remote.sh session-start win10`), then, from the repo root:

```bash
tests/fake-immich/vm-link.sh up win10        # or win11
```

In the guest, connect ImmichDrive to `http://127.0.0.1:2283` with the API key `test-key`. The address is plain `http://`, so the Connection page also shows the unencrypted-connection warning (FIX-064), and connecting still works. The tunnel is an SSH session into the guest, so it ends when the guest restarts: `tests/fake-immich/vm-link.sh forward win10` opens it again. Afterwards:

```bash
tests/fake-immich/vm-link.sh down win10
```

For the Store screenshots, `--https` adds a Caddy proxy (`compose.proxy.yml`, Caddy's internal CA with 6-day certificates, so they are still valid at the capture's pinned clock) in front of the fake, answering every listing language's server name from `store-assets/capture/sample-data.json` on the guest's `127.0.0.1:443`, and `vm-link.sh names win11` points those names at the guest's loopback in its hosts file and trusts Caddy's root certificate. Run `names` only in a throwaway session (`vm/remote.sh session-start`, or the capture run in store-assets/README.md), whose rollback removes both. Checked December 11, 2026 in `win10`: plain http, then https to `fotos.example.net` with the German sample names, and again after a guest restart in Japanese.

The fake's container runs `python:3.15.2-slim` and the proxy `caddy:2.11.9`, each with a 128 MB memory cap and no swap (the fake also has a read-only root filesystem), so together they need about 0.3 GB on this machine.

Run the script directly for a quick check on Linux: `python3 -I tests/fake-immich/fake_immich.py --port 22830`.
