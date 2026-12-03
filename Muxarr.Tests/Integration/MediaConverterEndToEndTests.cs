using Microsoft.EntityFrameworkCore;
using Muxarr.Core.Models;
using Muxarr.Core.Extensions;
using Muxarr.Core.FFmpeg;
using Muxarr.Core.Language;
using Muxarr.Core.Utilities;
using Muxarr.Data.Entities;
using Muxarr.Data.Extensions;
using Muxarr.Web.Services;

namespace Muxarr.Tests.Integration;

/// <summary>
/// End-to-end conversion tests: real scan, real mkvpropedit / mkvmerge /
/// ffmpeg, assert on file + DB state. Uses custom conversions so the
/// converter keeps the ConversionPlan instead of rebuilding from profile.
/// </summary>
[TestClass]
public class MediaConverterEndToEndTests : IntegrationTestBase
{
    [TestMethod]
    public async Task Skip_WhenTargetEqualsCurrent_LeavesFileByteIdentical()
    {
        var path = CopyFixture("test_complex.mkv");
        var profile = await Fixture.SeedProfile();
        var file = await Fixture.ScanAndPersist(path, profile);

        var hashBefore = FileAssertions.Sha256(path);
        var sizeBefore = new FileInfo(path).Length;

        var target = file.BuildTargetFromCustom(file.Snapshot.Tracks.ToSnapshots());
        var conversion = await Fixture.SeedConversion(file, target, true);

        await Fixture.Converter.RunAsync(CancellationToken.None);

        var result = await Fixture.AssertStateAsync(conversion.Id, ConversionState.Completed);
        Assert.AreEqual(100, result.Progress);
        Assert.AreEqual(0, result.SizeDifference);
        Assert.IsTrue(File.Exists(path), "original file should still exist");
        FileAssertions.AssertSha256Equals(path, hashBefore, "Skip path must not touch the file");
        Assert.AreEqual(sizeBefore, new FileInfo(path).Length);
        FileAssertions.AssertNoStrayArtifacts(TempDir, Path.GetFileName(path));
    }

    // An MP4 target always inherits Faststart from the source via the resolver;
    // the planner must still recognize it as unchanged and skip.
    [TestMethod]
    public async Task Skip_Mp4_TargetEqualsCurrent_LeavesFileByteIdentical()
    {
        var path = CopyFixture("test_complex.mp4");
        var profile = await Fixture.SeedProfile();
        var file = await Fixture.ScanAndPersist(path, profile);

        var hashBefore = FileAssertions.Sha256(path);

        var target = file.BuildTargetFromCustom(file.Snapshot.Tracks.ToSnapshots());
        var conversion = await Fixture.SeedConversion(file, target, true);

        await Fixture.Converter.RunAsync(CancellationToken.None);

        var result = await Fixture.AssertStateAsync(conversion.Id, ConversionState.Completed);
        Assert.AreEqual(0, result.SizeDifference);
        FileAssertions.AssertSha256Equals(path, hashBefore, "Skip path must not touch the file");
        FileAssertions.AssertNoStrayArtifacts(TempDir, Path.GetFileName(path));
    }

    [TestMethod]
    public async Task MetadataEdit_Matroska_FlipsDefaultFlagInPlace()
    {
        var path = CopyFixture("test_complex.mkv");
        var profile = await Fixture.SeedProfile();
        var file = await Fixture.ScanAndPersist(path, profile);

        var currentDefault = file.Snapshot.Tracks.First(t => t.Type == MediaTrackType.Audio && t.IsDefault);
        var newDefault = file.Snapshot.Tracks.First(t => t.Type == MediaTrackType.Audio && !t.IsDefault);

        var targetTracks = file.Snapshot.Tracks.ToSnapshots();
        targetTracks.First(t => t.Index == currentDefault.Index).IsDefault = false;
        targetTracks.First(t => t.Index == newDefault.Index).IsDefault = true;
        var target = file.BuildTargetFromCustom(targetTracks);

        var conversion = await Fixture.SeedConversion(file, target, true);

        await Fixture.Converter.RunAsync(CancellationToken.None);

        await Fixture.AssertStateAsync(conversion.Id, ConversionState.Completed);

        // Re-probe the real file; the flags must actually have changed.
        var probed = await FileAssertions.ProbeAsync(path);
        var promoted = probed.Snapshot.Tracks.First(t => t.Index == newDefault.Index);
        var demoted = probed.Snapshot.Tracks.First(t => t.Index == currentDefault.Index);
        Assert.IsTrue(promoted.IsDefault, $"track #{newDefault.Index} should be default after mkvpropedit");
        Assert.IsFalse(demoted.IsDefault, $"track #{currentDefault.Index} should no longer be default");
        Assert.AreEqual(9, probed.Snapshot.Tracks.Count, "metadata edit must not change track count");
        FileAssertions.AssertNoStrayArtifacts(TempDir, Path.GetFileName(path));
    }

    // A stale LANGUAGE tag hid the header, so verify fell through to a futile remux.
    [TestMethod]
    public async Task MetadataEdit_Matroska_LanguageOverride_ConvergesDespiteShadowTag()
    {
        var path = CopyFixture("shadowtag.mkv");
        var profile = await Fixture.SeedProfile();
        var file = await Fixture.ScanAndPersist(path, profile);

        var targetTracks = file.Snapshot.Tracks.ToSnapshots();
        var dutch = targetTracks.First(t => t.LanguageCode == "dut");
        dutch.LanguageName = "French";
        dutch.LanguageCode = "fre";
        var target = file.BuildTargetFromCustom(targetTracks);

        var conversion = await Fixture.SeedConversion(file, target, true);

        await Fixture.Converter.RunAsync(CancellationToken.None);

        var result = await Fixture.AssertStateAsync(conversion.Id, ConversionState.Completed);
        Assert.IsFalse(result.LogText().Contains("Falling through to remux"),
            "language edit must verify clean in-place, not fall through to a remux");

        var probed = await FileAssertions.ProbeAsync(path);
        var edited = probed.Snapshot.Tracks.First(t => t.Index == dutch.Index);
        Assert.AreEqual("fre", edited.LanguageCode, "language override should survive the rescan");

        // Closed only if a fresh plan has nothing left to do; anything else re-flags forever.
        var replan = ConversionPlanner.Plan(probed.Snapshot, probed.BuildTargetFromCustom(targetTracks));
        Assert.AreEqual(ConversionPlanner.ConversionStrategy.Skip, replan.Strategy,
            "a re-plan after the edit must have nothing left to change");
        FileAssertions.AssertNoStrayArtifacts(TempDir, Path.GetFileName(path));
    }

    [TestMethod]
    public async Task LiveProgress_FollowsTheRunningConversion()
    {
        var path = CopyFixture("test_complex.mkv");
        var profile = await Fixture.SeedProfile();
        var file = await Fixture.ScanAndPersist(path, profile);
        var droppedSub = file.Snapshot.Tracks.First(t => t.Type == MediaTrackType.Subtitles);
        var target = file.BuildTargetFromCustom(file.Snapshot.Tracks.Where(t => t.Index != droppedSub.Index).ToSnapshots());
        var conversion = await Fixture.SeedConversion(file, target, true);

        var samples = new List<(int Reported, int? Live)>();
        void OnChanged(ConverterProgressEvent e)
        {
            if (e.Conversion.Id == conversion.Id && e.Conversion.State == ConversionState.Processing)
            {
                samples.Add((e.Conversion.Progress, Fixture.Converter.LiveProgress(conversion.Id)));
            }
        }

        Fixture.Converter.ConverterStateChanged += OnChanged;
        try
        {
            await Fixture.Converter.RunAsync(CancellationToken.None);
        }
        finally
        {
            Fixture.Converter.ConverterStateChanged -= OnChanged;
        }

        await Fixture.AssertStateAsync(conversion.Id, ConversionState.Completed);
        Assert.IsTrue(samples.Any(s => s.Reported > 0), "expected progress past 0% during the run");
        foreach (var (reported, live) in samples)
        {
            Assert.AreEqual(reported, live);
        }

        Assert.IsNull(Fixture.Converter.LiveProgress(conversion.Id), "nothing is running once the queue is empty");
        Assert.IsNull(Fixture.Converter.LiveProgress(conversion.Id + 1000));
    }

    [TestMethod]
    public async Task Pause_SurvivesARestart()
    {
        var path = CopyFixture("test_complex.mkv");
        var profile = await Fixture.SeedProfile();
        var file = await Fixture.ScanAndPersist(path, profile);
        var hashBefore = FileAssertions.Sha256(path);
        var droppedSub = file.Snapshot.Tracks.First(t => t.Type == MediaTrackType.Subtitles);
        var target = file.BuildTargetFromCustom(file.Snapshot.Tracks.Where(t => t.Index != droppedSub.Index).ToSnapshots());

        Fixture.Converter.TogglePause();
        var conversion = await Fixture.SeedConversion(file, target, true);

        var restarted = Fixture.CreateConverter();
        await restarted.RunAsync(CancellationToken.None);

        Assert.IsTrue(restarted.IsPaused, "a restart must keep the queue paused");
        await Fixture.AssertStateAsync(conversion.Id, ConversionState.New);
        FileAssertions.AssertSha256Equals(path, hashBefore, "a paused queue must not touch the file");

        restarted.TogglePause();
        await restarted.RunAsync(CancellationToken.None);
        await Fixture.AssertStateAsync(conversion.Id, ConversionState.Completed);

        var again = Fixture.CreateConverter();
        await again.RunAsync(CancellationToken.None);
        Assert.IsFalse(again.IsPaused, "resuming must survive a restart too");
    }

    // The worker plans again from the file's own profile, which dropped a profile picked for one run.
    [TestMethod]
    public async Task ProfilePickedForOneRun_IsTheOneTheConversionUses()
    {
        var path = CopyFixture("test_complex.mkv");
        var keepAll = await Fixture.SeedProfile("keep-all");
        var seeded = await Fixture.SeedProfile("english-subs");
        var englishSubs = await Fixture.WithDbContext(async ctx =>
        {
            var p = await ctx.Profiles.FirstAsync(x => x.Id == seeded.Id);
            p.SubtitleSettings = new TrackSettings { Enabled = true, AllowedLanguages = [IsoLanguage.Find("English")] };
            await ctx.SaveChangesAsync();
            return p;
        });
        var file = await Fixture.ScanAndPersist(path, keepAll);
        var subtitles = file.Snapshot.Tracks.Count(t => t.Type == MediaTrackType.Subtitles);

        Assert.IsTrue(await Fixture.Converter.AddMediaToQueue(file, englishSubs));
        await Fixture.Converter.RunAsync(CancellationToken.None);

        var probed = await FileAssertions.ProbeAsync(path);
        Assert.IsTrue(probed.Snapshot.Tracks.Count(t => t.Type == MediaTrackType.Subtitles) < subtitles,
            "the picked profile removes the subtitles that are not English");
    }

    [TestMethod]
    public async Task Remux_Matroska_DropsSubtitleTrack()
    {
        var path = CopyFixture("test_complex.mkv");
        var profile = await Fixture.SeedProfile();
        var file = await Fixture.ScanAndPersist(path, profile);

        var originalTrackCount = file.Snapshot.Tracks.Count;
        var originalSubCount = file.Snapshot.Tracks.Count(t => t.Type == MediaTrackType.Subtitles);
        var droppedSub = file.Snapshot.Tracks.First(t => t.Type == MediaTrackType.Subtitles);

        var keptTracks = file.Snapshot.Tracks
            .Where(t => t.Index != droppedSub.Index)
            .ToSnapshots();
        var target = file.BuildTargetFromCustom(keptTracks);

        var conversion = await Fixture.SeedConversion(file, target, true);

        await Fixture.Converter.RunAsync(CancellationToken.None);

        var result = await Fixture.AssertStateAsync(conversion.Id, ConversionState.Completed);
        Assert.IsTrue(result.SizeAfter > 0, "size after must be populated");

        // mkvmerge renumbers remaining tracks from 0, so assert on counts per type.
        var probed = await FileAssertions.ProbeAsync(path);
        Assert.AreEqual(originalTrackCount - 1, probed.Snapshot.Tracks.Count,
            "remux must reduce track count by exactly one");
        Assert.AreEqual(originalSubCount - 1,
            probed.Snapshot.Tracks.Count(t => t.Type == MediaTrackType.Subtitles),
            "subtitle track count must drop by one");
        await FileAssertions.AssertContainerFamily(path, ContainerFamily.Matroska);
        FileAssertions.AssertNoStrayArtifacts(TempDir, Path.GetFileName(path));
    }

    [TestMethod]
    public async Task Remux_Mp4_DropsAudioTrack_ViaFFmpeg()
    {
        var path = CopyFixture("test_complex.mp4");
        var profile = await Fixture.SeedProfile();
        var file = await Fixture.ScanAndPersist(path, profile);

        var originalTrackCount = file.Snapshot.Tracks.Count;
        var originalAudioCount = file.Snapshot.Tracks.Count(t => t.Type == MediaTrackType.Audio);
        Assert.IsTrue(originalAudioCount >= 2,
            $"test_complex.mp4 should have >=2 audio tracks to drop one; got {originalAudioCount}");

        var droppedAudio = file.Snapshot.Tracks.Last(t => t.Type == MediaTrackType.Audio);
        var keptTracks = file.Snapshot.Tracks
            .Where(t => t.Index != droppedAudio.Index)
            .ToSnapshots();
        var target = file.BuildTargetFromCustom(keptTracks);

        var conversion = await Fixture.SeedConversion(file, target, true);

        await Fixture.Converter.RunAsync(CancellationToken.None);

        await Fixture.AssertStateAsync(conversion.Id, ConversionState.Completed);

        var probed = await FileAssertions.ProbeAsync(path);
        Assert.AreEqual(originalTrackCount - 1, probed.Snapshot.Tracks.Count);
        Assert.AreEqual(originalAudioCount - 1,
            probed.Snapshot.Tracks.Count(t => t.Type == MediaTrackType.Audio));
        await FileAssertions.AssertContainerFamily(path, ContainerFamily.Mp4);
        FileAssertions.AssertNoStrayArtifacts(TempDir, Path.GetFileName(path));
    }

    // The delta nulls an unchanged Faststart and the converter restores it for
    // the writer; losing that restore would strip the layout on every remux.
    [TestMethod]
    public async Task Remux_Mp4_FaststartSource_KeepsFaststartLayout()
    {
        var source = CopyFixture("test_complex.mp4", "faststart_src.mp4");
        var path = TempPath("faststart.mp4");
        var make = await ProcessExecutor.ExecuteProcessAsync("ffmpeg",
            $"-y -loglevel error -i \"{source}\" -c copy -movflags +faststart \"{path}\"",
            TimeSpan.FromSeconds(60));
        Assert.IsTrue(make.Success, make.Error);

        var profile = await Fixture.SeedProfile();
        var file = await Fixture.ScanAndPersist(path, profile);
        Assert.IsTrue(file.Snapshot.HasFaststart, "the prepared source should scan as faststart");

        var droppedAudio = file.Snapshot.Tracks.Last(t => t.Type == MediaTrackType.Audio);
        var keep = file.Snapshot.Tracks
            .Where(t => t.Index != droppedAudio.Index)
            .ToSnapshots();
        var conversion = await Fixture.SeedConversion(file, file.BuildTargetFromCustom(keep), true);

        await Fixture.Converter.RunAsync(CancellationToken.None);

        await Fixture.AssertStateAsync(conversion.Id, ConversionState.Completed);

        Assert.IsTrue(FFmpeg.IsFaststartLayout(path),
            "a remux of a faststart source must keep the progressive layout");
        FileAssertions.AssertNoStrayArtifacts(TempDir, Path.GetFileName(path));
    }

    [TestMethod]
    public async Task Remux_OutputTooShort_ValidatorRejects_RestoresFromBackup()
    {
        // truncated.mkv advertises two 10s tracks but its packets stop early,
        // so mkvmerge happily writes a ~6s output. Nothing else catches this,
        // which trips OutputValidator and triggers .muxbak rollback.
        var path = CopyFixture("truncated.mkv");
        var profile = await Fixture.SeedProfile();
        var file = await Fixture.ScanAndPersist(path, profile);

        Assert.IsTrue(file.Snapshot.Tracks.LongestDurationMs() >= 9000,
            $"truncated fixture should still advertise ~10s tracks, got " +
            $"{file.Snapshot.Tracks.LongestDurationMs()}ms");

        var hashBefore = FileAssertions.Sha256(path);
        var sizeBefore = new FileInfo(path).Length;

        // Keep every track, so the shortfall can only be real data loss.
        // Reordering is what pulls this onto the remux path.
        var reordered = file.Snapshot.Tracks.OrderByDescending(t => t.Index).ToSnapshots();
        var target = file.BuildTargetFromCustom(reordered);

        var conversion = await Fixture.SeedConversion(file, target, true);

        await Fixture.Converter.RunAsync(CancellationToken.None);

        var result = await Fixture.AssertStateAsync(conversion.Id, ConversionState.Failed);
        StringAssert.Contains(result.LogText(), "truncated",
            $"log should mention the duration mismatch that tripped the validator. Log: {result.LogText()}");

        // Rollback must leave the original byte-identical to pre-conversion.
        Assert.IsTrue(File.Exists(path), "original file must still exist");
        Assert.AreEqual(sizeBefore, new FileInfo(path).Length,
            "restored file must match pre-conversion size");
        FileAssertions.AssertSha256Equals(path, hashBefore,
            "restored file must be byte-identical to the pre-conversion source");
        FileAssertions.AssertNoStrayArtifacts(TempDir, Path.GetFileName(path));
    }

    // Issue #97: a source whose data stops early or has a damaged stretch used to
    // come out short and complete, because its untagged tracks were measured on
    // the same broken data. Dropping a track takes the container off as yardstick.
    [TestMethod]
    [DataRow("cutoff.mkv", "its tracks stop at")]
    [DataRow("damaged.mkv", "mkvmerge could not read part")]
    public async Task Remux_DamagedSource_FailsAndKeepsTheOriginal(string fixture, string expectedLog)
    {
        var path = CopyFixture(fixture);
        var profile = await Fixture.SeedProfile();
        var file = await Fixture.ScanAndPersist(path, profile);
        var hashBefore = FileAssertions.Sha256(path);

        var keep = file.Snapshot.Tracks
            .Where(t => !(t.Type == MediaTrackType.Audio && t.LanguageCode == "ger"))
            .ToSnapshots();
        var conversion = await Fixture.SeedConversion(file, file.BuildTargetFromCustom(keep), true);

        await Fixture.Converter.RunAsync(CancellationToken.None);

        var result = await Fixture.AssertStateAsync(conversion.Id, ConversionState.Failed);
        StringAssert.Contains(result.LogText(), expectedLog);
        FileAssertions.AssertSha256Equals(path, hashBefore, "the original must be left untouched");
        FileAssertions.AssertNoStrayArtifacts(TempDir, Path.GetFileName(path));
    }

    // A .muxbak that cannot be deleted (AV scanner, indexer) must not roll the
    // finished swap back over the validated output.
    [TestMethod]
    public async Task Remux_BackupDeleteFails_KeepsTheFinishedSwap()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Relies on ReadOnly blocking File.Delete, which only Windows enforces");
        }

        var path = CopyFixture("test_complex.mkv");
        var profile = await Fixture.SeedProfile();
        var file = await Fixture.ScanAndPersist(path, profile);

        var droppedSub = file.Snapshot.Tracks.First(t => t.Type == MediaTrackType.Subtitles);
        var keptTracks = file.Snapshot.Tracks
            .Where(t => t.Index != droppedSub.Index)
            .ToSnapshots();
        var target = file.BuildTargetFromCustom(keptTracks);
        var conversion = await Fixture.SeedConversion(file, target, true);

        // A rename carries the ReadOnly attribute to the .muxbak where it makes
        // File.Delete throw, while the swap's moves themselves go through.
        File.SetAttributes(path, FileAttributes.ReadOnly);
        var backup = path + ".muxbak";
        try
        {
            await Fixture.Converter.RunAsync(CancellationToken.None);

            var result = await Fixture.ReloadConversion(conversion.Id);
            Assert.AreEqual(ConversionState.Failed, result.State,
                $"backup cleanup failure still fails the conversion. Log:\n{result.LogText()}");
            Assert.IsTrue(File.Exists(backup), "the undeletable backup should still be present");

            var probed = await FileAssertions.ProbeAsync(path);
            Assert.AreEqual(file.Snapshot.Tracks.Count - 1, probed.Snapshot.Tracks.Count,
                "the finished swap must survive the failed backup delete");
        }
        finally
        {
            if (File.Exists(backup))
            {
                File.SetAttributes(backup, FileAttributes.Normal);
            }
        }
    }

    // asymmetric.mkv is 3s video + 10s audio, so its container reports 10s.
    // Dropping the audio leaves a complete 3s file - the validator used to call
    // that truncation and roll back. Issues #18 and #37.
    [TestMethod]
    public async Task Remux_DroppingTheLongestTrack_IsNotTruncation()
    {
        var path = CopyFixture("asymmetric.mkv");
        var profile = await Fixture.SeedProfile();
        var file = await Fixture.ScanAndPersist(path, profile);

        Assert.IsTrue(file.Snapshot.DurationMs >= 9000,
            $"asymmetric fixture should report >=9s container duration, got {file.Snapshot.DurationMs}ms");

        var videoOnly = file.Snapshot.Tracks
            .Where(t => t.Type == MediaTrackType.Video)
            .ToSnapshots();
        var target = file.BuildTargetFromCustom(videoOnly);

        var conversion = await Fixture.SeedConversion(file, target, true);

        await Fixture.Converter.RunAsync(CancellationToken.None);

        await Fixture.AssertStateAsync(conversion.Id, ConversionState.Completed);

        var probed = await FileAssertions.ProbeAsync(path);
        Assert.AreEqual(1, probed.Snapshot.Tracks.Count);
        Assert.IsTrue(probed.Snapshot.DurationMs < 5000,
            $"output should be the 3s video, got {probed.Snapshot.DurationMs}ms");
        FileAssertions.AssertNoStrayArtifacts(TempDir, Path.GetFileName(path));
    }

    // Same drop, on a file where no track reports a length. The expectation used
    // to fall back to the container, which is the track being dropped.
    [TestMethod]
    public async Task Remux_DroppingTheLongestTrack_WithoutDurationTags_IsNotTruncation()
    {
        var path = CopyFixture("untagged.mkv");
        var profile = await Fixture.SeedProfile();
        var file = await Fixture.ScanAndPersist(path, profile);

        var keep = file.Snapshot.Tracks
            .Where(t => t.Type != MediaTrackType.Audio)
            .ToSnapshots();
        var conversion = await Fixture.SeedConversion(file, file.BuildTargetFromCustom(keep), true);

        await Fixture.Converter.RunAsync(CancellationToken.None);

        await Fixture.AssertStateAsync(conversion.Id, ConversionState.Completed);

        var probed = await FileAssertions.ProbeAsync(path);
        Assert.AreEqual(2, probed.Snapshot.Tracks.Count);
        Assert.IsTrue(probed.Snapshot.DurationMs < 5000,
            $"output should be the 3s video, got {probed.Snapshot.DurationMs}ms");
        FileAssertions.AssertNoStrayArtifacts(TempDir, Path.GetFileName(path));
    }

    // Trim rides along on a remux it did not cause: the subtitle is what needs
    // dropping, and the 10s audio gets cut back to the video while it happens.
    [TestMethod]
    public async Task Remux_TrimToVideoLength_RidesAlongAndCutsOverlongAudio()
    {
        var path = CopyFixture("untagged.mkv");
        var profile = await Fixture.SeedProfile(trimToVideoLength: true);
        var file = await Fixture.ScanAndPersist(path, profile);

        var keep = file.Snapshot.Tracks
            .Where(t => t.Type != MediaTrackType.Subtitles)
            .ToSnapshots();
        var target = file.BuildTargetFromCustom(keep);
        target.TrimToVideoLength = true;

        var conversion = await Fixture.SeedConversion(file, target, true);

        await Fixture.Converter.RunAsync(CancellationToken.None);

        await Fixture.AssertStateAsync(conversion.Id, ConversionState.Completed);

        var probed = await FileAssertions.ProbeAsync(path);
        Assert.AreEqual(2, probed.Snapshot.Tracks.Count, "only the subtitle was dropped");
        Assert.IsTrue(probed.Snapshot.DurationMs < 5000,
            $"the 10s audio should be cut back to the 3s video, got {probed.Snapshot.DurationMs}ms");
        FileAssertions.AssertNoStrayArtifacts(TempDir, Path.GetFileName(path));
    }

    // The issue #18 shape: a runaway subtitle ends minutes past an untagged
    // video, outside any single tail window. The swap used to be refused.
    [TestMethod]
    public async Task Remux_DroppingTheRunawaySubtitle_FarPastTheVideo_Completes()
    {
        var path = CopyFixture("runaway.mkv");
        var profile = await Fixture.SeedProfile();
        var file = await Fixture.ScanAndPersist(path, profile);

        var keep = file.Snapshot.Tracks
            .Where(t => t.Type != MediaTrackType.Subtitles)
            .ToSnapshots();
        var conversion = await Fixture.SeedConversion(file, file.BuildTargetFromCustom(keep), true);

        await Fixture.Converter.RunAsync(CancellationToken.None);

        await Fixture.AssertStateAsync(conversion.Id, ConversionState.Completed);

        var probed = await FileAssertions.ProbeAsync(path);
        Assert.AreEqual(2, probed.Snapshot.Tracks.Count);
        Assert.IsTrue(probed.Snapshot.DurationMs < 5000,
            $"output should be the 3s video+audio, got {probed.Snapshot.DurationMs}ms");
        FileAssertions.AssertNoStrayArtifacts(TempDir, Path.GetFileName(path));
    }

    // The mp4 counterpart: ffmpeg cuts with -t at the video's end instead of
    // mkvmerge stopping after the video.
    [TestMethod]
    public async Task Remux_Mp4_TrimToVideoLength_RidesAlongAndCutsOverlongAudio()
    {
        var path = CopyFixture("asymmetric.mp4");
        var profile = await Fixture.SeedProfile(trimToVideoLength: true);
        var file = await Fixture.ScanAndPersist(path, profile);

        Assert.IsTrue(file.Snapshot.DurationMs >= 9000,
            $"asymmetric fixture should report >=9s container duration, got {file.Snapshot.DurationMs}ms");

        // Renaming the audio is the ride-along change that forces the remux.
        var tracks = file.Snapshot.Tracks.ToSnapshots();
        tracks.First(t => t.Type == MediaTrackType.Audio).Name = "Fixed";
        var target = file.BuildTargetFromCustom(tracks);
        target.TrimToVideoLength = true;

        var conversion = await Fixture.SeedConversion(file, target, true);

        await Fixture.Converter.RunAsync(CancellationToken.None);

        await Fixture.AssertStateAsync(conversion.Id, ConversionState.Completed);

        var probed = await FileAssertions.ProbeAsync(path);
        Assert.AreEqual(2, probed.Snapshot.Tracks.Count, "no track may be dropped by the trim");
        Assert.IsTrue(probed.Snapshot.DurationMs < 5000,
            $"the 10s audio should be cut back to the 3s video, got {probed.Snapshot.DurationMs}ms");
        await FileAssertions.AssertContainerFamily(path, ContainerFamily.Mp4);
        FileAssertions.AssertNoStrayArtifacts(TempDir, Path.GetFileName(path));
    }

    // Clearing the container title: MKV takes the in-place mkvpropedit path, MP4
    // the ffmpeg remux path. Both must strip the title and leave nothing to redo.
    [TestMethod]
    [DataRow("test.mkv")]
    [DataRow("test.mp4")]
    public async Task ClearFileTitle_RemovesContainerTitle(string fixture)
    {
        var path = CopyFixture(fixture);
        var profile = await Fixture.SeedProfile(clearFileTitle: true);
        var file = await Fixture.ScanAndPersist(path, profile);

        Assert.AreEqual("Big Buck Bunny", file.Snapshot.Title, "fixture should start with a container title");

        var conversion = await Fixture.SeedConversion(file, file.BuildTargetFromProfile(profile));

        await Fixture.Converter.RunAsync(CancellationToken.None);

        await Fixture.AssertStateAsync(conversion.Id, ConversionState.Completed);

        var probed = await FileAssertions.ProbeAsync(path);
        Assert.IsTrue(string.IsNullOrEmpty(probed.Snapshot.Title),
            $"container title should be gone, got '{probed.Snapshot.Title}'");

        var recheck = ConversionPlanExtensions.Delta(probed.Snapshot, probed.BuildTargetFromProfile(profile));
        Assert.IsNull(recheck.Title, "a cleared file must not ask to be cleared again");
        FileAssertions.AssertNoStrayArtifacts(TempDir, Path.GetFileName(path));
    }

    // Chapter removal: MKV takes the in-place mkvpropedit path, MP4 the ffmpeg
    // remux path. Both must strip chapters, flag the file for the auto-queue,
    // and leave nothing to redo.
    [TestMethod]
    [DataRow("chapters.mkv")]
    [DataRow("chapters.mp4")]
    public async Task RemoveChapters_StripsChapters(string fixture)
    {
        var path = CopyFixture(fixture);
        var profile = await Fixture.SeedProfile(removeChapters: true);
        var file = await Fixture.ScanAndPersist(path, profile);

        Assert.IsTrue(file.Snapshot.HasChapters, "fixture should start with chapters");
        Assert.IsTrue(file.HasRemovableChapters, "scan must flag the file so the webhook queue picks it up");

        var conversion = await Fixture.SeedConversion(file, file.BuildTargetFromProfile(profile));

        await Fixture.Converter.RunAsync(CancellationToken.None);

        await Fixture.AssertStateAsync(conversion.Id, ConversionState.Completed);

        var probed = await FileAssertions.ProbeAsync(path);
        Assert.IsFalse(probed.Snapshot.HasChapters, $"chapters should be gone from {fixture}");

        var recheck = ConversionPlanExtensions.Delta(probed.Snapshot, probed.BuildTargetFromProfile(profile));
        Assert.IsNull(recheck.HasChapters, "a stripped file must not ask to be stripped again");
        FileAssertions.AssertNoStrayArtifacts(TempDir, Path.GetFileName(path));
    }

    // A restore outside muxarr can swap a track's type at the same index; the
    // guard has to reject that before a doomed mux runs.
    [TestMethod]
    public async Task CustomConversion_TrackTypeChanged_FailsWithClearMessage()
    {
        var path = CopyFixture("test.mkv");
        var profile = await Fixture.SeedProfile();
        var file = await Fixture.ScanAndPersist(path, profile);

        var tracks = file.Snapshot.Tracks.ToSnapshots();
        tracks.First(t => t.Type == MediaTrackType.Subtitles).Type = MediaTrackType.Audio;
        var target = file.BuildTargetFromCustom(tracks);

        var conversion = await Fixture.SeedConversion(file, target, true);

        await Fixture.Converter.RunAsync(CancellationToken.None);

        var result = await Fixture.AssertStateAsync(conversion.Id, ConversionState.Failed);
        StringAssert.Contains(result.LogText(), "has changed since",
            $"log should explain the source changed. Log: {result.LogText()}");
        FileAssertions.AssertNoStrayArtifacts(TempDir, Path.GetFileName(path));
    }

    // An upgrade can land between queueing and converting, with other tracks under the same numbers.
    [TestMethod]
    public async Task CustomConversion_FileReplacedAfterQueueing_Fails()
    {
        var path = CopyFixture("test.mkv");
        var profile = await Fixture.SeedProfile();
        var file = await Fixture.ScanAndPersist(path, profile);
        var conversion = await Fixture.SeedConversion(file, file.BuildTargetFromCustom(file.Snapshot.Tracks.ToSnapshots()), true);

        // Same track numbers and types, which is all the track check can see.
        await File.AppendAllBytesAsync(path, new byte[1024]);
        await Fixture.Converter.RunAsync(CancellationToken.None);

        var result = await Fixture.AssertStateAsync(conversion.Id, ConversionState.Failed);
        StringAssert.Contains(result.LogText(), "Source file has changed");
    }

    [TestMethod]
    public async Task CustomConversion_StaleTarget_FailsWithClearMessage()
    {
        // Custom target referencing a track the source no longer has must
        // fail fast with a clear message, not silently produce bad output.
        var path = CopyFixture("test.mkv");
        var profile = await Fixture.SeedProfile();
        var file = await Fixture.ScanAndPersist(path, profile);

        var tracks = file.Snapshot.Tracks.ToSnapshots();
        tracks.Add(new TrackSnapshot
        {
            Type = MediaTrackType.Audio,
            Index = 99,
            LanguageCode = "eng",
            LanguageName = "English",
            Codec = "Aac"
        });
        var target = file.BuildTargetFromCustom(tracks);

        var conversion = await Fixture.SeedConversion(file, target, true);

        await Fixture.Converter.RunAsync(CancellationToken.None);

        var result = await Fixture.AssertStateAsync(conversion.Id, ConversionState.Failed);
        StringAssert.Contains(result.LogText(), "Source file has changed",
            "failure log must explain why the conversion was rejected");
        StringAssert.Contains(result.LogText(), "99",
            "log should name the missing track number");
        FileAssertions.AssertNoStrayArtifacts(TempDir, Path.GetFileName(path));
    }
}
