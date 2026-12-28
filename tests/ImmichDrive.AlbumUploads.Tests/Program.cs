// Portable harness for the Upload folder and the Albums folder in it: the real UploadService, AlbumFiler, UploadFolders
// and ImmichClient against an in-memory Immich. Exits nonzero (an exception) on the first failed check.
using System.Reflection;
using ImmichDrive.AlbumUploads.Tests;
using ImmichDrive.Services;

var process = typeof(UploadService).GetMethod("ProcessPendingAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
var arrived = typeof(UploadService).GetMethod("OnArrived", BindingFlags.Instance | BindingFlags.NonPublic)!;
string temp = Path.Combine(Path.GetTempPath(), "ImmichDrive-album-uploads-" + Guid.NewGuid());

try
{
    CheckAlbumNames();
    await CheckFilingAsync(oldAlbumShape: false);
    await CheckFilingAsync(oldAlbumShape: true);
    await CheckMissingPermissionsAsync("album.create");
    await CheckMissingPermissionsAsync("albumAsset.create");
    await CheckMissingAlbumReadAsync();
    await CheckPlainUploadAsync();
    await CheckLoginPageAsync();
    await CheckFoldersAsync();
    await CheckWatcherAsync();
    CheckRelocation();
    CheckLegacyFolder();
}
finally
{
    if (Directory.Exists(temp))
    {
        Directory.Delete(temp, true);
    }
}

// ── Checks ──────────────────────────────────────────────────────────

void CheckAlbumNames()
{
    string root = Path.Combine(temp, "names");
    string? Name(params string[] parts) => UploadFolders.AlbumNameFor(root, Path.Combine([root, .. parts]));
    Check(Name("a.jpg") == null && Name("Albums", "a.jpg") == null, "a file directly in Upload or Albums has no album");
    Check(Name("Photos", "Trips", "a.jpg") == null && Name("Trips", "a.jpg") == null, "folders outside Albums name no album");
    Check(Name("Albums", "Trips", "a.jpg") == "Trips", "one folder names the album");
    Check(Name("Albums", "Trips", "Paris", "a.jpg") == "Trips - Paris", "nested folder names are joined");
    Check(Name("Albums", "Trips", "2026", "Paris & Rome", "a.jpg") == "Trips - 2026 - Paris & Rome", "every level is part of the name");
    Check(UploadFolders.Contains(Path.Combine("Upload", "Albums", "x")) && UploadFolders.Contains("upload") &&
        !UploadFolders.Contains("Uploads") && !UploadFolders.Contains(Path.Combine("Albums", "Upload")),
        "only the upload folder is writable");
}

async Task CheckFilingAsync(bool oldAlbumShape)
{
    string shape = oldAlbumShape ? " (albums before Immich v3)" : "";
    using var immich = new StubImmich { OldAlbumShape = oldAlbumShape };
    var shared = immich.Add("Trips - Paris", StubImmich.SomeoneElse);
    var mine = immich.Add("Pets", StubImmich.Me);
    var (service, dir) = AlbumsFolder(immich);
    using var _ = service;

    Drop(dir, "Trips/Paris/1.jpg", "Trips/Paris/2.jpg", "Trips/London/3.jpg", "Trips/4.jpg", "Pets/5.jpg", "6.jpg");
    File.WriteAllText(Path.Combine(dir, UploadFolders.ReadMeFileName), "instructions");
    Arrive(service, dir);
    await Process(service);

    int InAlbum(string name) => immich.Albums.Single(a => a.Name == name && a.Owner == StubImmich.Me).Assets.Count;
    Check(immich.AssetCount == 6, "every file is uploaded, and the instructions are not" + shape);
    Check(InAlbum("Trips - Paris") == 2 && InAlbum("Trips - London") == 1 && InAlbum("Trips") == 1,
        "each file is in the one album its folders name" + shape);
    Check(shared.Assets.Count == 0, "an album someone else shares is left alone" + shape);
    Check(mine.Assets.Count == 1 && immich.Albums.Count(a => a.Name == "Pets") == 1, "an owned album is reused" + shape);
    Check(Remaining(dir) == 0 && CloudFolderState.Last == true, "the folder ends up empty and in sync" + shape);
    Check(File.Exists(Path.Combine(dir, UploadFolders.ReadMeFileName)), "the instructions stay" + shape);

    // The same photo again, and another one, in a later batch.
    int albums = immich.Albums.Count;
    Drop(dir, "Trips/Paris/1.jpg", "Trips/Paris/7.jpg");
    Arrive(service, dir);
    await Process(service);
    Check(InAlbum("Trips - Paris") == 3 && immich.Albums.Count == albums && Remaining(dir) == 0,
        "a later folder with the same name adds to the same album" + shape);
}

async Task CheckMissingPermissionsAsync(string permission)
{
    using var immich = new StubImmich();
    immich.Denied.Add(permission);
    int refusals = 0;
    var (service, dir) = AlbumsFolder(immich, () => refusals++);
    using (service)
    {
        Drop(dir, "Trips/1.jpg", "Trips/2.jpg", "Trips/3.jpg", "4.jpg");
        Arrive(service, dir);
        await Process(service);
        Check(Remaining(dir) == 3 && CloudFolderState.Last == false, $"without {permission}, files for albums stay and show as pending");
        Check(immich.Count("POST /assets") <= 2, $"without {permission}, files are not all sent for nothing");
        Check(refusals == 1, $"without {permission}, the refusal is reported");
    }

    // The user fixes the key and restarts.
    immich.Denied.Clear();
    using var retry = new UploadService(Client(immich), Path.GetDirectoryName(dir)!, new AlbumFiler(Client(immich)));
    Arrive(retry, dir);
    await Process(retry);
    Check(Remaining(dir) == 0 && immich.AssetCount == 4 && immich.Albums.Single().Assets.Count == 3,
        $"with {permission} added, the files are filed without a second copy");
}

async Task CheckMissingAlbumReadAsync()
{
    using var immich = new StubImmich();
    immich.Add("Trips", StubImmich.Me);
    immich.Denied.Add("album.read");
    var (service, dir) = AlbumsFolder(immich);
    using var _ = service;
    Drop(dir, "Trips/1.jpg");
    Arrive(service, dir);
    await Process(service);
    Check(immich.Albums.Count == 1 && Remaining(dir) == 1, "without album.read, no second album is created");
}

async Task CheckPlainUploadAsync()
{
    using var immich = new StubImmich();
    string dir = NewFolder();
    using var service = new UploadService(Client(immich), dir, new AlbumFiler(Client(immich)));
    Drop(dir, "DCIM/100CANON/1.jpg", "2.jpg", "Photos/Trips/3.jpg");
    Arrive(service, dir);
    await Process(service);
    Check(immich.AssetCount == 3 && Remaining(dir) == 0 && immich.Albums.Count == 0 && immich.Count("GET /albums") == 0,
        "outside Albums, folder names are ignored");
}

async Task CheckLoginPageAsync()
{
    using var immich = new StubImmich { LoginPage = true };
    string dir = NewFolder();
    using var service = new UploadService(Client(immich), dir, new AlbumFiler(Client(immich)));
    Drop(dir, "1.jpg");
    Arrive(service, dir);
    await Process(service);
    Check(Remaining(dir) == 1, "a success answer that isn't Immich's keeps the local file");
}

async Task CheckFoldersAsync()
{
    using var immich = new StubImmich();
    var (service, dir) = AlbumsFolder(immich);
    using var _ = service;
    string named = Path.Combine(dir, "New folder");
    Directory.CreateDirectory(named);
    Arrive(service, named);
    Drop(dir, "Trips/Paris/1.jpg");
    Arrive(service, Path.Combine(dir, "Trips"));   // the one event Windows raises for a moved-in folder
    await Process(service);
    Check(immich.AssetCount == 1, "files inside a folder that arrived as one event are uploaded");
    Check(Directory.Exists(Path.Combine(dir, "Trips", "Paris")), "an emptied folder stays while the folder is busy");

    await Task.Delay(400);
    await Process(service);
    Check(!Directory.Exists(Path.Combine(dir, "Trips")), "emptied folders are removed once it is quiet, parents included");
    Check(Directory.Exists(named), "an empty folder the user just made is not removed");

    Drop(dir, "Icons/3.jpg", "Icons/desktop.ini", "Icons/Thumbs.db");
    Arrive(service, Path.Combine(dir, "Icons"));
    await Process(service);
    await Task.Delay(400);
    await Process(service);
    Check(immich.AssetCount == 2 && !Directory.Exists(Path.Combine(dir, "Icons")),
        "Windows' own files are not uploaded and don't keep an emptied folder");

    string renamed = Path.Combine(dir, "Garden");
    File.WriteAllText(Path.Combine(named, "2.jpg"), "2");
    Directory.Move(named, renamed);
    Arrive(service, renamed);
    await Process(service);
    Check(immich.Albums.Any(a => a.Name == "Garden") && immich.Albums.All(a => a.Name != "New folder"),
        "a renamed folder uses its new name");
}

async Task CheckWatcherAsync()
{
    using var immich = new StubImmich();
    var (service, dir) = AlbumsFolder(immich);
    using var _ = service;
    Directory.CreateDirectory(Path.Combine(dir, "Left", "over"));
    Drop(dir, "Waiting/0.jpg");
    service.Start();
    Check(!Directory.Exists(Path.Combine(dir, "Left")) && File.Exists(Path.Combine(dir, "Waiting", "0.jpg")),
        "starting removes leftover empty folders and keeps waiting files");
    string upload = Path.GetDirectoryName(dir)!;
    Check(Directory.Exists(dir) && Directory.Exists(Path.Combine(upload, "Photos")), "starting creates the Photos and Albums folders");
    string outside = NewFolder();
    Drop(outside, "Trips/Paris/1.jpg", "Trips/2.jpg");
    Directory.Move(Path.Combine(outside, "Trips"), Path.Combine(dir, "Trips"));

    var deadline = DateTime.UtcNow.AddSeconds(15);
    while (Directory.Exists(Path.Combine(dir, "Trips")) && DateTime.UtcNow < deadline)
    {
        await Task.Delay(100);
    }

    Check(immich.AssetCount == 3 && !Directory.Exists(Path.Combine(dir, "Trips")), "the real watcher uploads a moved-in folder and clears it");
    Check(Directory.Exists(dir) && Directory.Exists(Path.Combine(upload, "Photos")), "the Photos and Albums folders stay when they are empty");
}

void CheckRelocation()
{
    string oldRoot = NewFolder(), newRoot = NewFolder();
    string oldAlbums = Path.Combine(oldRoot, UploadFolders.Upload, UploadFolders.Albums);
    string newAlbums = Path.Combine(newRoot, UploadFolders.Upload, UploadFolders.Albums);
    Drop(oldAlbums, "Trips/Paris/1.jpg", "2.jpg", UploadFolders.ReadMeFileName);
    Drop(Path.Combine(oldRoot, UploadFolders.Upload), "3.jpg");
    Drop(newAlbums, "2.jpg");
    Check(UploadFolders.MovePendingFiles(oldRoot, newRoot), "moving the drive reports that every waiting file moved");
    Check(File.Exists(Path.Combine(newAlbums, "Trips", "Paris", "1.jpg")), "moving the drive keeps the folders that name albums");
    Check(File.Exists(Path.Combine(newAlbums, "2 (2).jpg")) && File.Exists(Path.Combine(newRoot, UploadFolders.Upload, "3.jpg")),
        "moving the drive keeps every waiting file");
    Check(!File.Exists(Path.Combine(newAlbums, UploadFolders.ReadMeFileName)), "the old instructions are not moved");

    // A file where the folder has to go makes the move fail.
    Drop(oldAlbums, "Blocked/4.jpg");
    Drop(newAlbums, "Blocked");
    Check(!UploadFolders.MovePendingFiles(oldRoot, newRoot) && File.Exists(Path.Combine(oldAlbums, "Blocked", "4.jpg")),
        "a waiting file that can't be moved is reported and left in place");
}

void CheckLegacyFolder()
{
    // 0.3.0 kept the albums folder at the top of the drive.
    string root = NewFolder();
    string legacy = Path.Combine(root, UploadFolders.LegacyAlbums), albums = Path.Combine(root, UploadFolders.Upload, UploadFolders.Albums);
    Drop(legacy, "Trips/Paris/1.jpg", "2.jpg", "How to upload to albums.txt", "desktop.ini");
    Drop(albums, "2.jpg");
    UploadFolders.MoveLegacyAlbums(root);
    Check(File.Exists(Path.Combine(albums, "Trips", "Paris", "1.jpg")) && File.Exists(Path.Combine(albums, "2 (2).jpg")) && !Directory.Exists(legacy),
        "the old Upload Albums folder's files move to Upload/Albums and the folder goes");
    Check(!File.Exists(Path.Combine(albums, "How to upload to albums.txt")), "its instructions go with it");
    UploadFolders.MoveLegacyAlbums(root);

    Drop(legacy, "Trips/Paris/1.jpg/3.jpg");
    UploadFolders.MoveLegacyAlbums(root);
    Check(File.Exists(Path.Combine(legacy, "Trips", "Paris", "1.jpg", "3.jpg")), "a file that can't be moved keeps the old folder");
    File.Delete(Path.Combine(albums, "Trips", "Paris", "1.jpg"));
    UploadFolders.MoveLegacyAlbums(root);
    Check(File.Exists(Path.Combine(albums, "Trips", "Paris", "1.jpg", "3.jpg")) && !Directory.Exists(legacy), "and moves at a later try, once it can");
}

// ── Helpers ─────────────────────────────────────────────────────────

// The Albums folder of a new Upload folder, with the service that watches both.
(UploadService Service, string Dir) AlbumsFolder(StubImmich immich, Action? onRefused = null)
{
    string upload = NewFolder();
    string dir = Directory.CreateDirectory(Path.Combine(upload, UploadFolders.Albums)).FullName;
    var client = Client(immich, onRefused);
    return (new UploadService(client, upload, new AlbumFiler(client)) { EmptyFolderDelay = TimeSpan.FromMilliseconds(300) }, dir);
}

ImmichClient Client(StubImmich immich, Action? onRefused = null) =>
    new(immich.Url, "test-key") { AreaRefused = (_, _) => onRefused?.Invoke() };

string NewFolder() => Directory.CreateDirectory(Path.Combine(temp, Guid.NewGuid().ToString("N"))).FullName;

// Each file's content is its own name, so equal names are the same photo to the server.
void Drop(string dir, params string[] files)
{
    foreach (string file in files)
    {
        string path = Path.Combine(dir, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, Path.GetFileName(file));
    }
}

void Arrive(UploadService service, string path) =>
    arrived.Invoke(service, [service, new FileSystemEventArgs(WatcherChangeTypes.Created, Path.GetDirectoryName(path)!, Path.GetFileName(path))]);

Task Process(UploadService service) => (Task)process.Invoke(service, null)!;

int Remaining(string dir) => UploadFolders.PendingFiles(dir).Count();

void Check(bool condition, string name)
{
    if (!condition)
    {
        throw new Exception(name);
    }

    Console.WriteLine("PASS: " + name);
}
