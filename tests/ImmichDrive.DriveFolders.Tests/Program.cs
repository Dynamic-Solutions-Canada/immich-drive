// Portable harness for what goes where in the drive: the real populator, index and ImmichClient against
// an in-memory Immich, with ordinary files instead of online-only ones. Exits nonzero (an exception) on
// the first failed check.
using ImmichDrive.DriveFolders.Tests;
using ImmichDrive.Services;
using Microsoft.Data.Sqlite;
using static ImmichDrive.DriveFolders.Tests.StubLibrary;

string temp = Path.Combine(Path.GetTempPath(), "ImmichDrive-drive-folders-" + Guid.NewGuid());
var yearAndMonth = new FolderLayout(FolderOrganization.YearAndMonth, true);
var month = new FolderLayout(FolderOrganization.Month, true);
var year = new FolderLayout(FolderOrganization.Year, true);

try
{
    CheckNames();
    await CheckWholeDriveAsync();
    await CheckEveryLayoutChangeAsync();
    await CheckUpgradeAsync();
    await CheckOpenFileAsync();
    await CheckChangesInImmichAsync();
    await CheckFailuresAsync();
    await CheckExploreAsync();
    await CheckPermissionNotesAsync();
    CheckClosedNotice();
}
finally
{
    SqliteConnection.ClearAllPools();
    if (Directory.Exists(temp))
    {
        Directory.Delete(temp, true);
    }
}

// ── Checks ──────────────────────────────────────────────────────────

void CheckNames()
{
    var december = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    Check(yearAndMonth.FolderFor(december) == @"2026\12 - December", "year then month, with names");
    Check(new FolderLayout(FolderOrganization.YearAndMonth, false).FolderFor(december) == @"2026\12", "year then month, numbers only");
    Check(month.FolderFor(december) == "2026-12 December", "month, with names, as before 0.4.0");
    Check(new FolderLayout(FolderOrganization.Month, false).FolderFor(december) == "2026-12", "month, numbers only");
    Check(year.FolderFor(december) == "2026", "year");
    Check(FolderLayout.SingleMonthFolders(december).All(name =>
            FolderLayout.IsDateFolderName(name.Split('\\')[0]) && (!name.Contains('\\') || FolderLayout.IsMonthInYearName(name.Split('\\')[1]))),
        "every name the app gives is recognised");
    Check(!FolderLayout.IsDateFolderName("Albums") && !FolderLayout.IsDateFolderName("2026 trip") && !FolderLayout.IsMonthInYearName("12 photos"),
        "other names are not");
    Check(DriveFolders.ForLog(@"Explore\People\Alex\a.jpg") == @"Explore\People\..." && DriveFolders.ForLog(@"Explore\Places\Canada\Toronto") == @"Explore\Places\..." &&
        DriveFolders.ForLog(@"Photos\2026") == @"Photos\2026", "names of people and places stay out of the log");
}

async Task CheckWholeDriveAsync()
{
    using var immich = Library();
    var drive = NewDrive(immich, yearAndMonth);
    var result = await drive.Fill();
    Check(result is { Processed: 5, Failures: 0, PeopleDone: true }, $"a first pass handles every photo ({result})");
    drive.Expect("the drive holds every folder",
        @"Photos\2026\12 - December\a.jpg", @"Photos\2026\12 - December\b.jpg", @"Photos\2026\12 - December\b (2).jpg",
        @"Photos\2026\11 - November\d.jpg", @"Photos\2025\12 - December\e.jpg",
        @"Albums\Trip\a.jpg", @"Favorites\b.jpg",
        @"Explore\People\Alex\a.jpg", @"Explore\People\Alex\e.jpg",
        @"Explore\Places\Canada\Toronto\a.jpg", @"Explore\Places\Canada\d.jpg",
        @"Partners\Sam\2026\12 - December\p1.jpg", @"Partners\Sam\2025\01 - January\p2.jpg");
    foreach (string folder in new[] { "", "Photos", @"Photos\2026", @"Photos\2026\12 - December", @"Explore\Places\Canada", @"Partners\Sam\2026" })
    {
        Check(drive.IsInSync(folder), $"'{folder}' shows as in sync");
    }

    int created = CloudPlaceholders.Created, lookups = immich.Lookups;
    DriveSecurity.Restored.Clear();
    await drive.Fill();
    Check(CloudPlaceholders.Created == created && immich.Lookups == lookups, "a second pass changes nothing and asks about no photo");
    Check(drive.Folders().All(folder => DriveSecurity.Restored.Contains(drive.At(folder))) && !DriveSecurity.Restored.Contains(drive.Root),
        "each pass repairs folders an interrupted one left open, and leaves the drive's own rules alone");

    File.Delete(drive.At(@"Photos\2025\12 - December\e.jpg"));
    await drive.Fill();
    Check(File.Exists(drive.At(@"Photos\2025\12 - December\e.jpg")) && immich.Lookups == lookups, "a missing file is put back without asking Immich");
}

async Task CheckEveryLayoutChangeAsync()
{
    FolderLayout[] all = [.. from organization in Enum.GetValues<FolderOrganization>()
                             from names in new[] { true, false }
                             select new FolderLayout(organization, names)];
    foreach (var from in all)
    {
        foreach (var to in all.Where(to => to != from))
        {
            using var immich = Library();
            var fresh = NewDrive(immich, to);
            await fresh.Fill();

            var drive = NewDrive(immich, from);
            await drive.Fill();
            int created = CloudPlaceholders.Created, lookups = immich.Lookups;
            drive.Layout = to;
            var result = await drive.Fill();
            string change = $"{from.Organization}{(from.ShowMonthNames ? "" : " numbers")} to {to.Organization}{(to.ShowMonthNames ? "" : " numbers")}";
            Check(result.Failures == 0 && drive.Folders().SequenceEqual(fresh.Folders()) && drive.PhotosByFolder() == fresh.PhotosByFolder(),
                $"{change}: ends up like a new drive, with no old folders left");
            Check(CloudPlaceholders.Created == created && immich.Lookups == lookups, $"{change}: files are moved, none created again");
            Check(DriveSecurity.OpenNow == 0, $"{change}: no folder stays open for new files");
            drive.CheckIndex(change);
        }
    }
}

async Task CheckUpgradeAsync()
{
    foreach (var layout in new[] { month, yearAndMonth, year })
    {
        using var immich = Library();
        var drive = NewDrive(immich, month);
        await drive.Fill();

        // 0.3.0 kept the month folders at the top of the drive, and had no Explore folder.
        foreach (string folder in Directory.GetDirectories(drive.At("Photos")).Select(path => Path.GetFileName(path)!))
        {
            Directory.Move(drive.At("Photos\\" + folder), drive.At(folder));
            drive.Index.MoveFolder("Photos\\" + folder, folder);
        }

        Directory.Delete(drive.At("Photos"));
        int created = CloudPlaceholders.Created, lookups = immich.Lookups;
        drive.Layout = layout;
        await drive.Fill();
        Check(CloudPlaceholders.Created == created && immich.Lookups == lookups, $"upgrading to {layout.Organization} moves every file");
        Check(!Directory.GetDirectories(drive.Root).Any(path => FolderLayout.IsDateFolderName(Path.GetFileName(path))),
            $"upgrading to {layout.Organization} leaves no date folder at the top");
        drive.CheckIndex($"upgrading to {layout.Organization}");
    }
}

async Task CheckOpenFileAsync()
{
    using var immich = Library();
    var drive = NewDrive(immich, month);
    await drive.Fill();

    // A file the user somehow has in an old folder is not the app's to delete.
    File.WriteAllText(drive.At(@"Photos\2026-11 November\mine.txt"), "mine");
    drive.Layout = year;
    await drive.Fill();
    Check(File.Exists(drive.At(@"Photos\2026-11 November\mine.txt")) && File.Exists(drive.At(@"Photos\2026\d.jpg")),
        "an old folder holding anything else is kept");
}

async Task CheckChangesInImmichAsync()
{
    using var immich = Library();
    var drive = NewDrive(immich, yearAndMonth);
    await drive.Fill();

    int created = CloudPlaceholders.Created;
    immich.Edit("d", photo => photo with { Taken = "2024-02-03" });
    await drive.Fill();
    Check(File.Exists(drive.At(@"Photos\2024\02 - February\d.jpg")) && !Directory.Exists(drive.At(@"Photos\2026\11 - November")) &&
        CloudPlaceholders.Created == created, "a corrected date moves the photo and removes its empty month");

    immich.Photos.RemoveAll(photo => photo.Id is "e" or "p2");
    await drive.Fill();
    Check(!Directory.Exists(drive.At(@"Photos\2025")) && !Directory.Exists(drive.At(@"Partners\Sam\2025")) &&
        !File.Exists(drive.At(@"Explore\People\Alex\e.jpg")), "a deleted photo goes everywhere, with its empty folders");

    immich.Edit("a", photo => photo with { Album = "Journey" });
    immich.Partners["sam"] = "Samuel";
    await drive.Fill();
    Check(Directory.Exists(drive.At(@"Albums\Journey")) && !Directory.Exists(drive.At(@"Albums\Trip")) &&
        File.Exists(drive.At(@"Partners\Samuel\2026\12 - December\p1.jpg")) && !Directory.Exists(drive.At(@"Partners\Sam")),
        "renamed albums and partners get their new names");
    drive.CheckIndex("after changes in Immich");

    immich.Photos.Insert(0, new Photo("new", "2026-12-24"));
    await drive.FillNewest();
    Check(File.Exists(drive.At(@"Photos\2026\12 - December\new.jpg")), "the quick pass adds a new photo");
}

async Task CheckFailuresAsync()
{
    using var immich = Library();
    var drive = NewDrive(immich, yearAndMonth);
    await drive.Fill();

    immich.FailingMonths.Add("2025-12-01");
    immich.Photos.RemoveAll(photo => photo.Id == "d");
    CloudFolderState.InSync.Clear();
    var result = await drive.Fill();
    Check(result.Failures > 0 && File.Exists(drive.At(@"Photos\2025\12 - December\e.jpg")) && File.Exists(drive.At(@"Photos\2026\11 - November\d.jpg")) &&
        File.Exists(drive.At(@"Explore\Places\Canada\d.jpg")), "with a month missing, nothing is removed");
    Check(!drive.IsInSync("") && !drive.IsInSync("Photos"), "and the drive doesn't show as finished");

    immich.FailingMonths.Clear();
    immich.EmptiedMonth = "2024-05-01";
    result = await drive.Fill();
    Check(result.Failures == 0 && !Directory.Exists(drive.At(@"Photos\2024")) && drive.IsInSync(""),
        "a month emptied while it is synced is not a failure and leaves no folder");
    immich.EmptiedMonth = null;
    immich.Photos.Add(new Photo("d2", "2026-11-29"));
    await drive.Fill();
    immich.Photos.RemoveAll(photo => photo.Id == "d2");

    CloudPlaceholders.Failing.Add("x");
    immich.Photos.Add(new Photo("x", "2026-12-05", Country: "France"));
    CloudFolderState.InSync.Clear();
    result = await drive.Fill();
    Check(result.Failures > 0 && !Directory.Exists(drive.At(@"Photos\2026\11 - November")) && !drive.IsInSync("Photos"),
        "a photo that can't be created doesn't stop the rest, and is reported");
    CloudPlaceholders.Failing.Clear();
    result = await drive.Fill();
    Check(result.Failures == 0 && File.Exists(drive.At(@"Photos\2026\12 - December\x.jpg")) && drive.IsInSync(""), "the next pass finishes it");
}

async Task CheckExploreAsync()
{
    using var immich = Library();
    immich.People["also-alex"] = "alex";
    immich.Edit("d", photo => photo with { People = ["also-alex", "unnamed"] });
    immich.Edit("e", photo => photo with { Visibility = "archive", City = "Paris", Country = "France" });
    immich.Edit("p1", photo => photo with { City = "Rome", Country = "Italy" });
    var drive = NewDrive(immich, yearAndMonth);
    await drive.Fill();
    var people = drive.Names(DriveFolders.People);
    Check(people.Count == 2 && people.Contains("Alex") != people.Contains("alex") && people.Any(name => name.EndsWith(" (2)")),
        "two people with one name get a folder each, and unnamed people none");
    Check(drive.Names(DriveFolders.Places).SequenceEqual(["Canada"]), "archived and partners' photos are left out of Places");
    Check(File.Exists(drive.At(@"Photos\2025\12 - December\e.jpg")), "archived photos stay in Photos");

    immich.Edit("a", photo => photo with { City = "Ottawa" });
    immich.People["alex"] = "Alexandra";
    await drive.Fill(includePeople: false);
    Check(drive.Names(DriveFolders.Places + @"\Canada").SequenceEqual(["Ottawa"]), "a changed place is followed");
    Check(!drive.Names(DriveFolders.People).Contains("Alexandra"), "people wait until they are due");
    await drive.Fill();
    Check(drive.Names(DriveFolders.People).Contains("Alexandra"), "a renamed person is followed when they are");

    drive.Explore = false;
    await drive.Fill();
    Check(!Directory.Exists(drive.At("Explore")), "turning Explore off removes it");
    drive.CheckIndex("without Explore");
}

async Task CheckPermissionNotesAsync()
{
    using var immich = Library();
    immich.Denied.UnionWith(["albums", "partners", "people"]);
    var drive = NewDrive(immich, yearAndMonth);
    var result = await drive.Fill();
    Check(result is { Failures: 0, PeopleDone: false }, "a refused list is not a failure, and people are asked for again");
    Check(string.Join("; ", drive.Permissions.Missing.Select(need => need.Permission)) == "album.read; partner.read; person.read",
        "each refused list names its permission");

    PermissionNotes.Update(drive.Root, drive.Permissions.Missing);
    string[] notes = [.. new[] { "Albums", "Partners", @"Explore\People" }.Select(folder => Directory.GetFiles(drive.At(folder)).Single())];
    Check(File.ReadAllText(notes[0]).Contains("album.read") && File.ReadAllText(notes[2]).Contains("person.read"),
        "each empty folder explains which permission it needs");
    Check(DriveSecurity.OpenNow == 0, "the folders are closed again");
    var written = File.GetLastWriteTimeUtc(notes[0]);
    PermissionNotes.Update(drive.Root, drive.Permissions.Missing);
    Check(File.GetLastWriteTimeUtc(notes[0]) == written, "a note that is right is left alone");

    // Uploads aren't asked for by a sync, so a sync doesn't clear them.
    drive.Permissions.Refuse("uploads");
    immich.Denied.Clear();
    result = await drive.Fill();
    PermissionNotes.Update(drive.Root, drive.Permissions.Missing);
    Check(notes.All(note => !File.Exists(note)) && File.Exists(drive.At(@"Albums\Trip\a.jpg")) && result.PeopleDone,
        "adding the permissions fills the folders and removes the notes");
    Check(drive.Permissions.Missing.Single().Permission == "asset.upload", "a refused upload stays until the next connect");
    drive.Permissions.Clear();
    Check(drive.Permissions.Missing.Count == 0, "a new connection starts clean");
}

void CheckClosedNotice()
{
    static KeyPermissions.Need[] Needs(params string[] areas) => [.. KeyPermissions.Optional.Where(need => areas.Contains(need.Area))];

    Check(!KeyPermissions.AnyNew([], "") && KeyPermissions.AnyNew(Needs("people"), ""), "the notice shows only when a permission is missing");
    string closed = KeyPermissions.Dismiss(Needs("people", "album uploads"), "");
    Check(closed == "person.read, album.create, albumAsset.create", "closing it saves each permission it named");
    Check(!KeyPermissions.AnyNew(Needs("people"), closed) && !KeyPermissions.AnyNew(Needs("album uploads"), closed),
        "it stays closed when fewer of them are known to be missing");
    Check(KeyPermissions.AnyNew(Needs("people", "albums"), closed), "it returns for another permission");
    Check(!KeyPermissions.AnyNew(Needs("people", "albums", "album uploads"), KeyPermissions.Dismiss(Needs("albums"), closed)),
        "closing it again keeps what was closed before");
}

// ── Helpers ─────────────────────────────────────────────────────────

// Two photos named b.jpg share a month; e is last year's December; two are a partner's.
StubLibrary Library()
{
    var immich = new StubLibrary();
    immich.Photos.AddRange([
        new("a", "2026-12-20", Album: "Trip", People: ["alex"], City: "Toronto", Country: "Canada"),
        new("b", "2026-12-10", Favorite: true),
        new("c", "2026-12-09", Name: "b.jpg", People: ["unnamed"]),
        new("d", "2026-11-30", Country: "Canada"),
        new("e", "2025-12-31", People: ["alex"]),
        new("p1", "2026-12-24", Owner: "sam"),
        new("p2", "2025-01-01", Owner: "sam"),
    ]);
    immich.Partners["sam"] = "Sam";
    immich.People["alex"] = "Alex";
    immich.People["unnamed"] = "";
    return immich;
}

Drive NewDrive(StubLibrary immich, FolderLayout layout) => new(immich, Path.Combine(temp, Guid.NewGuid().ToString("N")), layout);

void Check(bool condition, string name)
{
    if (!condition)
    {
        throw new Exception(name);
    }

    Console.WriteLine("PASS: " + name);
}

/// <summary>One drive folder with its index and the settings it is filled with.</summary>
internal sealed class Drive(StubLibrary immich, string folder, FolderLayout layout)
{
    public string Root { get; } = Path.Combine(folder, "drive");
    public AssetIndex Index { get; } = new(Path.Combine(folder, "index.db"));
    public FolderLayout Layout { get; set; } = layout;
    public bool Explore { get; set; } = true;
    public KeyPermissions Permissions { get; } = new();

    public string At(string relPath) => Path.Combine(Root, relPath.Replace('\\', Path.DirectorySeparatorChar));

    public bool IsInSync(string relPath) => CloudFolderState.InSync.Contains(relPath.Length == 0 ? Root : At(relPath));

    /// <summary>One full pass, as DriveManager runs it.</summary>
    public Task<PlaceholderPopulator.PopulateResult> Fill(bool includePeople = true)
    {
        Permissions.ExpectSync();
        return Populator().PopulateAsync(includePeople);
    }

    public Task FillNewest() => Populator().PopulateNewestAsync();

    private PlaceholderPopulator Populator() =>
        new(new ImmichClient(immich.Url, "test-key") { AreaRefused = (area, _) => Permissions.Refuse(area) },
            Index, Root, new DriveContents(Layout, Explore));

    /// <summary>The names of the folders in a folder, sorted.</summary>
    public List<string> Names(string relPath) =>
        [.. Directory.GetDirectories(At(relPath)).Select(path => Path.GetFileName(path)!).Order(StringComparer.Ordinal)];

    public List<string> Folders() => Relative(Directory.GetDirectories(Root, "*", SearchOption.AllDirectories));

    /// <summary>Which photos are in which folder. Leaves names out: which copy gets " (2)" may differ.</summary>
    public string PhotosByFolder() => string.Join('\n', Index.AllRows()
        .Select(row => row.Rel[..row.Rel.LastIndexOf('\\')] + ": " + row.AssetId).Order(StringComparer.Ordinal));

    /// <summary>Fails unless the files are exactly these.</summary>
    public void Expect(string name, params string[] files)
    {
        var actual = Relative(Directory.GetFiles(Root, "*", SearchOption.AllDirectories));
        var expected = files.Order(StringComparer.Ordinal).ToList();
        if (!actual.SequenceEqual(expected))
        {
            throw new Exception($"{name}: extra [{string.Join(", ", actual.Except(expected))}], missing [{string.Join(", ", expected.Except(actual))}]");
        }

        Console.WriteLine("PASS: " + name);
    }

    /// <summary>Fails unless the index lists exactly the files on disk, each with the photo it holds.</summary>
    public void CheckIndex(string name)
    {
        var rows = Index.AllRows().Select(row => row.Rel + "=" + row.AssetId).Order(StringComparer.Ordinal);
        var files = Relative(Directory.GetFiles(Root, "*", SearchOption.AllDirectories))
            .Select(file => file + "=" + File.ReadAllText(At(file))).Order(StringComparer.Ordinal);
        if (!rows.SequenceEqual(files))
        {
            throw new Exception($"{name}: the index and the files differ");
        }

        Console.WriteLine($"PASS: {name}: the index matches the files");
    }

    private List<string> Relative(string[] paths) =>
        [.. paths.Select(path => Path.GetRelativePath(Root, path).Replace(Path.DirectorySeparatorChar, '\\')).Order(StringComparer.Ordinal)];
}
