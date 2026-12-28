<p align="center">
  <img src="assets/generated/icon-256.png" alt="ImmichDrive" width="128">
</p>

<h1 align="center">ImmichDrive</h1>

<p align="center">
  Browse your <a href="https://immich.app">Immich</a> photos and videos in File Explorer, with thumbnails and files that download on demand.
</p>

<p align="center">
  <a href="https://apps.microsoft.com/detail/9MWC6165N7DH"><img src="https://get.microsoft.com/images/en-us%20dark.svg" alt="Get ImmichDrive from the Microsoft Store" height="56" align="middle"></a>
</p>

<p align="center">
  <img src="store-assets/microsoft/screenshots/en-US/00-hero-dark.png" alt="ImmichDrive's name and the headline &quot;Your Immich photos, right in File Explorer.&quot; on a gold panel, beside File Explorer, enlarged, showing the drive's 2026-08 August folder: landscape and seaside photos with real thumbnails, each marked as an online-only file." width="760">
</p>

<p align="center">
  <img src="store-assets/web/screenshots/01-explorer-library-dark.png" alt="The library in File Explorer: date folders plus Albums, Favorites, Partners, Upload and Upload Albums" width="250">
  &nbsp;
  <img src="store-assets/web/screenshots/02-home-dark.png" alt="ImmichDrive's Home page in the dark theme: Online, connected as Alex Rivera, the drive folder C:\ImmichDrive with the time it was last updated, and Open drive folder and Refresh buttons." width="250">
  &nbsp;
  <img src="store-assets/web/screenshots/03-tray-flyout-dark.png" alt="The system tray flyout showing the drive is up to date" width="250">
</p>

Take a photo on your phone, let it sync to Immich, and then pick it straight from your computer's file picker, without opening the Immich web app, downloading anything by hand, or filling up your disk. When you open or attach a photo, ImmichDrive fetches just that file and hands it to the app that asked for it, which is ideal for attaching a recent photo to an email, a form or a listing.

## Features

- **On demand:** every photo and video appears as a normal file in Explorer but takes no disk space until you open it.
- **Organized the way you think about it:** your **Photos** by year and month, by month or by year, plus **Albums**, **Favorites** and **Partners** folders that mirror Immich and stay in sync.
- **Explore:** folders for the people you've named in Immich, and for the countries and cities you've been to.
- **Real thumbnails without downloading:** see your photos in Explorer before you open them, with nothing stored on disk.
- **Upload folder:** drop files into `Upload` and ImmichDrive sends them to your Immich library.
- **Upload to albums:** drop a folder into `Upload\Albums` and its photos also go into the album with that name. Folders inside folders are joined, so `Trips\Paris` becomes "Trips - Paris".
- **Lives in the tray:** one tray icon shows whether the drive is online or syncing, and opens settings or refreshes the drive.
- **Reconnects on its own:** if your server is unreachable, the tray icon shows it and ImmichDrive reconnects when the server is back. No pop-ups, no sounds.

## Get it

Get ImmichDrive from the [Microsoft Store](https://apps.microsoft.com/detail/9MWC6165N7DH). It installs and stays up to date automatically. US$0.99, with a free trial.

ImmichDrive collects no telemetry or crash reports.

### Requirements

- **Windows 11**, or **Windows 10 22H2** with updates from October 2024 or later, on x64 or ARM64. If Windows 10 will not install it, run Windows Update first.
- **An Immich server** you can reach, and an **API key** from it.

### Setup

1. Install ImmichDrive from the Microsoft Store.
2. Open ImmichDrive and enter:
   - your **Immich server URL** (for example `https://photos.example.com`)
   - an **API key** (Immich, then *Account Settings*, *API Keys*, *New API Key*) with the permissions below.
3. Select **Test connection**, then **Connect**. Your drive appears in Explorer's navigation pane as *ImmichDrive*, like OneDrive.

If your server requires a **client certificate (mTLS)**, import it into Windows under **Current User > Personal**, select **Refresh certificates** on the Connection page, and choose it under **Client certificate** before testing or connecting. ImmichDrive uses it for sync, downloads and Explorer thumbnails, and sends it only to your server. Enter your server's final https:// address, because redirects are not followed with a certificate. Certificates that ask for a password or PIN each time they are used are not supported yet.

That's it: browse by date and open or attach any photo.

#### API key permissions

The key does **not** need *All permissions*. The Connection page lists the ones ImmichDrive uses, and [the permissions guide](docs/api-key-permissions.md) explains what each one enables. If **Test connection** rejects your key, check that it includes `user.read`.

### Uninstall

Uninstall ImmichDrive like any app. Nothing is deleted from your Immich server. The `ImmichDrive` folder that is left holds only photos you opened or kept on this PC, and can be deleted normally. Removing a folder left by version 0.1.50 or earlier takes one extra step; see [the uninstall guide](docs/uninstall.md).

## How it works

ImmichDrive uses the same Windows feature as OneDrive and Dropbox. Your photos appear as normal files in Explorer, with the right names, dates and thumbnails, and take no disk space until you open one. Opening a file downloads the original from your Immich server; **Free up space** turns it back into an online-only file.

Your API key is stored encrypted for your Windows account, never in plain text.

## Languages

Available in English, Spanish, French, German, Simplified Chinese, Brazilian Portuguese and Japanese. ImmichDrive follows Windows' language unless you pick one in Settings. The folders it creates in File Explorer (Photos, Albums, Favorites, Explore, Partners, Upload and the month folders) keep their English names in every language. Translations are machine-generated.

## Developers

- [Development guide](docs/development.md): build, test, versioning, release and compatibility checks.
- [Architecture](ARCHITECTURE.md): the two processes, the Cloud Files flow, thumbnails, and where data is stored.
- [Packaging](docs/packaging.md): the MSIX, package identities, and the CI and Store workflows.
- [Contributing](.github/CONTRIBUTING.md): issues, pull requests and the contributor license agreement.

## License

Copyright (c) 2026 Dynamic Solutions. Licensed under the [PolyForm Noncommercial License 1.0.0](LICENSE), free for personal and other noncommercial use.
