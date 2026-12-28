using System.Collections.Concurrent;
using System.IO;
using System.Threading;

namespace ImmichDrive.Services;

/// <summary>
/// Watches the writable <c>Upload</c> folder (<see cref="UploadFolders"/>). Any file dropped there is
/// uploaded to Immich, added to the album its folder names when it is in <c>Upload\Albums</c>, and
/// then deleted locally; it reappears in its date/album folders on the next sync (its "final
/// destination"). This folder is the only place the user can add to the otherwise read-only drive.
/// </summary>
public sealed class UploadService : IDisposable
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    private readonly ImmichClient _client;
    private readonly string _uploadDir;
    private readonly AlbumFiler _albums;
    private readonly ConcurrentDictionary<string, byte> _pending = new(StringComparer.OrdinalIgnoreCase);
    private FileSystemWatcher? _watcher;
    private Timer? _timer;
    private int _busy;
    private int _folderChangeVersion;

    /// <summary>The state last shown for each folder with a badge, and the contents version it was for.</summary>
    private readonly Dictionary<string, (bool InSync, int Version)> _reported = [];
    private long _lastChange;

    /// <summary>Folders an upload has emptied. Only the pass holding <see cref="_busy"/> touches it.</summary>
    private readonly HashSet<string> _emptied = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// How long the upload folder must be quiet before the folders an upload emptied are removed, so
    /// one isn't deleted from under a copy that is still adding files to it.
    /// </summary>
    public TimeSpan EmptyFolderDelay { get; init; } = TimeSpan.FromSeconds(10);

    /// <param name="client">The connected Immich client.</param>
    /// <param name="uploadDir">The folder to watch, at any depth.</param>
    /// <param name="albums">Files the uploads from <c>Albums</c> in the album their folder names.</param>
    public UploadService(ImmichClient client, string uploadDir, AlbumFiler albums)
    {
        _client = client;
        _uploadDir = uploadDir;
        _albums = albums;
    }

    public void Start()
    {
        foreach (string name in UploadFolders.Standing)
        {
            Directory.CreateDirectory(Path.Combine(_uploadDir, name));
        }

        RemoveLeftoverFolders();

        _watcher = new FileSystemWatcher(_uploadDir)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                NotifyFilters.Size | NotifyFilters.LastWrite,
        };
        _watcher.Created += OnArrived;
        _watcher.Changed += OnChanged;
        _watcher.Deleted += OnChanged;
        _watcher.Renamed += OnArrived;
        _watcher.Error += OnWatcherError;
        _watcher.EnableRaisingEvents = true;

        // Watch first so a drop during the initial scan cannot be missed.
        EnqueueFilesIn(_uploadDir);

        RefreshFolderSyncState();

        _timer = new Timer(_ => _ = ProcessPendingAsync(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    }

    private void OnChanged(object sender, FileSystemEventArgs e) => Enqueue(e.FullPath);

    /// <summary>
    /// A file or folder was created, moved in or renamed. Windows reports a folder moved in from the
    /// same disk, or renamed, as one event and says nothing about the files inside it.
    /// </summary>
    private void OnArrived(object sender, FileSystemEventArgs e)
    {
        Enqueue(e.FullPath);
        if (Directory.Exists(e.FullPath))
        {
            EnqueueFilesIn(e.FullPath);
        }
    }

    /// <summary>A large drop can overflow the watcher, which then loses events; look at the folder instead.</summary>
    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        Logger.Warn(e.GetException(), "Upload watcher missed changes; checking the whole folder");
        NoteChange();
        EnqueueFilesIn(_uploadDir);
    }

    private void Enqueue(string path)
    {
        NoteChange();
        if (File.Exists(path) && UploadFolders.IsUpload(path))
        {
            _pending[path] = 0;
        }
    }

    private void EnqueueFilesIn(string folder)
    {
        try
        {
            foreach (string file in UploadFolders.PendingFiles(folder))
            {
                _pending[file] = 0;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn(ex, "Could not list the files to upload in {0}", folder);
        }
    }

    /// <summary>Records that the folder changed: its badge may be stale, and it isn't quiet yet.</summary>
    private void NoteChange()
    {
        Interlocked.Increment(ref _folderChangeVersion);
        Volatile.Write(ref _lastChange, Environment.TickCount64);
    }

    private async Task ProcessPendingAsync()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1)
        {
            return;
        }

        try
        {
            // Report pending before a potentially slow upload starts.
            RefreshFolderSyncState();
            _albums.StartBatch();
            foreach (var path in _pending.Keys.ToList())
            {
                if (!File.Exists(path)) { _pending.TryRemove(path, out _); continue; }
                if (!IsStable(path))
                {
                    continue;                 // still being written/copied
                }

                _pending.TryRemove(path, out _);

                if (await SendAsync(path))
                {
                    try { File.Delete(path); } catch (Exception ex) { Logger.Warn(ex, "Delete after upload failed: {0}", path); }
                    _emptied.Add(Path.GetDirectoryName(path)!);
                    Logger.Info("Uploaded {0}", Path.GetFileName(path));
                }
                else
                {
                    Logger.Warn("Upload failed (left in place for retry): {0}", Path.GetFileName(path));
                }
            }
            RemoveEmptiedFolders();
        }
        catch (Exception ex) { Logger.Warn(ex, "Upload processing failed"); }
        finally
        {
            // Failed uploads leave files behind even though they are no longer in _pending.
            RefreshFolderSyncState();
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    /// <summary>
    /// Uploads one file and, when it is in the albums folder, adds it to the album its folder names.
    /// True only when both are done, so the local file, whose folder is the only record of the album,
    /// stays until then. Trying again is safe: Immich answers a file it already has with the same asset.
    /// </summary>
    private async Task<bool> SendAsync(string path)
    {
        string? albumName = UploadFolders.AlbumNameFor(_uploadDir, path);
        if (albumName != null && _albums.Refused)
        {
            return false;   // the key can't file into albums, so don't send the whole file for nothing
        }

        string? assetId = await _client.UploadAssetAsync(path);
        if (assetId == null)
        {
            return false;
        }

        return albumName == null || await _albums.AddAsync(assetId, albumName);
    }

    /// <summary>
    /// Shows whether everything is uploaded, on the folders inside first and then on the upload folder
    /// itself. A folder that isn't there (the user removed it while the app was closed) is skipped.
    /// </summary>
    private void RefreshFolderSyncState()
    {
        foreach (string folder in UploadFolders.Standing.Select(name => Path.Combine(_uploadDir, name)))
        {
            if (Directory.Exists(folder))
            {
                ReportSyncState(folder);
            }
        }

        ReportSyncState(_uploadDir);
    }

    /// <summary>
    /// Reports completion from the actual folder contents, not the processing queue. A failed
    /// upload, unfinished copy, or failed local deletion must keep the folder pending. Successful
    /// reports are cached until contents change; failed state updates are retried on the next tick.
    /// </summary>
    private void ReportSyncState(string folder)
    {
        int version = Volatile.Read(ref _folderChangeVersion);
        bool inSync;
        try
        {
            inSync = !UploadFolders.PendingFiles(folder).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn(ex, "Could not inspect Upload folder sync state");
            inSync = false;
        }

        // A concurrent drop invalidates an empty snapshot. The next tick will inspect it again.
        if (version != Volatile.Read(ref _folderChangeVersion))
        {
            inSync = false;
        }

        if (_reported.TryGetValue(folder, out var last) && last == (inSync, version))
        {
            return;
        }

        if (CloudFolderState.SetInSync(folder, inSync))
        {
            _reported[folder] = (inSync, version);
        }
    }

    /// <summary>A file is "stable" once it can be opened exclusively (nothing else is still writing it).</summary>
    private static bool IsStable(string path)
    {
        try
        {
            using var s = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return s.Length > 0;
        }
        catch { return false; }
    }

    /// <summary>
    /// Removes the folders the uploads emptied, once nothing has changed for
    /// <see cref="EmptyFolderDelay"/>. A folder the user has just created is not one of them, so it
    /// stays while they name it and find the files to put in it.
    /// </summary>
    private void RemoveEmptiedFolders()
    {
        if (_emptied.Count == 0 ||
            Environment.TickCount64 - Volatile.Read(ref _lastChange) < EmptyFolderDelay.TotalMilliseconds)
        {
            return;
        }

        foreach (string emptied in _emptied)
        {
            // Up through the parents too: "Trips" goes once "Trips\Paris" was the last thing in it.
            string? folder = emptied;
            while (folder != null && folder.Length > _uploadDir.Length && TryRemoveIfEmpty(folder))
            {
                folder = Path.GetDirectoryName(folder);
            }
        }

        _emptied.Clear();
    }

    /// <summary>
    /// Removes empty folders left from before this start (the app closed before it got to them, or the
    /// user took the files back out), since Explorer shows the upload folder as pending while one is there.
    /// </summary>
    private void RemoveLeftoverFolders()
    {
        try
        {
            // Longest path first, so a folder that held only empty folders is empty by its turn.
            foreach (string folder in Directory.GetDirectories(_uploadDir, "*", SearchOption.AllDirectories)
                .OrderByDescending(path => path.Length))
            {
                TryRemoveIfEmpty(folder);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Debug(ex, "Could not look for leftover folders in {0}", _uploadDir);
        }
    }

    /// <summary>
    /// True when the folder is gone afterwards; false when it still holds something, can't be removed, or
    /// is one that always stays.
    /// </summary>
    private bool TryRemoveIfEmpty(string folder)
    {
        if (UploadFolders.IsStanding(_uploadDir, folder))
        {
            return false;
        }

        try
        {
            if (Directory.Exists(folder))
            {
                var entries = Directory.GetFileSystemEntries(folder);
                if (!entries.All(entry => UploadFolders.IsSystemFile(entry) && File.Exists(entry)))
                {
                    return false;
                }

                foreach (string systemFile in entries)
                {
                    File.SetAttributes(systemFile, FileAttributes.Normal);
                    File.Delete(systemFile);
                }

                // Explorer marks a folder that has a desktop.ini read-only, which blocks deleting it.
                new DirectoryInfo(folder).Attributes &= ~FileAttributes.ReadOnly;
                Directory.Delete(folder);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Debug(ex, "Could not remove the uploaded folder {0}", folder);
            return false;
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        if (_watcher != null) { _watcher.EnableRaisingEvents = false; _watcher.Dispose(); }
    }
}
