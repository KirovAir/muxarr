using Microsoft.EntityFrameworkCore;
using Muxarr.Core.Models;
using Muxarr.Core.Extensions;
using Muxarr.Core.Language;
using Muxarr.Core.Utilities;
using Muxarr.Data.Entities;
using Muxarr.Data.Extensions;

namespace Muxarr.Tests.Integration;

// Wide-coverage integration tests. Two complex profile-driven pipelines
// (MKV -> mkvmerge, MP4 -> ffmpeg) and a custom-conversion mkvpropedit
// stress suite that flips every user-facing flag.
[TestClass]
public class ComplexConversionTests : IntegrationTestBase
{
    // --- Profile-driven full pipelines ---

    [TestMethod]
    public async Task Profile_Matroska_FullPipeline_FiltersRenamesReordersFlags()
    {
        var path = CopyFixture("test_complex.mkv");
        var profile = await SeedComplexProfile();
        var file = await Fixture.ScanAndPersist(path, profile);

        // Source: 9 tracks including Commentary and Spanish.
        //   Audio: English 5.1 (default?), Commentary (eng), French Dub
        //   Subs:  English, English Forced, English SDH, French, Spanish
        //
        // Profile filters to English + French, strips Commentary, standardizes
        // track names, and sets spec-compliant defaults.
        var conversion = await Fixture.SeedConversion(
            file, file.BuildTargetFromProfile(profile), false);

        await Fixture.Converter.RunAsync(CancellationToken.None);
        await Fixture.AssertStateAsync(conversion.Id, ConversionState.Completed);

        var probed = await FileAssertions.ProbeAsync(path);
        await FileAssertions.AssertContainerFamily(path, ContainerFamily.Matroska);

        var audio = probed.Snapshot.Tracks.Where(t => t.Type == MediaTrackType.Audio).ToList();
        var subs = probed.Snapshot.Tracks.Where(t => t.Type == MediaTrackType.Subtitles).ToList();

        // Commentary stripped; Spanish sub stripped.
        Assert.AreEqual(2, audio.Count,
            $"Expected English + French audio only, got: {string.Join(", ", audio.Select(t => t.Name))}");
        Assert.IsFalse(audio.Any(t => t.IsCommentary), "commentary audio must be dropped");
        Assert.IsFalse(subs.Any(t => t.LanguageCode == "spa"), "Spanish sub not in allowed list");

        // Standardized names match the template. French audio has IsDub=true
        // on the source (from title "French Dub"); Matroska has no FlagDub
        // so the planner encodes it in the title.
        var english = audio.First(t => t.LanguageCode == "eng");
        var french = audio.First(t => t.LanguageCode == "fre");
        Assert.AreEqual("English AAC 2.0", english.Name);
        Assert.AreEqual("French AAC 2.0 Dub", french.Name, "Matroska dub encoded into title");

        // Subtitle template uses {hi}+{forced} sentinels - only matching flags surface.
        var sdh = subs.First(t => t.IsHearingImpaired);
        var forced = subs.First(t => t.IsForced);
        Assert.AreEqual("English SDH", sdh.Name);
        Assert.AreEqual("English Forced", forced.Name);

        // SpecCompliant default strategy: exactly one English-normal default audio.
        var defaultAudio = audio.Where(t => t.IsDefault).ToList();
        Assert.AreEqual(1, defaultAudio.Count, "Spec-compliant strategy must yield exactly one default audio");
        Assert.AreEqual("eng", defaultAudio[0].LanguageCode);

        FileAssertions.AssertNoStrayArtifacts(TempDir, Path.GetFileName(path));
    }

    [TestMethod]
    public async Task Profile_Mp4_FullPipeline_FiltersRenamesReordersFlags_ViaFFmpeg()
    {
        var path = CopyFixture("test_rich.mp4");
        var profile = await SeedComplexProfile();
        var file = await Fixture.ScanAndPersist(path, profile);

        // Same profile against an MP4 source. Non-Matroska -> ffmpeg remux.
        // IsDub survives as a disposition (MP4 supports +dub natively).
        var conversion = await Fixture.SeedConversion(
            file, file.BuildTargetFromProfile(profile), false);

        await Fixture.Converter.RunAsync(CancellationToken.None);
        await Fixture.AssertStateAsync(conversion.Id, ConversionState.Completed);

        var probed = await FileAssertions.ProbeAsync(path);
        await FileAssertions.AssertContainerFamily(path, ContainerFamily.Mp4);

        var audio = probed.Snapshot.Tracks.Where(t => t.Type == MediaTrackType.Audio).ToList();
        var subs = probed.Snapshot.Tracks.Where(t => t.Type == MediaTrackType.Subtitles).ToList();

        Assert.AreEqual(2, audio.Count, "commentary should be stripped");
        Assert.IsFalse(subs.Any(t => t.LanguageCode == "spa"), "Spanish sub stripped");

        var french = audio.First(t => t.LanguageCode == "fre");
        Assert.IsTrue(french.IsDub, "MP4 keeps +dub as a native disposition, no title encoding");

        FileAssertions.AssertNoStrayArtifacts(TempDir, Path.GetFileName(path));
    }

    // Filter, rename, reflag, clear title, strip chapters and trim in one
    // pass - then prove the rescan agrees there is nothing left to do.
    [TestMethod]
    public async Task Profile_Matroska_KitchenSink_DoesEverythingInOnePass()
    {
        var path = CopyFixture("test_complex.mkv");
        await Stamp(path, "--edit info --set title=\"Kitchen Sink\"");
        var chaptersXml = Path.Combine(TempDir, "chapters.xml");
        await File.WriteAllTextAsync(chaptersXml,
            "<?xml version=\"1.0\"?><Chapters><EditionEntry><ChapterAtom>" +
            "<ChapterTimeStart>00:00:00.000</ChapterTimeStart>" +
            "<ChapterDisplay><ChapterString>One</ChapterString></ChapterDisplay>" +
            "</ChapterAtom></EditionEntry></Chapters>");
        await Stamp(path, $"--chapters \"{chaptersXml}\"");

        var profile = await SeedComplexProfile(clearFileTitle: true, removeChapters: true, trimToVideoLength: true);
        var file = await Fixture.ScanAndPersist(path, profile);

        Assert.AreEqual("Kitchen Sink", file.Snapshot.Title);
        Assert.IsTrue(file.Snapshot.HasChapters, "the stamped chapters should scan");
        Assert.IsTrue(file.HasRedundantTracks && file.HasNonStandardMetadata && file.HasRemovableChapters,
            "every work flag should fire on this file");

        var conversion = await Fixture.SeedConversion(file, file.BuildTargetFromProfile(profile), false);

        await Fixture.Converter.RunAsync(CancellationToken.None);

        await Fixture.AssertStateAsync(conversion.Id, ConversionState.Completed);

        var probed = await FileAssertions.ProbeAsync(path);
        Assert.IsTrue(string.IsNullOrEmpty(probed.Snapshot.Title), "container title must be cleared");
        Assert.IsFalse(probed.Snapshot.HasChapters, "chapters must be stripped");
        Assert.IsTrue(probed.Snapshot.DurationMs < 2500,
            $"the 5s audio should be trimmed to the 1s video, got {probed.Snapshot.DurationMs}ms");

        var audio = probed.Snapshot.Tracks.Where(t => t.Type == MediaTrackType.Audio).ToList();
        Assert.AreEqual(2, audio.Count, "commentary stripped, English + French kept");
        Assert.IsFalse(probed.Snapshot.Tracks.Any(t => t.LanguageCode == "spa"), "Spanish sub stripped");

        // The converter's own rescan must agree everything is done, or the
        // file would sit on the dashboard asking for the same work forever.
        var after = await Fixture.WithDbContext(async ctx =>
            await ctx.MediaFiles.WithTracks().FirstAsync(x => x.Path == path));
        Assert.IsFalse(after.HasRedundantTracks, "no redundant tracks may survive");
        Assert.IsFalse(after.HasNonStandardMetadata, "no metadata work may survive");
        Assert.IsFalse(after.HasRemovableChapters, "no chapter work may survive");
    }

    private static async Task Stamp(string path, string args)
    {
        var result = await ProcessExecutor.ExecuteProcessAsync(
            "mkvpropedit", $"\"{path}\" {args}", TimeSpan.FromSeconds(30));
        Assert.IsTrue(result.Success, $"mkvpropedit {args}: {result.Error}");
    }

    // A "VFQ"-named fre track scans as French (Canada); standardizing then
    // erases the marker, so the same pass must persist the fr-CA tag and the
    // converter's rescan must agree there is nothing left - not flap back to
    // plain French and queue a second rename.
    [TestMethod]
    public async Task Profile_Matroska_VariantNamedTrack_StandardizesAndConverges()
    {
        var path = CopyFixture("test_complex.mkv");
        var prep = await FileAssertions.ProbeAsync(path);
        var french = prep.Snapshot.Tracks.First(t => t.Type == MediaTrackType.Audio && t.LanguageCode == "fre");
        await Stamp(path, $"--edit track:{french.Index + 1} --set name=VFQ");

        var profile = await SeedComplexProfile();
        var file = await Fixture.ScanAndPersist(path, profile);

        var scanned = file.Snapshot.Tracks.First(t => t.Index == french.Index);
        Assert.AreEqual("French (Canada)", scanned.LanguageName, "scan should refine the VFQ marker");
        Assert.AreEqual("fre", scanned.LanguageCode, "refinement must not claim the file says fr-CA");

        var conversion = await Fixture.SeedConversion(file, file.BuildTargetFromProfile(profile), false);

        await Fixture.Converter.RunAsync(CancellationToken.None);
        await Fixture.AssertStateAsync(conversion.Id, ConversionState.Completed);

        var probed = await FileAssertions.ProbeAsync(path);
        var probeFrench = probed.Snapshot.Tracks.First(t => t.Type == MediaTrackType.Audio && t.LanguageCode != "eng");
        Assert.AreEqual("fr-CA", probeFrench.LanguageCode, "the rewrite that erased the marker must persist the tag");
        Assert.AreEqual("French (Canada)", probeFrench.LanguageName);
        StringAssert.StartsWith(probeFrench.Name ?? "", "French (Canada)",
            "standardized name must carry the variant");

        var after = await Fixture.WithDbContext(async ctx =>
            await ctx.MediaFiles.WithTracks().FirstAsync(x => x.Path == path));
        Assert.IsFalse(after.HasRedundantTracks, "the base 'French' entry must keep its variant");
        Assert.IsFalse(after.HasNonStandardMetadata, "no flap: the rescan must not want to rename it back");
    }

    // Picking a regional variant in the custom conversion modal on a file the
    // profile already standardized: the tag lands, and because the edit takes the
    // track name with it the profile has no rename left to queue behind it.
    [TestMethod]
    public async Task Custom_Matroska_VariantPick_RenamesAndConverges()
    {
        var path = CopyFixture("test_complex.mkv");
        var profile = await SeedComplexProfile();
        var file = await Fixture.ScanAndPersist(path, profile);

        // Bring the file up to the profile's standard first, so the custom edit
        // starts from a standardized name like a real library file would.
        var standardize = await Fixture.SeedConversion(file, file.BuildTargetFromProfile(profile), false);
        await Fixture.Converter.RunAsync(CancellationToken.None);
        await Fixture.AssertStateAsync(standardize.Id, ConversionState.Completed);

        file = await Fixture.WithDbContext(async ctx =>
            await ctx.MediaFiles.WithTracks().FirstAsync(x => x.Path == path));
        Assert.IsFalse(file.HasNonStandardMetadata, "the file must start standard");

        var tracks = file.Snapshot.Tracks.ToSnapshots();
        var french = tracks.First(t => t.Type == MediaTrackType.Audio && t.LanguageCode == "fre");
        Assert.AreEqual("French AAC 2.0 Dub", french.Name);

        french.ApplyTrackEdit(file, profile, tracks, t =>
        {
            t.LanguageName = "French (Canada)";
            t.LanguageCode = "fr-CA";
        });
        Assert.AreEqual("French (Canada) AAC 2.0 Dub", french.Name, "the name follows the pick");

        var conversion = await Fixture.SeedConversion(file, file.BuildTargetFromCustom(tracks), true);
        await Fixture.Converter.RunAsync(CancellationToken.None);
        await Fixture.AssertStateAsync(conversion.Id, ConversionState.Completed);

        var probed = await FileAssertions.ProbeAsync(path);
        var probeFrench = probed.Snapshot.Tracks.First(t => t.Index == french.Index);
        Assert.AreEqual("fr-CA", probeFrench.LanguageCode);
        Assert.AreEqual("French (Canada) AAC 2.0 Dub", probeFrench.Name);

        var after = await Fixture.WithDbContext(async ctx =>
            await ctx.MediaFiles.WithTracks().FirstAsync(x => x.Path == path));
        Assert.IsFalse(after.HasNonStandardMetadata, "the profile must have nothing left to queue");
        Assert.IsFalse(after.HasRedundantTracks);
    }

    // MP4 has nowhere to put a BCP 47 tag, so the name is the only carrier the
    // pick has. Through ffmpeg and back: the tag downgrades, the name holds the
    // variant, and the rescan reads the same variant off it.
    [TestMethod]
    public async Task Custom_Mp4_VariantPick_SurvivesInTheTrackName()
    {
        var path = CopyFixture("test_rich.mp4");
        var profile = await Fixture.SeedProfile();
        var file = await Fixture.ScanAndPersist(path, profile);

        var tracks = file.Snapshot.Tracks.ToSnapshots();
        var french = tracks.First(t => t.Type == MediaTrackType.Audio && t.LanguageCode == "fre");

        french.ApplyTrackEdit(file, profile, tracks, t =>
        {
            t.LanguageName = "French (Canada)";
            t.LanguageCode = "fr-CA";
        });
        StringAssert.StartsWith(french.Name ?? "", "French (Canada)", "the name is the only carrier here");

        var conversion = await Fixture.SeedConversion(file, file.BuildTargetFromCustom(tracks), true);
        await Fixture.Converter.RunAsync(CancellationToken.None);
        await Fixture.AssertStateAsync(conversion.Id, ConversionState.Completed);

        var probed = await FileAssertions.ProbeAsync(path);
        var probeFrench = probed.Snapshot.Tracks.First(t => t.Index == french.Index);
        Assert.AreEqual("fre", probeFrench.LanguageCode, "MP4 can only hold the base code");
        Assert.AreEqual("French (Canada)", probeFrench.LanguageName, "and the name has to give it back");

        var after = await Fixture.WithDbContext(async ctx =>
            await ctx.MediaFiles.WithTracks().FirstAsync(x => x.Path == path));
        Assert.IsFalse(after.HasNonStandardMetadata, "nothing may be left to queue");
    }

    // ffmpeg reads an MP4 track name as "name" and writes "title", so a plain copy drops it.
    [TestMethod]
    public async Task Custom_Mp4_UntouchedTrackNames_SurviveTheRemux()
    {
        var path = CopyFixture("test_rich.mp4");
        var profile = await Fixture.SeedProfile();
        var file = await Fixture.ScanAndPersist(path, profile);

        var tracks = file.Snapshot.Tracks.ToSnapshots();
        tracks.Remove(tracks.Last(t => t.Type == MediaTrackType.Subtitles));
        var names = tracks.ToDictionary(t => t.Index, t => t.Name);
        Assert.IsTrue(names.Values.Count(n => !string.IsNullOrEmpty(n)) > 1, "fixture: named tracks");

        var conversion = await Fixture.SeedConversion(file, file.BuildTargetFromCustom(tracks), true);
        await Fixture.Converter.RunAsync(CancellationToken.None);
        await Fixture.AssertStateAsync(conversion.Id, ConversionState.Completed);

        var probed = await FileAssertions.ProbeAsync(path);
        foreach (var track in probed.Snapshot.Tracks)
        {
            Assert.AreEqual(names[track.Index], track.Name, $"track {track.Index}");
        }
    }

    // --- Custom conversion + mkvpropedit stress suite ---

    [TestMethod]
    public async Task Custom_Matroska_MkvPropEdit_FlipsEveryFlagInPlace()
    {
        var path = CopyFixture("test_complex.mkv");
        var profile = await Fixture.SeedProfile();
        var file = await Fixture.ScanAndPersist(path, profile);

        var hashBefore = FileAssertions.Sha256(path);

        // Pick one track per flag we care about. Keep all 9 tracks so the
        // planner sees pure metadata deltas (-> MetadataEdit strategy ->
        // mkvpropedit in place). Flipping each flag to the opposite of
        // what the source carries so every assertion can distinguish.
        var english51 =
            file.Snapshot.Tracks.First(t => t.Type == MediaTrackType.Audio && t.LanguageCode == "eng" && !t.IsCommentary);
        var commentary = file.Snapshot.Tracks.First(t => t.IsCommentary);
        var frenchDub = file.Snapshot.Tracks.First(t => t.Type == MediaTrackType.Audio && t.LanguageCode == "fre");
        var englishSub = file.Snapshot.Tracks.First(t =>
            t.Type == MediaTrackType.Subtitles && t.LanguageCode == "eng" && !t.IsHearingImpaired && !t.IsForced);
        var forcedSub = file.Snapshot.Tracks.First(t => t.IsForced);
        var sdhSub = file.Snapshot.Tracks.First(t => t.IsHearingImpaired);

        var snapshots = file.Snapshot.Tracks.ToSnapshots();
        SnapshotFor(english51).IsForced = true; // flag on a track whose title doesn't encode forced
        SnapshotFor(english51).IsOriginal = true;
        SnapshotFor(english51).IsVisualImpaired = true;

        // Clearing a title-encoded flag also needs the title rewritten, or
        // the scanner's title-fallback heuristic will flip it back on read.
        SnapshotFor(commentary).IsCommentary = false;
        SnapshotFor(commentary).IsDefault = true;
        SnapshotFor(commentary).Name = "English Secondary";

        SnapshotFor(frenchDub).IsDub = false;
        // BuildTargetFromCustom marks NameLocked=true, so the planner won't
        // strip "Dub" for us. The user (UI) is expected to clear the title;
        // mirror that here.
        SnapshotFor(frenchDub).Name = "French";

        SnapshotFor(englishSub).IsHearingImpaired = true;

        SnapshotFor(forcedSub).IsForced = false;
        SnapshotFor(forcedSub).Name = "English";

        SnapshotFor(sdhSub).IsHearingImpaired = false;
        SnapshotFor(sdhSub).Name = "English";

        TrackSnapshot SnapshotFor(TrackSnapshot t)
        {
            return snapshots.First(s => s.Index == t.Index);
        }

        var target = file.BuildTargetFromCustom(snapshots);
        var conversion = await Fixture.SeedConversion(file, target, true);

        await Fixture.Converter.RunAsync(CancellationToken.None);
        await Fixture.AssertStateAsync(conversion.Id, ConversionState.Completed);

        // In-place edit: file must have changed but size is close (metadata
        // delta only, no container rewrite).
        FileAssertions.AssertSha256NotEquals(path, hashBefore, "mkvpropedit must have modified the file in place");
        await FileAssertions.AssertContainerFamily(path, ContainerFamily.Matroska);

        var probed = await FileAssertions.ProbeAsync(path);
        Assert.AreEqual(9, probed.Snapshot.Tracks.Count, "metadata edit must not add or drop tracks");

        // Flag-by-flag read-back. All through ffprobe so it matches what
        // the scanner would see on the next pass.
        var probeEnglish = probed.Snapshot.Tracks.First(t => t.Index == english51.Index);
        Assert.IsTrue(probeEnglish.IsForced, "IsForced flip should have landed");
        Assert.IsTrue(probeEnglish.IsOriginal, "IsOriginal flip should have landed");
        Assert.IsTrue(probeEnglish.IsVisualImpaired, "IsVisualImpaired flip should have landed");

        var probeCommentary = probed.Snapshot.Tracks.First(t => t.Index == commentary.Index);
        Assert.IsFalse(probeCommentary.IsCommentary, "Commentary flag must clear when user sets false");
        Assert.IsTrue(probeCommentary.IsDefault, "Default flag must be set even on an ex-commentary track");

        var probeFrench = probed.Snapshot.Tracks.First(t => t.Index == frenchDub.Index);
        Assert.IsFalse(probeFrench.IsDub, "IsDub=false -> title must no longer encode dub");
        Assert.IsFalse(TrackNameFlagsContainsDub(probeFrench.Name),
            $"French audio title should no longer contain 'Dub', got '{probeFrench.Name}'");

        var probeEnglishSub = probed.Snapshot.Tracks.First(t => t.Index == englishSub.Index);
        Assert.IsTrue(probeEnglishSub.IsHearingImpaired, "HI flag must flip to true on the normal sub");

        var probeForced = probed.Snapshot.Tracks.First(t => t.Index == forcedSub.Index);
        Assert.IsFalse(probeForced.IsForced, "Forced flag must clear on the ex-forced sub");

        var probeSdh = probed.Snapshot.Tracks.First(t => t.Index == sdhSub.Index);
        Assert.IsFalse(probeSdh.IsHearingImpaired, "HI flag must clear on the ex-SDH sub");

        FileAssertions.AssertNoStrayArtifacts(TempDir, Path.GetFileName(path));
    }

    [TestMethod]
    public async Task Custom_Matroska_DubFlag_EncodedInTitle_WhenNameUnlocked()
    {
        // User toggles IsDub=true on the English audio. Because the UI's
        // ToggleDub syncs the title eagerly, the custom-conversion input
        // already reflects the new title. This verifies the end-to-end
        // path writes that title.
        var path = CopyFixture("test_complex.mkv");
        var profile = await Fixture.SeedProfile();
        var file = await Fixture.ScanAndPersist(path, profile);

        var english =
            file.Snapshot.Tracks.First(t => t.Type == MediaTrackType.Audio && t.LanguageCode == "eng" && !t.IsCommentary);
        Assert.IsFalse(english.IsDub, "fixture precondition: English audio should not already be dub");

        var snapshots = file.Snapshot.Tracks.ToSnapshots();
        var englishSnap = snapshots.First(s => s.Index == english.Index);
        englishSnap.IsDub = true;
        englishSnap.Name = Core.MkvToolNix.TrackNameFlags.EncodeDubInName(englishSnap.Name, true);

        var target = file.BuildTargetFromCustom(snapshots);
        var conversion = await Fixture.SeedConversion(file, target, true);

        await Fixture.Converter.RunAsync(CancellationToken.None);
        await Fixture.AssertStateAsync(conversion.Id, ConversionState.Completed);

        var probed = await FileAssertions.ProbeAsync(path);
        var probeEnglish = probed.Snapshot.Tracks.First(t => t.Index == english.Index);
        Assert.IsTrue(probeEnglish.IsDub, "title-level dub encoding must round-trip via the scanner");
        StringAssert.Contains(probeEnglish.Name ?? "", "Dub");
    }

    [TestMethod]
    public async Task Custom_Mp4_AllDispositionFlags_LandNatively()
    {
        // MP4 has native dispositions for every flag we care about, so a
        // custom conversion goes through ffmpeg remux and the flags should
        // round-trip without any title encoding.
        var path = CopyFixture("test_rich.mp4");
        var profile = await Fixture.SeedProfile();
        var file = await Fixture.ScanAndPersist(path, profile);

        var english =
            file.Snapshot.Tracks.First(t => t.Type == MediaTrackType.Audio && t.LanguageCode == "eng" && !t.IsCommentary);
        var anySub = file.Snapshot.Tracks.First(t => t.Type == MediaTrackType.Subtitles && !t.IsHearingImpaired && !t.IsForced);

        var snapshots = file.Snapshot.Tracks.ToSnapshots();
        var engSnap = snapshots.First(s => s.Index == english.Index);
        engSnap.IsDub = true;
        engSnap.IsVisualImpaired = true;

        var subSnap = snapshots.First(s => s.Index == anySub.Index);
        subSnap.IsForced = true;
        subSnap.IsHearingImpaired = true;

        var target = file.BuildTargetFromCustom(snapshots);
        var conversion = await Fixture.SeedConversion(file, target, true);

        await Fixture.Converter.RunAsync(CancellationToken.None);
        await Fixture.AssertStateAsync(conversion.Id, ConversionState.Completed);

        var probed = await FileAssertions.ProbeAsync(path);
        await FileAssertions.AssertContainerFamily(path, ContainerFamily.Mp4);

        // MP4 mov muxer preserves dub / visual_impaired / hearing_impaired /
        // forced / comment but drops +original on stream-copy (checked with
        // ffmpeg 6/7/8; the atom isn't in the QT spec), which is why
        // TargetResolver strips IsOriginal for non-Matroska.
        var probeEng = probed.Snapshot.Tracks.First(t => t.Index == english.Index);
        Assert.IsTrue(probeEng.IsDub, "MP4 must carry IsDub natively");
        Assert.IsTrue(probeEng.IsVisualImpaired, "MP4 must carry IsVisualImpaired natively");

        var probeSub = probed.Snapshot.Tracks.First(t => t.Index == anySub.Index);
        Assert.IsTrue(probeSub.IsForced);
        Assert.IsTrue(probeSub.IsHearingImpaired);

        FileAssertions.AssertNoStrayArtifacts(TempDir, Path.GetFileName(path));
    }

    [TestMethod]
    public async Task Custom_Matroska_ToggleDubOff_WithSyncedTitle_Succeeds()
    {
        // Reproduces the exact UI flow: one click on the Dub button, which
        // ToggleDub() wires to (IsDub=false, TrackName stripped). Nothing
        // else. The planner should produce a Name delta and mkvpropedit
        // must receive a real --edit --set.
        var path = CopyFixture("test_complex.mkv");
        var profile = await Fixture.SeedProfile();
        var file = await Fixture.ScanAndPersist(path, profile);

        var frenchDub = file.Snapshot.Tracks.First(t => t.Type == MediaTrackType.Audio && t.LanguageCode == "fre");
        Assert.IsTrue(frenchDub.IsDub, "fixture precondition: French audio title should already encode Dub");

        var snapshots = file.Snapshot.Tracks.ToSnapshots();
        var french = snapshots.First(s => s.Index == frenchDub.Index);
        french.IsDub = false;
        french.Name = Core.MkvToolNix.TrackNameFlags.EncodeDubInName(french.Name, false) ?? "";

        var target = file.BuildTargetFromCustom(snapshots);
        var conversion = await Fixture.SeedConversion(file, target, true);

        await Fixture.Converter.RunAsync(CancellationToken.None);

        var result = await Fixture.AssertStateAsync(conversion.Id, ConversionState.Completed);
        StringAssert.Contains(result.LogText(), "mkvpropedit", "should use metadata-edit path");
        Assert.IsFalse(result.LogText().Contains("Nothing to do"),
            $"mkvpropedit must not fail with 'Nothing to do'. Log: {result.LogText()}");

        var probed = await FileAssertions.ProbeAsync(path);
        var probeFrench = probed.Snapshot.Tracks.First(t => t.Index == frenchDub.Index);
        Assert.IsFalse(probeFrench.IsDub, "French audio should no longer be flagged as dub");
        Assert.IsFalse(Core.MkvToolNix.TrackNameFlags.ContainsDub(probeFrench.Name),
            $"French audio title should no longer contain dub; got '{probeFrench.Name}'");
    }

    [TestMethod]
    public async Task Custom_Matroska_ToggleDubOff_TitleStripsToEmpty_EmitsExplicitClear()
    {
        // Edge case: track title was literally "Dub" (or similar), stripping
        // leaves an empty string. UI's ToggleDub normalizes that to "" so
        // the custom-conversion path treats it as "explicitly clear the
        // title", not "no opinion" (which would inherit source verbatim).
        var path = CopyFixture("test_complex.mkv");
        var profile = await Fixture.SeedProfile();
        var file = await Fixture.ScanAndPersist(path, profile);

        // Seed a track with title "Dub" in-place via mkvpropedit so we
        // exercise the strip-to-empty path without creating a whole new fixture.
        var frenchDub = file.Snapshot.Tracks.First(t => t.Type == MediaTrackType.Audio && t.LanguageCode == "fre");
        await Core.Utilities.ProcessExecutor.ExecuteProcessAsync(
            "mkvpropedit",
            $"\"{path}\" --edit track:{frenchDub.Index + 1} --set name=\"Dub\"",
            TimeSpan.FromSeconds(10));
        file = await Fixture.ScanAndPersist(path, profile);

        frenchDub = file.Snapshot.Tracks.First(t => t.Index == frenchDub.Index);
        Assert.AreEqual("Dub", frenchDub.Name);
        Assert.IsTrue(frenchDub.IsDub);

        var snapshots = file.Snapshot.Tracks.ToSnapshots();
        var french = snapshots.First(s => s.Index == frenchDub.Index);
        french.IsDub = false;
        french.Name = Core.MkvToolNix.TrackNameFlags.EncodeDubInName(french.Name, false) ?? "";
        Assert.AreEqual("", french.Name, "precondition: UI should normalize strip-to-empty as ''");

        var target = file.BuildTargetFromCustom(snapshots);
        var conversion = await Fixture.SeedConversion(file, target, true);

        await Fixture.Converter.RunAsync(CancellationToken.None);
        var result = await Fixture.AssertStateAsync(conversion.Id, ConversionState.Completed);
        Assert.IsFalse(result.LogText().Contains("Nothing to do"),
            $"mkvpropedit must not fail with 'Nothing to do'. Log: {result.LogText()}");

        var probed = await FileAssertions.ProbeAsync(path);
        var probeFrench = probed.Snapshot.Tracks.First(t => t.Index == frenchDub.Index);
        Assert.IsTrue(string.IsNullOrEmpty(probeFrench.Name),
            $"Title should be cleared; got '{probeFrench.Name}'");
    }

    [TestMethod]
    public async Task Custom_Matroska_Subtitle_DubToggle_HandledByPlanner()
    {
        // Guard for the audio-only check that used to live in the planner:
        // subtitles can have IsDub set (title-based detection picks up "Dub"
        // in a subtitle title) and Matroska can't express it as a flag, so
        // the planner has to strip IsDub for every track type, not just audio.
        // Without this, the delta carries IsDub for a subtitle, HasChanges
        // returns true, but mkvpropedit has no flag-dub to emit - the command
        // ended up empty and mkvpropedit died with "Nothing to do".
        var path = CopyFixture("test_complex.mkv");
        var profile = await Fixture.SeedProfile();
        var file = await Fixture.ScanAndPersist(path, profile);

        var englishSub = file.Snapshot.Tracks.First(t =>
            t.Type == MediaTrackType.Subtitles && t.LanguageCode == "eng" && !t.IsHearingImpaired && !t.IsForced);

        var snapshots = file.Snapshot.Tracks.ToSnapshots();
        var sub = snapshots.First(s => s.Index == englishSub.Index);
        sub.IsDub = true;
        sub.Name = Core.MkvToolNix.TrackNameFlags.EncodeDubInName(sub.Name, true) ?? "";

        var target = file.BuildTargetFromCustom(snapshots);
        var conversion = await Fixture.SeedConversion(file, target, true);

        await Fixture.Converter.RunAsync(CancellationToken.None);
        var result = await Fixture.AssertStateAsync(conversion.Id, ConversionState.Completed);
        Assert.IsFalse(result.LogText().Contains("Nothing to do"),
            $"mkvpropedit must not fail with 'Nothing to do'. Log: {result.LogText()}");

        var probed = await FileAssertions.ProbeAsync(path);
        var probeSub = probed.Snapshot.Tracks.First(t => t.Index == englishSub.Index);
        Assert.IsTrue(probeSub.IsDub, "subtitle should now be flagged as dub (via title encoding)");
    }

    [TestMethod]
    public async Task Scanner_Matroska_FlagOriginalFalse_DoesNotInferDub()
    {
        // ffmpeg's matroska demuxer reports disposition.dub=1 whenever
        // FlagOriginal=0, even though MKV has no real FlagDub. Trusting
        // that signal in the scanner flagged every not-original track as a
        // dub and leaked a Dubbed icon into the UI. The scanner now treats
        // disposition.dub as authoritative only for non-Matroska containers.
        var path = CopyFixture("test_complex.mkv");

        // Simulate the bug condition: set FlagOriginal=false on a subtitle
        // track that has no "Dub" in its title.
        var prep = await FileAssertions.ProbeAsync(path);
        var sub = prep.Snapshot.Tracks.First(t => t.Type == MediaTrackType.Subtitles
                                                  && !Core.MkvToolNix.TrackNameFlags.ContainsDub(t.Name));

        await Core.Utilities.ProcessExecutor.ExecuteProcessAsync(
            "mkvpropedit",
            $"\"{path}\" --edit track:{sub.Index + 1} --set flag-original=0",
            TimeSpan.FromSeconds(10));

        var scanned = await FileAssertions.ProbeAsync(path);
        var scannedSub = scanned.Snapshot.Tracks.First(t => t.Index == sub.Index);
        Assert.IsFalse(scannedSub.IsDub,
            $"Matroska scanner must not infer IsDub from FlagOriginal=0; got title '{scannedSub.Name}'");
    }

    [TestMethod]
    public async Task Custom_Matroska_UndLanguage_StaysUnd_NoProfileInfluence()
    {
        // The video track in test_complex.mkv has lang "und". Profile has
        // AssumeUndeterminedIsOriginal=true, which would normally rewrite
        // "und" -> original language. Custom conversion must ignore that
        // rule - user input is authoritative.
        var path = CopyFixture("test_complex.mkv");
        var profile = await SeedComplexProfile();
        var file = await Fixture.ScanAndPersist(path, profile);

        var video = file.Snapshot.Tracks.First(t => t.Type == MediaTrackType.Video);
        Assert.AreEqual("und", video.LanguageCode, "fixture precondition");

        var target = file.BuildTargetFromCustom(file.Snapshot.Tracks.ToSnapshots());
        var conversion = await Fixture.SeedConversion(file, target, true);

        await Fixture.Converter.RunAsync(CancellationToken.None);
        await Fixture.AssertStateAsync(conversion.Id, ConversionState.Completed);

        var probed = await FileAssertions.ProbeAsync(path);
        var probeVideo = probed.Snapshot.Tracks.First(t => t.Type == MediaTrackType.Video);
        Assert.AreEqual("und", probeVideo.LanguageCode,
            "custom conversion must not apply profile's AssumeUndeterminedIsOriginal");
    }

    // --- Helpers ---

    private async Task<Profile> SeedComplexProfile(bool clearFileTitle = false, bool removeChapters = false,
        bool trimToVideoLength = false)
    {
        return await Fixture.WithDbContext(async ctx =>
        {
            var profile = new Profile
            {
                Name = "complex-profile",
                Directories = new List<string> { TempDir },
                ClearFileTitle = clearFileTitle,
                RemoveChapters = removeChapters,
                TrimToVideoLength = trimToVideoLength,
                AudioSettings = new TrackSettings
                {
                    Enabled = true,
                    AllowedLanguages =
                    [
                        IsoLanguage.Find("English"),
                        IsoLanguage.Find("French")
                    ],
                    RemoveCommentary = true,
                    RemoveImpaired = false,
                    AssumeUndeterminedIsOriginal = true,
                    DefaultStrategy = DefaultTrackStrategy.SpecCompliant,
                    ReorderStrategy = TrackReorderStrategy.MatchLanguagePriority,
                    StandardizeTrackNames = true,
                    TrackNameTemplate = "{language} {codec} {channels}"
                },
                SubtitleSettings = new TrackSettings
                {
                    Enabled = true,
                    AllowedLanguages =
                    [
                        IsoLanguage.Find("English"),
                        IsoLanguage.Find("French")
                    ],
                    RemoveCommentary = true,
                    StandardizeTrackNames = true,
                    TrackNameTemplate = "{language}",
                    TrackNameOverrides = new Dictionary<TrackFlag, string>
                    {
                        [TrackFlag.HearingImpaired] = "{language} SDH",
                        [TrackFlag.Forced] = "{language} Forced"
                    }
                }
            };
            ctx.Profiles.Add(profile);
            await ctx.SaveChangesAsync();
            return profile;
        });
    }

    private static bool TrackNameFlagsContainsDub(string? name)
    {
        return Core.MkvToolNix.TrackNameFlags.ContainsDub(name);
    }
}
