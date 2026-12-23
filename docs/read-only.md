> **Scope:** How the drive stays read-only and how the writable upload folders work.
> **Governs:** `ImmichDrive/Services/{DriveSecurity,UploadService,UploadFolders,AlbumFiler,UploadReadMe}.cs`

# Read-only drive + upload folders

The drive mirrors Immich one-way (Immich → PC). To stop the user from corrupting that mirror, it's **read-only** in two layers; the only writable spots are the **Upload** and **Upload Albums** folders, which push files to Immich. `UploadFolders` names them and holds the rules shared by everything that treats them differently from the rest of the drive.

## Read-only: the running provider refuses deletes and renames

While ImmichDrive runs, `CloudProviderService` registers the Cloud Files callbacks `CF_CALLBACK_TYPE_NOTIFY_DELETE` and `CF_CALLBACK_TYPE_NOTIFY_RENAME`. For both, Microsoft documents that "the user application that performs the deletion [rename/move] is blocked. A response is expected from the sync provider" ([CF_CALLBACK_TYPE](https://learn.microsoft.com/en-us/windows/win32/api/cfapi/ne-cfapi-cf_callback_type)). The provider answers with `CfExecute` `ACK_DELETE` / `ACK_RENAME`:

- **Allowed:** requests from ImmichDrive's own process (`CF_PROCESS_INFO.ProcessId`, available because the root connects with `CF_CONNECT_FLAG_REQUIRE_PROCESS_INFO`), which covers prune and folder retirement; and deletes or moves that stay inside the upload folders, including from one to the other.
- **Refused** (`STATUS_ACCESS_DENIED`): every other delete, rename or move of a placeholder file or folder, including moves out of the drive.
- Every request gets an answer, even after an internal error (then a refusal), because an unanswered one holds the user's app until the 60-second callback timeout.

When ImmichDrive isn't running there is no provider to ask, and Windows does not refuse on its own: measured on a test VM (2026-11-17), with the provider stopped a delete, rename or new file succeeded and only opening a placeholder failed ("The cloud file provider is not running"). Local changes never reach the server either way; the next sync re-creates any placeholder that was removed.

## Read-only: the folder ACE stops new files and edits

`DriveSecurity.EnsureReadOnly(syncRoot)` installs an inheritable deny ACE equivalent to `(OI)(CI)(WD,WEA)` for the current user: WriteData/AddFile and WriteExtendedAttributes. That **blocks new files and edits to file contents**, which no Cloud Files callback reports. WriteAttributes stays allowed because Explorer uses it to set cloud-file pin attributes.

**Delete is deliberately not denied.** Earlier versions also denied Delete and DeleteChild. That ACE outlives the app: MSIX runs no code at uninstall, and Windows' own unregistration of the sync root could then not remove the placeholders, so uninstalling left a folder the user could not delete. With delete allowed, uninstall leaves at most empty folders, deletable normally (measured on a test VM, 2026-11-17). `EnsureReadOnly` replaces the older ACE once, the next time an existing drive connects, and logs it.

**Why the provider still works:** cfapi placeholder ops (`CfCreatePlaceholders`) and hydration (`CfExecute`) are performed by the `cldflt` filter and **bypass the user's deny ACE**. This is the same way OneDrive's read-only folders behave. The provider's own prune and folder deletes are plain `File.Delete`/`Directory.Delete`; with delete no longer denied they need no ACL override, and the callback allows them because they come from ImmichDrive's process.

Cloud folder badge updates convert ordinary populated directories to in-sync placeholders, then call `CfSetInSyncState` on later passes. These operations use `WRITE_DAC`, which is not denied by the content-write ACE. They do not grant permission to add or edit files.

**Deliberate gap:** we do NOT deny `AD` (AddSubdirectory): the provider creates month/album/partner folders with a normal `CreateDirectory` (cfapi only bypasses for *file* placeholders, not folders). The only leak is the user can make an empty folder, but never put a file in it (WD denied).

Checked on connect on a background thread. The correct existing ACE is left alone, avoiding a slow remove-and-add operation over large libraries. If an older ACE still denies WriteAttributes or Delete, `EnsureReadOnly` replaces just the app's old ACE in one security-descriptor update, preserving unrelated rules. An `icacls` timeout in cleanup terminates the process before returning, so it cannot continue changing permissions after the next step. The drive is always read-only (no setting). `RemoveReadOnly` remains for disconnect and layout-migration cleanup.

**Connect ordering:** on connect, before the first sync starts (awaited off the UI thread), `SetFolderIcon` writes the root `desktop.ini` (or leaves it alone if the stable icon path is already set), then `EnsureReadOnly` applies the ACE. The icon must come first: the ACE denies creating files, so on a new drive `desktop.ini` could not be written afterwards. A drive from an older version has its delete-blocking ACE replaced here, before the sync's prune deletes anything. Checking a correct ACE is quick. Then, in the background, `EnsureUploadWritable` gives each upload folder its own writable ACL. `desktop.ini` remains Hidden and System; excluding it from the ACL is unnecessary. The root ReadOnly *attribute* makes Explorer read the icon file and does not change the ACL.

## Upload folders

`DriveSecurity.EnsureUploadWritable` creates each folder and runs `icacls /inheritance:r` + `/grant …F` so it escapes the inherited deny. One `UploadService` (a `FileSystemWatcher`) per folder watches it, at any depth: when a dropped file becomes readable-exclusive (finished copying), it `POST /api/assets` (multipart: `assetData`, `deviceAssetId`, `deviceId`, `fileCreatedAt`, `fileModifiedAt`) and **deletes the local file** on success. The asset then reappears in its date/album folders on the next sync, which is its "final destination". Failed uploads are left where they are and retried at the next connect or app start.

Windows reports a folder that is moved in from the same disk, or renamed, as one event and says nothing about the files inside, so the service lists a folder when it arrives. When a large drop overflows the watcher, it lists the whole upload folder instead.

The folders an upload empties are removed once nothing has changed for 10 seconds, so one is not deleted from under a copy that is still adding files. An empty folder the user made stays until the next connect or app start: they may be about to name it or fill it. Starting removes every empty folder, including any left when the app closed before the 10 seconds were up.

`UploadService` also owns the folder's Explorer sync badge through `CloudFolderState`. It converts an ordinary Upload directory to a cloud folder in place, preserving its writable ACL. Startup and upload passes check the actual files recursively: an empty folder is in sync; unfinished copies, failed uploads, and files whose local deletion failed remain pending. File and directory changes (including deletions) invalidate the cached badge, and failed Cloud Files state updates are retried on later ticks. Empty subfolders do not count as uploads, nor does the instructions file below.

### Upload Albums

A file here is also added to the album its folder names, by `AlbumFiler`:

- **The name** is the folder path joined with " - " (`UploadFolders.AlbumNameFor`), because Immich has no nested albums: `Trips\Paris\1.jpg` goes only to "Trips - Paris". A file directly in the folder is uploaded without an album.
- **The album** is one the user owns with exactly that name, or a new one. Albums other people share are never used. The album list is read once per batch.
- **The local file is deleted only after the album step**, because its folder is the only record of the album. Trying again is safe: Immich answers a repeated upload with the asset it already has.
- **Without the album permissions** (a 403), the files stay and the folder shows as pending. After the first refusal the service sends no more files that need an album until the next connect or app start, so a large folder isn't uploaded again and again for nothing. The refusal is logged once.
- **The instructions** (`How to upload to albums.txt`) are written by `UploadReadMe` in the interface language, read-only, put back at the next connect when missing, and rewritten when the language changes. It is an in-sync placeholder that always keeps its content (`CloudFolderState.MarkLocalFileInSync`), and is written again if "Free up space" marked it, because Explorer shows a folder as pending while anything in it is an ordinary file or folder. For the same reason, an empty folder the user made shows its upload folder as pending until it is used (measured 2026-12-21). `UploadFolders.IsReadMe` keeps that file out of uploads, the badge and a drive move.

Moving the drive carries waiting files over with their subfolders; if any can't be moved (a full disk, a file in use), the old upload folders are kept with what is left in them. In both folders, Windows' own `desktop.ini` and `Thumbs.db` are never uploaded and are removed with the folder an upload emptied (`UploadFolders.IsSystemFile`). A layout rebuild leaves the upload folders alone.
