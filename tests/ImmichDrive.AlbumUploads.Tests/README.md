# Album upload harness

Checks the `Upload` folder and the `Albums` folder in it: that uploaded files land in the album their folders name. It links the production `UploadService`, `AlbumFiler`, `UploadFolders` and `ImmichClient`, runs them against an in-memory Immich (`StubImmich.cs`) on a loopback port, and stubs `CloudFolderState` and NLog.

Covers: album names from single and nested folders; reusing an owned album, creating a missing one, and leaving albums shared by other people alone, in both album shapes (before and since Immich v3); a key without `album.create`, `albumAsset.create` or `album.read`, and the retry after it is fixed; that folder names outside `Albums` are ignored; a proxy's login page answering an upload; a folder that arrives as one event, a renamed one, an empty one the user just made, and removing emptied and leftover folders, including ones that hold only Windows' own files; the real file watcher; the `Photos` and `Albums` folders that always stay; replacing the `Upload Albums` folder of version 0.3.0; and moving waiting files with the drive, or keeping them when they can't be moved.

Does not prove: that the stub answers like Immich (`npm run check:fake-immich` holds the recorded answers of a real release), how Windows reports a moved folder, or how Explorer shows the folder; those need the installed app.

Run with `npm test`, or alone with `external/winui-app-kit/scripts/dotnet run --project tests/ImmichDrive.AlbumUploads.Tests`. It takes a few seconds.
