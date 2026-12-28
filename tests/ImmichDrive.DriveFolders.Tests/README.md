# Drive folders harness

Checks what goes where in the drive. It links the production populator (`PlaceholderPopulator`, `DateFolders`, `ExploreFolders`, `DriveTree`), `FolderLayout`, `AssetIndex`, `ImmichClient`, `KeyPermissions` and `PermissionNotes`, and runs them against an in-memory Immich (`StubLibrary.cs`) on a loopback port with a real SQLite index in a temporary folder. `Stubs.cs` writes ordinary files instead of online-only ones and replaces the sync state, the folder permissions, the interface text and NLog.

Covers: every date folder name; a whole drive, a second pass that changes nothing, and a missing file put back; every change from one folder arrangement to another, ending up like a new drive with files moved rather than created again; upgrading a drive whose month folders are at the top; an old folder that holds something else; corrected dates, deleted photos, and renamed albums, partners and people; months that can't be fetched and photos that can't be created; same-named and unnamed people, archived and partners' photos in Explore, and turning Explore off; and the permission notes. After the changes, the index is compared with the files.

Does not prove: that Windows allows the moves or keeps downloads and pins through them, folder permissions, or badges; those need the installed app. That the stub answers like Immich is held by `npm run check:fake-immich`.

Run with `npm test`, or alone with `external/winui-app-kit/scripts/dotnet run --project tests/ImmichDrive.DriveFolders.Tests`. It takes a few seconds.
