using Microsoft.EntityFrameworkCore;
using Muxarr.Core.Extensions;
using Muxarr.Core.Language;
using Muxarr.Core.Models;
using Muxarr.Core.Utilities;
using Muxarr.Data.Entities;
using Muxarr.Data.Extensions;

namespace Muxarr.Tests.Integration;

/// <summary>Real scanner against the committed and derived fixtures.</summary>
[TestClass]
public class MediaScannerIntegrationTests : IntegrationTestBase
{
    [TestMethod]
    public async Task Scan_ComplexMkv_ParsesNineTracksWithExpectedFlags()
    {
        var path = CopyFixture("test_complex.mkv");
        var profile = await Fixture.SeedProfile();

        var file = await Fixture.ScanAndPersist(path, profile);

        Assert.AreEqual("Matroska", file.Snapshot.ContainerType);
        Assert.AreEqual(ContainerFamily.Matroska, file.Snapshot.ContainerType.ToContainerFamily());
        Assert.IsTrue(file.Snapshot.DurationMs > 0, "duration should be populated");
        Assert.IsTrue(file.Size > 0, "size should be populated");
        Assert.AreEqual(9, file.Snapshot.Tracks.Count);
        Assert.AreEqual(9, file.Snapshot.TrackCount);

        var tracks = file.Snapshot.Tracks.OrderBy(t => t.Index).ToList();
        Assert.AreEqual(MediaTrackType.Video, tracks[0].Type);
        Assert.AreEqual(3, tracks.Count(t => t.Type == MediaTrackType.Audio));
        Assert.AreEqual(5, tracks.Count(t => t.Type == MediaTrackType.Subtitles));

        var defaultAudio = tracks.First(t => t.Type == MediaTrackType.Audio && t.IsDefault);
        Assert.AreEqual("English", defaultAudio.LanguageName);
        Assert.IsTrue(tracks.Any(t => t.Type == MediaTrackType.Audio && t.IsCommentary));
        Assert.IsTrue(tracks.Any(t => t.Type == MediaTrackType.Subtitles && t.IsForced));
        Assert.IsTrue(tracks.Any(t => t.Type == MediaTrackType.Subtitles && t.IsHearingImpaired));
    }

    // LANGUAGE/TITLE SimpleTags shadow the header in ffprobe; read it via mkvmerge.
    [TestMethod]
    public async Task Scan_ShadowedTrackTags_ReadsHeaderThroughMkvMerge()
    {
        var path = CopyFixture("shadowtag.mkv");
        var profile = await Fixture.SeedProfile();

        var file = await Fixture.ScanAndPersist(path, profile);

        var tracks = file.Snapshot.Tracks.OrderBy(t => t.Index).ToList();
        Assert.AreEqual(3, tracks.Count);

        // No header language + LANGUAGE=eng tag: the tag fills the gap.
        Assert.AreEqual("eng", tracks[1].LanguageCode);
        Assert.AreEqual("English", tracks[1].LanguageName);
        Assert.AreEqual("Surround", tracks[1].Name);

        // Header dut + stale tags: the header wins and TITLE must not become the name.
        Assert.AreEqual("dut", tracks[2].LanguageCode);
        Assert.AreEqual("Dutch", tracks[2].LanguageName);
        Assert.IsNull(tracks[2].Name);
    }

    // A rescan of an unchanged file must reuse its snapshot row, or value drift churns the table.
    [TestMethod]
    public async Task Rescan_UnchangedMkv_ReusesTheStoredSnapshot()
    {
        var path = CopyFixture("test_complex.mkv");
        var profile = await Fixture.SeedProfile();

        var first = await Fixture.ScanAndPersist(path, profile);
        var second = await Fixture.ScanAndPersist(path, profile);

        Assert.AreEqual(first.SnapshotId, second.SnapshotId, "an unchanged file must keep its snapshot row");
    }

    // The stored profile has to follow the directory that matched, or the scan
    // flags the file against one profile while the queue plans with another.
    [TestMethod]
    public async Task Rescan_UnderADifferentProfile_ReassignsTheFile()
    {
        var path = CopyFixture("test_complex.mkv");
        var movies = await Fixture.SeedProfile("movies");
        var series = await Fixture.SeedProfile("series");

        var file = await Fixture.ScanAndPersist(path, movies);
        Assert.AreEqual(movies.Id, file.ProfileId);

        file = await Fixture.ScanAndPersist(path, series);
        Assert.AreEqual(series.Id, file.ProfileId, "rescan must reassign the file to the matched profile");
    }

    // The scheduled scan never forces, and an unchanged file skips the probe
    // block that owns the only SaveChanges. Reassignment has to survive that.
    [TestMethod]
    public async Task Rescan_WithoutForce_StillReassignsAnUnchangedFile()
    {
        var path = CopyFixture("test_complex.mkv");
        var movies = await Fixture.SeedProfile("movies");
        var series = await Fixture.SeedProfile("series");

        await Fixture.ScanAndPersist(path, movies);

        // Title and OriginalLanguage present is what makes an unchanged file
        // skip the probe, and with it the save.
        await Fixture.WithDbContext(async ctx =>
        {
            var seeded = await ctx.MediaFiles.FirstAsync(x => x.Path == path);
            seeded.Title = "Test Show";
            seeded.OriginalLanguage = "English";
            return await ctx.SaveChangesAsync();
        });

        await Fixture.Scanner.ScanFile(path, false, series);

        var file = await Fixture.WithDbContext(async ctx =>
            await ctx.MediaFiles.FirstAsync(x => x.Path == path));
        Assert.AreEqual(series.Id, file.ProfileId);
    }

    private async Task<Profile> SeedProfileFor(string name, string originalLanguage)
    {
        var seeded = await Fixture.SeedProfile(name);
        return await Fixture.WithDbContext(async ctx =>
        {
            var profile = await ctx.Profiles.FirstAsync(x => x.Id == seeded.Id);
            profile.OriginalLanguages = [originalLanguage];
            profile.SubtitleSettings = new TrackSettings { Enabled = true, AllowedLanguages = [IsoLanguage.Find("English")] };
            await ctx.SaveChangesAsync();
            return profile;
        });
    }

    // Three profiles on one folder, split by original language (#42). The scan visits the folder once per profile.
    [TestMethod]
    public async Task ProfileForAnOriginalLanguage_GetsItsFiles_WhicheverProfileScans()
    {
        var path = CopyFixture("test_complex.mkv");
        var rest = await Fixture.SeedProfile("rest");
        var english = await SeedProfileFor("english", "English");
        var french = await SeedProfileFor("french", "French");

        foreach (var scanning in new[] { rest, english, french, rest })
        {
            await Fixture.Scanner.ScanFile(path, true, scanning, "Film", "English");
            var file = await Fixture.WithDbContext(async ctx => await ctx.MediaFiles.FirstAsync(x => x.Path == path));
            Assert.AreEqual(english.Id, file.ProfileId, $"scanned for {scanning.Name}");
            Assert.IsTrue(file.HasRedundantTracks);
        }

        foreach (var scanning in new[] { english, rest, french })
        {
            await Fixture.Scanner.ScanFile(path, true, scanning, "Film", "German");
            var file = await Fixture.WithDbContext(async ctx => await ctx.MediaFiles.FirstAsync(x => x.Path == path));
            Assert.AreEqual(rest.Id, file.ProfileId, $"scanned for {scanning.Name}");
            Assert.IsFalse(file.HasRedundantTracks);
        }
    }

    [TestMethod]
    public async Task ProfileForAnotherOriginalLanguage_AsksForNoWork_AndDoesNotQueue()
    {
        var path = CopyFixture("test_complex.mkv");
        var french = await SeedProfileFor("french", "French");

        await Fixture.Scanner.ScanFile(path, true, french, "Film", "English");
        var file = await Fixture.WithDbContext(async ctx =>
            await ctx.MediaFiles.WithTracksAndProfile().FirstAsync(x => x.Path == path));

        Assert.IsFalse(file.NeedsWork);
        Assert.IsFalse(await Fixture.Converter.AddMediaToQueue(file));

        // Picked by hand on the file's page it still runs, with the plan that was shown there.
        var subtitles = file.Snapshot.Tracks.Count(t => t.Type == MediaTrackType.Subtitles);
        Assert.IsTrue(await Fixture.Converter.AddMediaToQueue(file, french));
        await Fixture.Converter.RunAsync(CancellationToken.None);
        var after = await Fixture.ScanAndPersist(path, french);
        Assert.IsTrue(after.Snapshot.Tracks.Count(t => t.Type == MediaTrackType.Subtitles) < subtitles);
    }

    // A file that was queued before its profile was limited to other original languages is left as it is.
    [TestMethod]
    public async Task ProfileLimitedAfterQueueing_LeavesTheFileAlone()
    {
        var path = CopyFixture("test_complex.mkv");
        var french = await SeedProfileFor("french", "French");
        await Fixture.Scanner.ScanFile(path, true, french, "Film", "French");
        var file = await Fixture.WithDbContext(async ctx =>
            await ctx.MediaFiles.WithTracksAndProfile().FirstAsync(x => x.Path == path));
        var conversion = await Fixture.SeedConversion(file, file.BuildTargetFromProfile(french));
        var before = new FileInfo(path).Length;

        await Fixture.WithDbContext(async ctx =>
        {
            var row = await ctx.MediaFiles.FirstAsync(x => x.Path == path);
            row.OriginalLanguage = "English";
            return await ctx.SaveChangesAsync();
        });
        await Fixture.Converter.RunAsync(CancellationToken.None);

        await Fixture.AssertStateAsync(conversion.Id, ConversionState.Completed);
        Assert.AreEqual(before, new FileInfo(path).Length);
    }

    // Reassigning the profile without recomputing the flags leaves the row
    // belonging to one profile while its queue-worthy flags describe another.
    [TestMethod]
    public async Task Rescan_UnderAStricterProfile_RecomputesTheFlags()
    {
        var path = CopyFixture("test_complex.mkv");
        var keepAll = await Fixture.SeedProfile("keep-all");
        var seeded = await Fixture.SeedProfile("strict");
        var strict = await Fixture.WithDbContext(async ctx =>
        {
            var p = await ctx.Profiles.FirstAsync(x => x.Id == seeded.Id);
            p.SubtitleSettings = new TrackSettings
            {
                Enabled = true,
                AllowedLanguages = [IsoLanguage.Find("English")]
            };
            await ctx.SaveChangesAsync();
            return p;
        });

        var file = await Fixture.ScanAndPersist(path, keepAll);
        Assert.IsFalse(file.HasRedundantTracks, "keep-all profile drops nothing");

        // Same unchanged-file shape as the reassignment test: no force, so only
        // the profile change can drive the recompute.
        await Fixture.WithDbContext(async ctx =>
        {
            var row = await ctx.MediaFiles.FirstAsync(x => x.Path == path);
            row.Title = "Test Show";
            row.OriginalLanguage = "English";
            return await ctx.SaveChangesAsync();
        });

        await Fixture.Scanner.ScanFile(path, false, strict);

        file = await Fixture.WithDbContext(async ctx =>
            await ctx.MediaFiles.WithTracks().FirstAsync(x => x.Path == path));
        Assert.AreEqual(strict.Id, file.ProfileId);
        Assert.IsTrue(file.HasRedundantTracks, "strict profile drops the non-English subtitles");
    }

    // Issue #103: an ignored file stays in the library but never asks for work, also after a rescan.
    [TestMethod]
    public async Task IgnoredFile_AsksForNoWork_UntilItIsPutBack()
    {
        var path = CopyFixture("test_complex.mkv");
        var seeded = await Fixture.SeedProfile("strict");
        var strict = await Fixture.WithDbContext(async ctx =>
        {
            var p = await ctx.Profiles.FirstAsync(x => x.Id == seeded.Id);
            p.SubtitleSettings = new TrackSettings
            {
                Enabled = true,
                AllowedLanguages = [IsoLanguage.Find("English")]
            };
            await ctx.SaveChangesAsync();
            return p;
        });
        var file = await Fixture.ScanAndPersist(path, strict);
        Assert.IsTrue(file.NeedsWork, "fixture: the strict profile has work for this file");

        async Task<MediaFile> Ignore(bool ignored)
        {
            return await Fixture.WithDbContext(async ctx =>
            {
                await Fixture.Scanner.SetIgnored([file.Id], ignored, ctx);
                return await ctx.MediaFiles.AsNoTracking().FirstAsync(x => x.Id == file.Id);
            });
        }

        await Fixture.SeedConversion(file, file.BuildTargetFromProfile(strict));
        Assert.IsFalse((await Ignore(true)).NeedsWork);
        Assert.AreEqual(0, await Fixture.WithDbContext(async ctx => await ctx.MediaConversions.CountAsync()),
            "what was queued for the file goes with it");

        await Fixture.Scanner.ScanFile(path, true, strict);
        var rescanned = await Fixture.WithDbContext(async ctx => await ctx.MediaFiles.FirstAsync(x => x.Id == file.Id));
        Assert.IsTrue(rescanned.IsIgnored);
        Assert.IsFalse(rescanned.NeedsWork, "a forced rescan must not bring the flags back");

        Assert.IsTrue((await Ignore(false)).NeedsWork);
    }

    // Editing the settings of the profile a file already has moves the goalposts
    // just the same; the recompute must not depend on the profile id changing.
    [TestMethod]
    public async Task Rescan_AfterEditingTheSameProfile_RecomputesTheFlags()
    {
        var path = CopyFixture("test_complex.mkv");
        var profile = await Fixture.SeedProfile("keep-all");

        var file = await Fixture.ScanAndPersist(path, profile);
        Assert.IsFalse(file.HasRedundantTracks, "keep-all profile drops nothing");

        // Unchanged-file shape: Title and OriginalLanguage present skip the
        // probe, so only the always-on recompute can see the edited settings.
        await Fixture.WithDbContext(async ctx =>
        {
            var row = await ctx.MediaFiles.FirstAsync(x => x.Path == path);
            row.Title = "Test Show";
            row.OriginalLanguage = "English";
            return await ctx.SaveChangesAsync();
        });

        var edited = await Fixture.WithDbContext(async ctx =>
        {
            var p = await ctx.Profiles.FirstAsync(x => x.Id == profile.Id);
            p.SubtitleSettings = new TrackSettings
            {
                Enabled = true,
                AllowedLanguages = [IsoLanguage.Find("English")]
            };
            await ctx.SaveChangesAsync();
            return p;
        });

        await Fixture.Scanner.ScanFile(path, false, edited);

        file = await Fixture.WithDbContext(async ctx =>
            await ctx.MediaFiles.WithTracks().FirstAsync(x => x.Path == path));
        Assert.IsTrue(file.HasRedundantTracks,
            "the stricter subtitle rules must be reflected without a profile change");
    }

    // stream.duration on Matroska is the segment length, so borrowing it handed
    // every subtitle the container's length and invented a duration nothing had.
    [TestMethod]
    public async Task Scan_UntaggedMatroska_ReportsNoPerTrackDurations()
    {
        var path = CopyFixture("untagged.mkv");
        var profile = await Fixture.SeedProfile();

        var file = await Fixture.ScanAndPersist(path, profile);

        Assert.IsTrue(file.Snapshot.DurationMs >= 9000,
            $"container should still report the 10s subtitle, got {file.Snapshot.DurationMs}ms");
        CollectionAssert.AreEqual(
            new long[] { 0, 0, 0 },
            file.Snapshot.Tracks.OrderBy(t => t.Index).Select(t => t.DurationMs).ToArray(),
            "no track carries a DURATION tag, so none may claim a length");
    }

    // A global tag masks the segment title in ffprobe and survives every clear we
    // can issue. Reporting it would clear the real title and leave that one behind.
    [TestMethod]
    [DataRow("globaltag.mkv")]
    [DataRow("globaltag-lower.mkv")]
    public async Task Scan_GlobalTitleTag_ReportsNoClearableTitle(string fixture)
    {
        var path = CopyFixture(fixture);
        var profile = await Fixture.SeedProfile(clearFileTitle: true);

        var file = await Fixture.ScanAndPersist(path, profile);

        Assert.IsNull(file.Snapshot.Title, "a masked title is not ours to clear");
        Assert.IsFalse(file.CheckHasNonStandardMetadata(profile),
            "the file must not be queued to clear a title we cannot clear");
    }

    // Without per-track durations a dropped track leaves the validator nothing to
    // measure, so the tail of the file has to supply them.
    [TestMethod]
    public async Task MeasureTrackEndsMs_MeasuresAnUntaggedMatroska()
    {
        var path = CopyFixture("untagged.mkv");
        var profile = await Fixture.SeedProfile();
        var file = await Fixture.ScanAndPersist(path, profile);

        Assert.IsTrue(file.Snapshot.Tracks.All(t => t.DurationMs == 0), "fixture carries no DURATION tags");

        var (ends, error) = await file.MeasureTrackEndsMs();

        Assert.IsNotNull(ends, $"the probe should run on a readable file ({error})");
        var audio = file.Snapshot.Tracks.Single(t => t.Type == MediaTrackType.Audio);
        Assert.IsTrue(ends.TryGetValue(audio.Index, out var end) && end >= 9000,
            $"the 10s audio should be measured off the file, got {end}ms");
    }

    // Files edited outside muxarr must be re-probed before planning against
    // them; untouched files must not be.
    [TestMethod]
    public async Task ScanChangedFiles_RefreshesOnlyWhatChangedOnDisk()
    {
        var changed = CopyFixture("test.mkv");
        var untouched = CopyFixture("test_complex.mkv");
        var profile = await Fixture.SeedProfile();
        await Fixture.ScanAndPersist(changed, profile);
        var untouchedBefore = (await Fixture.ScanAndPersist(untouched, profile)).Snapshot.CapturedAt;

        var stamp = await ProcessExecutor.ExecuteProcessAsync("mkvpropedit",
            $"\"{changed}\" --edit info --set title=\"Changed Outside\"", TimeSpan.FromSeconds(30));
        Assert.IsTrue(stamp.Success, stamp.Error);

        await Fixture.WithDbContext(async ctx =>
        {
            var files = await ctx.MediaFiles.WithTracksAndProfile().ToListAsync();
            await Fixture.Scanner.ScanChangedFiles(files, ctx);
            return 0;
        });

        var after = await Fixture.WithDbContext(async ctx =>
            await ctx.MediaFiles.WithTracks().FirstAsync(f => f.Path == changed));
        Assert.AreEqual("Changed Outside", after.Snapshot.Title, "the edited file should be re-probed");

        var untouchedAfter = await Fixture.WithDbContext(async ctx =>
            await ctx.MediaFiles.WithTracks().FirstAsync(f => f.Path == untouched));
        Assert.AreEqual(untouchedBefore, untouchedAfter.Snapshot.CapturedAt,
            "an untouched file should not be re-probed");
    }

    // A runaway subtitle pushes the container's end far outside a single tail
    // window; the probe has to widen backwards until the other tracks turn up.
    [TestMethod]
    public async Task MeasureTrackEndsMs_FindsTracksEndingFarBeforeTheTail()
    {
        var path = CopyFixture("runaway.mkv");
        var profile = await Fixture.SeedProfile();
        var file = await Fixture.ScanAndPersist(path, profile);

        Assert.IsTrue(file.Snapshot.DurationMs >= 140_000,
            $"the runaway subtitle should stretch the container to ~150s, got {file.Snapshot.DurationMs}ms");

        var (ends, error) = await file.MeasureTrackEndsMs();

        Assert.IsNotNull(ends, $"the probe should run on a readable file ({error})");
        var video = file.Snapshot.Tracks.Single(t => t.Type == MediaTrackType.Video);
        Assert.IsTrue(ends.TryGetValue(video.Index, out var end) && end is >= 2000 and <= 5000,
            $"the 3s video should be measured despite ending ~147s before the container, got {end}ms");
    }

    [TestMethod]
    public async Task Scan_DerivedMp4_PersistsAsMp4Container()
    {
        var path = CopyFixture("test.mp4");
        var profile = await Fixture.SeedProfile();

        var file = await Fixture.ScanAndPersist(path, profile);

        Assert.AreEqual(ContainerFamily.Mp4, file.Snapshot.ContainerType.ToContainerFamily(),
            $"expected Mp4 family, container was: {file.Snapshot.ContainerType}");
        Assert.IsTrue(file.Snapshot.Tracks.Any(t => t.Type == MediaTrackType.Video));
        Assert.IsTrue(file.Snapshot.Tracks.Any(t => t.Type == MediaTrackType.Audio));
    }
}
