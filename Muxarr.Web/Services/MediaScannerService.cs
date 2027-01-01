using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Muxarr.Core.Config;
using Muxarr.Core.Extensions;
using Muxarr.Core.FFmpeg;
using Muxarr.Core.Utilities;
using Muxarr.Data;
using Muxarr.Data.Entities;
using Muxarr.Data.Extensions;
using Muxarr.Web.Services.Scheduler;

namespace Muxarr.Web.Services;

// ReSharper disable once ClassNeverInstantiated.Global
public class MediaScannerService(
    IServiceScopeFactory serviceScopeFactory,
    ILogger<MediaScannerService> logger,
    ArrSyncService arrSyncService) : ConfigurableServiceBase<ProcessingConfig>(serviceScopeFactory, logger)
{
    // Everything scan-side goes through ffprobe. mkvmerge stays on the write
    // side (remux + mkvpropedit) where it's irreplaceable.
    public static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".webm",
        ".mp4", ".m4v"
    };

    private readonly ConcurrentQueue<ScanDirectory> _directoryQueue = new();
    private readonly SemaphoreSlim _libraryMutationSemaphore = new(1, 1);
    private DateTime _lastScanUpdate = DateTime.MinValue;
    private CancellationTokenSource? _scanCts;

    public override TimeSpan? Interval => Config.ScanIntervalMinutes > 0
        ? TimeSpan.FromMinutes(Config.ScanIntervalMinutes)
        : null;

    public bool IsScanning
    {
        get;
        private set
        {
            if (field == value)
            {
                return;
            }

            field = value;
            ScanningStateChanged?.Invoke(value);
        }
    }

    public event Action<bool>? ScanningStateChanged;

    protected override async Task ExecuteAsync(CancellationToken token)
    {
        ReloadConfig();
        var discovered = new List<int>();
        var lockTaken = false;

        try
        {
            await _libraryMutationSemaphore.WaitAsync(token);
            lockTaken = true;

            var oldCts = Interlocked.Exchange(ref _scanCts, CancellationTokenSource.CreateLinkedTokenSource(token));
            oldCts?.Dispose();
            var linked = _scanCts!.Token;

            IsScanning = true;
            logger.LogInformation("Scan started ({Count} director(ies) queued)", _directoryQueue.Count);

            await arrSyncService.RunAsync(linked);

            while (!linked.IsCancellationRequested && _directoryQueue.TryDequeue(out var directory))
            {
                await ScanDirectory(directory.Path, directory.ForceRescan, directory.Profile, discovered, linked)
                    .ConfigureAwait(false);
            }

            if (linked.IsCancellationRequested)
            {
                logger.LogInformation("Scan cancelled");
                return;
            }

            await PurgeDeleted(linked);
            await PurgeOrphanedSnapshots(linked);
            await ComputeStats();

            logger.LogInformation("Scan completed");
        }
        finally
        {
            IsScanning = false;
            if (lockTaken)
            {
                _libraryMutationSemaphore.Release();
            }
        }

        // After the lock: a conversion swaps the file out briefly, which must not overlap the purge above.
        if (Config.QueueScannedFiles && discovered.Count > 0 && !token.IsCancellationRequested)
        {
            await QueueDiscovered(discovered, token);
        }
    }

    public void Cancel()
    {
        try
        {
            _scanCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public async Task ClearLibraryFiles()
    {
        await _libraryMutationSemaphore.WaitAsync();
        try
        {
            await MediaLibraryLocks.QueueMutation.WaitAsync();
            try
            {
                using var scope = ServiceScopeFactory.CreateScope();
                var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();

                var activeConversions = await context.MediaConversions
                    .CountAsync(x => x.State == ConversionState.New || x.State == ConversionState.Processing);
                if (activeConversions > 0)
                {
                    throw new InvalidOperationException(
                        $"Cannot clear the library while {activeConversions} conversion(s) are queued or processing.");
                }

                var deleted = await context.MediaFiles.ExecuteDeleteAsync();
                logger.LogInformation("Cleared {Count} file(s) from library", deleted);
            }
            finally
            {
                MediaLibraryLocks.QueueMutation.Release();
            }
        }
        finally
        {
            _libraryMutationSemaphore.Release();
        }
    }

    public async Task ScanAll(bool forceRescan)
    {
        await QueueAllDirectories(forceRescan, CancellationToken.None);
        _ = RunAsync(CancellationToken.None);
    }

    // A timed run has nothing queued; only the Library buttons and ScanAll fill the queue.
    public override async Task RunScheduledAsync(CancellationToken token)
    {
        try
        {
            await QueueAllDirectories(false, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not load the directories for the scheduled scan");
            return;
        }

        await RunAsync(token);
    }

    private async Task QueueAllDirectories(bool forceRescan, CancellationToken token)
    {
        using var scope = ServiceScopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        foreach (var profile in await context.Profiles.ToListAsync(token))
        foreach (var directory in profile.Directories)
        {
            _directoryQueue.Enqueue(new ScanDirectory(directory, forceRescan, profile));
        }
    }

    private async Task ScanDirectory(string directory, bool forceRescan, Profile profile, List<int> discovered,
        CancellationToken token)
    {
        if (!Directory.Exists(directory))
        {
            logger.LogWarning("Directory '{Directory}' is not accessible. Skipping scan", directory);
            return;
        }

        logger.LogInformation("Scanning '{Directory}' (force: {ForceRescan})", directory, forceRescan);

        using var scope = ServiceScopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var profiles = await context.Profiles.AsNoTracking().OrderBy(x => x.Id).ToListAsync(token);
        var scanned = 0;

        foreach (var file in Directory.EnumerateFiles(directory, "*.*", SearchOption.AllDirectories))
        {
            if (token.IsCancellationRequested)
            {
                return;
            }

            if (!SupportedExtensions.Contains(Path.GetExtension(file)) || PathFilter.ShouldIgnore(file))
            {
                continue;
            }

            await ScanFileCore(file, forceRescan, profile, profiles, context, discovered: discovered).ConfigureAwait(false);
            scanned++;

            // Update file list.
            if (DateTime.UtcNow - _lastScanUpdate > TimeSpan.FromSeconds(5))
            {
                _lastScanUpdate = DateTime.UtcNow;
                ScanningStateChanged?.Invoke(true);
            }
        }

        logger.LogInformation("Scanned {Count} file(s) in '{Directory}'", scanned, directory);
    }

    // Files the scan just added, including ones skipped as hardlinked before the extra link went away.
    private async Task QueueDiscovered(List<int> ids, CancellationToken token)
    {
        using var scope = ServiceScopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var converter = scope.ServiceProvider.GetRequiredService<MediaConverterService>();
        var files = await context.MediaFiles.WithTracksAndProfile().WhereIdsAsync(ids);

        var queued = 0;
        foreach (var file in files)
        {
            if (token.IsCancellationRequested)
            {
                break;
            }

            // Ignored or fixed since the scan saw it.
            if (!file.NeedsWork)
            {
                continue;
            }

            if (await converter.AddMediaToQueue(file))
            {
                queued++;
            }
        }

        logger.LogInformation("Queued {Queued} of {Count} new file(s) found by the scan", queued, files.Count);
    }

    public async Task ScanFile(string filePath, bool forceRescan, Profile profile,
        string? webhookTitle = null, string? webhookOriginalLanguage = null)
    {
        if (PathFilter.ShouldIgnore(filePath))
        {
            logger.LogDebug("Ignoring artifact file '{FilePath}'", filePath);
            return;
        }

        await _libraryMutationSemaphore.WaitAsync();
        try
        {
            using var scope = ServiceScopeFactory.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var profiles = await context.Profiles.AsNoTracking().OrderBy(x => x.Id).ToListAsync();
            await ScanFileCore(filePath, forceRescan, profile, profiles, context, webhookTitle, webhookOriginalLanguage);
        }
        finally
        {
            _libraryMutationSemaphore.Release();
        }
    }

    private async Task ScanFileCore(string filePath, bool forceRescan, Profile profile, List<Profile> profiles,
        AppDbContext context, string? webhookTitle = null, string? webhookOriginalLanguage = null,
        List<int>? discovered = null)
    {
        // A webhook can fire before the file lands. Creating the row anyway leaves
        // it with no snapshot, which the library page cannot render.
        if (!File.Exists(filePath))
        {
            logger.LogWarning("Skipping scan; file not found on disk: {Path}", filePath);
            return;
        }

        // On a folder shared by profiles per original language, the file's own profile decides what happens to it.
        if (profiles.Any(x => x.OriginalLanguages.Count > 0 && x.Covers(filePath)))
        {
            var language = await OriginalLanguageAfterScan(filePath, forceRescan, context, webhookOriginalLanguage);
            // A file none of them is for is parked on the first one, where it gets no flags.
            profile = profiles.GetBestCandidate(filePath, language) ?? profiles.First(x => x.Covers(filePath));
        }

        var isHardlinked = HardLinkHelper.IsHardlinked(filePath);

        if (profile.SkipHardlinkedFiles && isHardlinked)
        {
            var stale = await context.MediaFiles.FirstOrDefaultAsync(x => x.Path == filePath);
            if (stale != null)
            {
                context.MediaFiles.Remove(stale);
                await context.SaveChangesAsync();
                logger.LogInformation("Removed previously scanned hardlinked file: {Path}", filePath);
            }

            return;
        }

        var dbFile = await context.MediaFiles.WithTracks().FirstOrDefaultAsync(x => x.Path == filePath);
        var isNew = dbFile == null;
        if (dbFile == null)
        {
            dbFile = new MediaFile
            {
                Path = filePath
            };
            context.Add(dbFile);
        }

        // Follow the directory that matched, or the scan flags against one profile
        // while the queue plans with another.
        dbFile.ProfileId = profile.Id;
        dbFile.IsHardlinked = isHardlinked;
        var sidecarsBefore = dbFile.SubtitleFiles;
        await ScanMediaFile(dbFile, forceRescan, context, profile, webhookTitle, webhookOriginalLanguage);
        var sidecarsChanged = !ReferenceEquals(sidecarsBefore, dbFile.SubtitleFiles);

        // The file can still vanish between the check above and the probe. Drop the
        // new row rather than let a later save insert it with no snapshot.
        if (dbFile.Snapshot is null && context.Entry(dbFile).State == EntityState.Added)
        {
            context.Entry(dbFile).State = EntityState.Detached;
            return;
        }

        // Editing a profile moves the goalposts for the flags, and an unchanged
        // file never reaches the probe that recomputes them. Pure in-memory work
        // over tracks we already loaded, so it is cheap enough to always run.
        if (dbFile.Snapshot is { Tracks.Count: > 0 })
        {
            ApplyProfileFlags(dbFile, profile);
        }

        // ScanMediaFile only saves when it probed, so an unchanged file on a
        // scheduled scan would drop everything set above.
        if (context.Entry(dbFile).State == EntityState.Modified)
        {
            await context.SaveChangesAsync();
        }

        if ((isNew && dbFile.NeedsWork) || (sidecarsChanged && dbFile.HasMisplacedSubtitles))
        {
            discovered?.Add(dbFile.Id);
        }
    }

    // The original language ScanMediaFile is about to store for this file.
    private static async Task<string?> OriginalLanguageAfterScan(string path, bool forceRescan, AppDbContext context,
        string? webhookOriginalLanguage)
    {
        var stored = await context.MediaFiles.AsNoTracking().FirstOrDefaultAsync(x => x.Path == path);
        if (stored != null && !forceRescan && !stored.NeedsArrProbe())
        {
            return stored.OriginalLanguage;
        }

        var info = context.MediaInfos.FindByFilePath(path);
        if (info != null)
        {
            return info.OriginalLanguage;
        }

        return string.IsNullOrEmpty(webhookOriginalLanguage) ? stored?.OriginalLanguage : webhookOriginalLanguage;
    }

    public async Task SetIgnored(IReadOnlyCollection<int> fileIds, bool ignored, AppDbContext context)
    {
        var files = await context.MediaFiles.WithTracksAndProfile().WhereIdsAsync(fileIds);
        foreach (var file in files)
        {
            file.IsIgnored = ignored;

            // A file that was never probed gets its flags from the next scan.
            if (ignored || file.Snapshot != null)
            {
                ApplyProfileFlags(file, file.Profile);
            }

            if (ignored)
            {
                // What was already waiting in the queue for it goes too.
                await context.MediaConversions
                    .Where(c => c.MediaFileId == file.Id && c.State == ConversionState.New)
                    .ExecuteDeleteAsync();
            }
        }

        await context.SaveChangesAsync();
    }

    private static void ApplyProfileFlags(MediaFile file, Profile? profile)
    {
        // An ignored file never asks for work, so no filter, count or automatic queue picks it up.
        // Neither does one whose original language its profile is not for.
        if (file.IsIgnored || profile?.AppliesTo(file.OriginalLanguage) == false)
        {
            file.HasRedundantTracks = false;
            file.HasNonStandardMetadata = false;
            file.HasRemovableChapters = false;
            file.HasMisplacedSubtitles = false;
            return;
        }

        var target = file.BuildTargetFromProfile(profile);
        var embeddedKept = target.Tracks.Count(t => t.SourcePath == null) + target.ExtractedSubtitles.Count;
        file.HasRedundantTracks = profile != null && embeddedKept < file.Snapshot.TrackCount;
        file.HasNonStandardMetadata = file.CheckHasNonStandardMetadata(profile, target);
        file.HasRemovableChapters = profile is { RemoveChapters: true } && file.Snapshot.HasChapters;
        file.HasMisplacedSubtitles = target.ExtractedSubtitles.Count > 0 || target.Tracks.Any(t => t.SourcePath != null);
    }

    // A file edited or restored outside muxarr would plan against the wrong snapshot.
    public async Task ScanChangedFiles(IEnumerable<MediaFile> files, AppDbContext context)
    {
        foreach (var file in files)
        {
            var info = new FileInfo(file.Path);
            if (info.Exists && file.NeedsFileProbe(info))
            {
                await ScanMediaFile(file, true, context, file.Profile);
            }
        }
    }

    public async Task ScanMediaFile(MediaFile dbFile, bool forceRescan, AppDbContext context, Profile? profile,
        string? webhookTitle = null, string? webhookOriginalLanguage = null)
    {
        var fileInfo = new FileInfo(dbFile.Path);

        // A missing file (deleted/moved/offline drive) makes FileInfo.Length below throw.
        if (!fileInfo.Exists)
        {
            logger.LogWarning("Skipping scan; file not found on disk: {Path}", dbFile.Path);
            return;
        }

        // Sidecars change without the video changing, so they are read every scan.
        var sidecars = SubtitleFile.Find(dbFile.Path, dbFile.SubtitleFiles);
        if (!SameSidecars(dbFile.SubtitleFiles, sidecars))
        {
            dbFile.SubtitleFiles = sidecars;
        }

        // ReSharper disable once EntityFramework.NPlusOne.IncompleteDataUsage
        if (forceRescan || dbFile.NeedsArrProbe() || dbFile.NeedsFileProbe(fileInfo))
        {
            if (forceRescan || dbFile.NeedsArrProbe())
            {
                var mediaInfo = context.MediaInfos.FindByFilePath(dbFile.Path);
                if (mediaInfo != null)
                {
                    dbFile.Title = mediaInfo.Title;
                    dbFile.OriginalLanguage = mediaInfo.OriginalLanguage;
                }
                else
                {
                    // Fall back to metadata from webhook payload when MediaInfo hasn't been synced yet
                    if (!string.IsNullOrEmpty(webhookTitle))
                    {
                        dbFile.Title = webhookTitle;
                    }

                    if (!string.IsNullOrEmpty(webhookOriginalLanguage))
                    {
                        dbFile.OriginalLanguage = webhookOriginalLanguage;
                    }
                }
            }

            // ReSharper disable once EntityFramework.NPlusOne.IncompleteDataUsage
            if (forceRescan || dbFile.NeedsFileProbe(fileInfo))
            {
                var probe = await dbFile.SetFileDataFromFFprobe();
                if (probe.Result == null)
                {
                    logger.LogWarning("ffprobe failed for '{Path}': {Error}", dbFile.Path, probe.Error);
                }
                else if (dbFile.HasScanWarning)
                {
                    logger.LogInformation("ffprobe warning for '{Path}': {Warning}", dbFile.Path, probe.Error);
                }

                ApplyProfileFlags(dbFile, profile);
            }

            dbFile.Size = fileInfo.Length;
            dbFile.UpdatedDate = DateTime.UtcNow;
            dbFile.FileLastWriteTime = fileInfo.LastWriteTime.ToUniversalTime();
            dbFile.FileCreationTime = fileInfo.CreationTime.ToUniversalTime();

            await context.SaveChangesAsync();
        }
    }

    // The language is in the comparison so a record made by an older reading of the name is corrected.
    private static bool SameSidecars(List<SubtitleFile> a, List<SubtitleFile> b)
    {
        return a.Count == b.Count && a.Zip(b).All(p =>
            p.First.Suffix == p.Second.Suffix && p.First.Size == p.Second.Size
            && p.First.LastWriteTime == p.Second.LastWriteTime && p.First.LanguageName == p.Second.LanguageName
            && p.First.Problem == p.Second.Problem && p.First.Charset == p.Second.Charset);
    }

    private async Task PurgeDeleted(CancellationToken token)
    {
        using var scope = ServiceScopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var profiles = await context.Profiles.ToListAsync(token);

        var allDirectories = profiles.SelectMany(p => p.Directories).Distinct().ToList();

        // Only purge files from directories that are currently reachable.
        // If a directory is offline we leave its records intact and warn.
        var inaccessible = allDirectories.Where(d => !Directory.Exists(d)).ToList();
        if (inaccessible.Count > 0)
        {
            logger.LogDebug("Skipping purge for {Count} inaccessible director(ies): {Directories}", inaccessible.Count,
                string.Join(", ", inaccessible));
        }

        // Project only Id/Path to avoid loading heavy JSON columns (Tracks, ProbeOutput) into memory
        var files = await context.MediaFiles
            .Select(f => new { f.Id, f.Path })
            .ToListAsync(token);

        var idsToRemove = files
            .Where(f =>
                // Never purge files that live under an offline directory
                !inaccessible.Any(dir => f.Path.StartsWith(dir)) &&
                (PathFilter.ShouldIgnore(f.Path) ||
                 !File.Exists(f.Path) || !profiles.Any(p => p.Directories.Any(dir => f.Path.StartsWith(dir)))))
            .Select(f => f.Id)
            .ToList();

        if (idsToRemove.Count > 0)
        {
            await context.MediaFiles
                .Where(f => idsToRemove.Contains(f.Id))
                .ExecuteDeleteAsync(token);
            logger.LogInformation("Purged {Count} deleted/orphaned file(s) from library", idsToRemove.Count);
        }
    }

    private async Task PurgeOrphanedSnapshots(CancellationToken token)
    {
        using var scope = ServiceScopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var deleted = await context.MediaSnapshots
            .Where(s =>
                !context.MediaFiles.Any(f => f.SnapshotId == s.Id) &&
                !context.MediaConversions.Any(c => c.BeforeSnapshotId == s.Id) &&
                !context.MediaConversions.Any(c => c.AfterSnapshotId == s.Id))
            .ExecuteDeleteAsync(token);

        if (deleted > 0)
        {
            logger.LogInformation("Purged {Count} orphaned snapshot(s)", deleted);
        }
    }

    private async Task ComputeStats()
    {
        using var scope = ServiceScopeFactory.CreateScope();
        var statsService = scope.ServiceProvider.GetRequiredService<LibraryStatsService>();
        await statsService.ComputeAndCacheAsync();
    }
}

public record ScanDirectory(string Path, bool ForceRescan, Profile Profile);
