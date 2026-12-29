# Store assets

| Folder | Holds |
| --- | --- |
| `microsoft/listings.json`, `listings.md` | The Store listing text in every locale, and the claims it makes (see `listings.md`) |
| `manifest.json` | Every Store screenshot in listing order: its raw source, theme, crop, en-US caption and alt text (LIST-8); `{locale}` in a path stands for each listing locale |
| `raw/microsoft/<locale>/` | The raw captures, one folder per listing locale: the test VM's whole desktop at 200% display scale, each with the `.json` sidecar the capture helper writes |
| `microsoft/screenshots/<locale>/` | The listing screenshots, rendered from that locale's raw captures, with the generated first screenshot (`00-hero-dark.png`) |
| `microsoft/text-free/` | The hero's one text-free copy, drawn from the en-US capture, for a web page |
| `capture/` | The capture scripts and the synthetic data each language shows (`sample-data.json`) |
| `web/screenshots/` | The images the repository README shows |

## Screenshots

Captured from the real installed app with synthetic data, never from a personal machine (LIST-8). Every listing language has its own set, fully localized: Windows itself, the app and the sample data are all in that language (en-CA and fr-CA reuse en-US and fr-FR). Every shot is in dark mode on the Windows 11 dark wallpaper (`img19.jpg`), on a 1920 x 1080 desktop at 200% display scale (3840 x 2160), which the renderer reduces to the Store size. The captions in `manifest.json` are the en-US `screenshotCaptions` in `listings.json`, in the same order and count; each other locale has its own translation there. The maintainer approves a new or changed set from the English screenshots and one sample language; the other languages must pass the automated checks.

The test VM has no Immich server, so the library comes from the repository's fake Immich server serving its sample library, named in the language being captured, and the app does the rest for real:

| Element | Source |
| --- | --- |
| The server (`https://photos.example.net` in en-US; each language's `server` in `capture/sample-data.json`) | The fake Immich server with `--library` ([tests/fake-immich](../tests/fake-immich/README.md), "Sample library"), behind a session-only Caddy proxy with `tls internal`, so the Connection page shows a normal https address; the guest's hosts file points the language's name at the proxy, and Caddy's root certificate is trusted only inside the throwaway guest |
| The photos, the user ("Alex Rivera" in en-US), the partner ("Jordan Lee") and the album names | The sample library: 48 CC0 photos from Wikimedia Commons with no recognisable people, and synthetic people on `example.invalid` addresses; each language's people and album names come from `capture/sample-data.json`, which the fake reads with `--locale` |
| The drive folder (`C:\ImmichDrive`) | A synthetic `settings.json` holding only `SyncRootPath`, written before the first launch, so no Windows account name appears in a path |
| The API key | The fake's test key, shown masked |

Shot 00 is the generated hero (below). Shot 04 shows the tray flyout and uses the `tray` crop; the others use the default `window` crop. The settings window is 1100 x 700, except on the Connection page, where it ends at the permissions note, or just above it or between two rows of the permission list when that does not fit, and so varies by language (at most 720 high, the tallest the renderer's crop takes), and the Explorer windows 1200 x 700, centered. The date folder names (`2026`, `08 - August`) come from the app in a fixed culture, so they read the same in every language. Shot 03 shows the `Photos\2026\08 - August` folder at a 160-pixel icon size, set through the window's shell folder view; it is opened from Explorer's Home by clicking the ImmichDrive entry in the navigation pane and then each folder, so the pane shows the drive selected (opening the `C:\ImmichDrive` path directly selects This PC instead); shot 05 shows the drive root in Details view. For shot 04 the settings window is closed and the tray icon is promoted out of the overflow (`IsPromoted` under `HKCU\Control Panel\NotifyIconSettings`, inside the throwaway guest).

1. **Capture** all listing languages in one throwaway session on the Windows 11 test VM (`win11`) with windows-build-tools' `vm/app-test/capture-locales.sh` (its README, "Localized captures") and this repo's hooks. With a dev package built (`npm run package:desktop:dev`), from the repo root:

   ```bash
   source /development/windows-build-tools/vm/app-test/app-test.sh && app_test_use win11
   APP_TEST_LOCK_MINUTES=90 app_test_lock
   /development/windows-build-tools/vm/app-test/capture-locales.sh \
       --setup store-assets/capture/session-setup.sh --capture store-assets/capture/capture-locale.sh \
       --teardown store-assets/capture/session-teardown.sh \
       --date "$(TZ=America/Toronto date -d tomorrow +%F)" --out .artifacts/captures \
       en-US de-DE es-ES fr-FR zh-CN pt-BR ja-JP
   app_test_unlock
   for l in .artifacts/captures/*/; do cp "$l"*-dark.png "$l"*-dark.json "store-assets/raw/microsoft/$(basename "$l")/"; done
   ```

   The driver starts the session (a 3840 x 2160 display), pins the clock, prepares the 200% desktop and switches Windows' display language for each language with a restart; the base disk stays in en-US. The setup hook (`capture/session-setup.sh`, once) fetches the sample library if needed, starts the fake with it behind the HTTPS proxy on this machine and links both into the guest (`tests/fake-immich/vm-link.sh`, which also adds the hosts entries and trusts the proxy's root, only in this session), then installs the Windows App Runtime and the newest dev package. The capture hook (`capture/capture-locale.sh`, per language) restarts the fake with that language's names, reopens the tunnel the restart closed and runs `capture/capture.ps1` in the desktop session: it resets the app to a fresh install's state (the previous language's key, sync root and drive folder), writes the synthetic settings (the drive folder and the app's language), connects from the Connection page and captures each scene, finding every control by automation ID. The hook stages each language's captures in `.artifacts/captures/<locale>/`, and the loop above copies them into `raw/microsoft/<locale>/` under the manifest's names (the driver also leaves a `screen-after.png` there for review, which the stray-file check would reject in `raw/`). The teardown hook removes the fake and the proxy from this machine even after a failure. A failed language is reported and the others go on; rerun just those with the first run's `--date`.
2. **Render** with `npm run shots:render` (winui-app-kit's renderer; its README has the rules): each locale's captures are cropped to 1366 x 768 in logical pixels and each 2 x 2 block averaged, with nothing composited or shaved, and written without an alpha channel to `microsoft/screenshots/<locale>/` (ASSET-9). It renders nothing while any listing locale lacks a capture. Recaptioning needs no recapture; a new look does.
3. **Check** with `npm run check:screenshots` (part of `npm run validate`): every listing locale has every capture, each with its sidecar, taken dark, at 100% or 200% scale, with effects on and the dark wallpaper; every screenshot was written by the renderer at exactly 1366 x 768; the captions match the en-US `screenshotCaptions`; no stray file is present in a locale folder.
4. **Sync** with the next Store release: the Store workflow's `screenshots` input uploads every locale's set, its hero first, with that locale's captions from `listings.json`, and keeps the listing's logos. Check the draft in Partner Center before submitting it.

A UI change that shows in a screenshot means recapturing that shot.

## The first screenshot: a generated hero

Store search shows only the first screenshot, at about 320 x 180, so it is a generated hero (D-123): the split layout, a gold brand panel with the icon, name, headline and subline on the left, beside the real UI enlarged from that locale's `raw/microsoft/<locale>/02-thumbnails-dark.png` on the right: File Explorer showing the drive with real thumbnails, since Explorer is where people use ImmichDrive. Each listing locale has its own, drawn from its `heroHeadline` and `heroSubline` in `listings.json`; en-CA and fr-CA use en-US's and fr-FR's. Its caption is the subline. `npm run hero` draws them (devkit, through winui-app-kit's `scripts/devkit`), and `npm run check:hero` in `validate` fails when one no longer matches its inputs or a listing locale has no capture. The text-free copy is drawn from the en-US capture. New or changed headlines are approved by the maintainer, like any screenshot.
