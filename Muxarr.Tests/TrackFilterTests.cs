using Muxarr.Core.Models;
using Muxarr.Core.Extensions;
using Muxarr.Core.Language;
using Muxarr.Data.Entities;
using Muxarr.Data.Extensions;
using static Muxarr.Tests.TestData;

namespace Muxarr.Tests;

[TestClass]
public class TrackFilterTests
{
    private static readonly TrackSettings EnglishDutchAudio = new()
    {
        Enabled = true,
        AllowedLanguages = [IsoLanguage.Find("English"), IsoLanguage.Find("Dutch"), IsoLanguage.OriginalLanguage],
        RemoveCommentary = true,
        RemoveImpaired = true
    };

    private static readonly TrackSettings EnglishDutchSubtitles = new()
    {
        Enabled = true,
        AllowedLanguages = [IsoLanguage.Find("Dutch"), IsoLanguage.Find("English"), IsoLanguage.OriginalLanguage],
        RemoveCommentary = true,
        RemoveImpaired = true
    };

    // --- Subtitle fallback: unwanted languages should be dropped entirely ---

    [TestMethod]
    public void Subtitles_UnwantedLanguage_DroppedEntirely()
    {
        // "The Deepest Breath" scenario: French subs on an English movie, allowed = English/Dutch
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "French", forced: true),
            Sub(2, "French")
        };

        var result = tracks.GetAllowedTracks(EnglishDutchSubtitles, "English");

        Assert.AreEqual(0, result.Count, "Unwanted subtitle language should be dropped, not kept via fallback");
    }

    [TestMethod]
    public void Subtitles_MixedLanguages_KeepsOnlyAllowed()
    {
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "French"),
            Sub(2, "English"),
            Sub(3, "German")
        };

        var result = tracks.GetAllowedTracks(EnglishDutchSubtitles, "English");

        Assert.AreEqual(1, result.Count);
        Assert.AreEqual("English", result[0].LanguageName);
    }

    [TestMethod]
    public void Subtitles_OriginalLanguageKept_WhenKeepOriginalEnabled()
    {
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "Japanese"),
            Sub(2, "English")
        };

        var result = tracks.GetAllowedTracks(EnglishDutchSubtitles, "Japanese");

        Assert.AreEqual(2, result.Count, "Both Japanese (original) and English (allowed) should be kept");
    }

    [TestMethod]
    public void Subtitles_AllUnwanted_ResultsInEmpty()
    {
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "Spanish"),
            Sub(2, "Portuguese"),
            Sub(3, "Italian")
        };

        var result = tracks.GetAllowedTracks(EnglishDutchSubtitles, "English");

        Assert.AreEqual(0, result.Count, "All unwanted subtitle languages should be removed");
    }

    // --- Audio fallback: should always keep at least one ---

    [TestMethod]
    public void Audio_UnwantedLanguage_FallbackKeepsOne()
    {
        var tracks = new List<TrackSnapshot>
        {
            Audio(1, "French"),
            Audio(2, "German")
        };

        var result = tracks.GetAllowedTracks(EnglishDutchAudio, "English");

        Assert.AreEqual(1, result.Count, "Audio fallback should keep at least one track");
    }

    [TestMethod]
    public void Audio_SingleUnwantedTrack_FallbackKeepsIt()
    {
        var tracks = new List<TrackSnapshot>
        {
            Audio(1, "French")
        };

        var result = tracks.GetAllowedTracks(EnglishDutchAudio, "English");

        Assert.AreEqual(1, result.Count, "Audio fallback should keep the only track");
    }

    // --- Null original language: should not assume English ---

    [TestMethod]
    public void Audio_NullOriginalLanguage_OriginalEntryKeepsTheUntaggedTrack()
    {
        var tracks = new List<TrackSnapshot>
        {
            Audio(1, IsoLanguage.UnknownName, languageCode: "und"),
            Audio(2, "Dutch")
        };
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages = [IsoLanguage.Find("Dutch"), IsoLanguage.OriginalLanguage]
        };

        var result = tracks.GetAllowedTracks(settings, null);

        // The untagged track may be the original, so the Original Language entry keeps it.
        Assert.AreEqual(2, result.Count);
    }

    [TestMethod]
    public void Subtitles_NullOriginalLanguage_OriginalEntryKeepsUnknownSubs()
    {
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, IsoLanguage.UnknownName, languageCode: "und"),
            Sub(2, "English")
        };
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages = [IsoLanguage.Find("English"), IsoLanguage.OriginalLanguage]
        };

        var result = tracks.GetAllowedTracks(settings, null);

        Assert.AreEqual(2, result.Count);
    }

    [TestMethod]
    public void Audio_NullOriginalLanguage_FallbackKeepsWhenAllUnknown()
    {
        var tracks = new List<TrackSnapshot>
        {
            Audio(1, IsoLanguage.UnknownName, languageCode: "und")
        };
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages = [IsoLanguage.Find("English")]
        };

        var result = tracks.GetAllowedTracks(settings, null);

        // Audio fallback should still keep at least one
        Assert.AreEqual(1, result.Count);
    }

    // --- Full file-level test: reproducing the real bug ---

    [TestMethod]
    public void GetAllowedTracks_TheDeepestBreath_NoBogusSubtitleKept()
    {
        // Exact reproduction of conversion #31
        var file = new MediaFile
        {
            OriginalLanguage = "English",
            Profile = new Profile
            {
                AudioSettings = EnglishDutchAudio,
                SubtitleSettings = EnglishDutchSubtitles
            },
            Snapshot = new MediaSnapshot
            {
                Tracks =
                [
                    new TrackSnapshot
                    {
                        Type = MediaTrackType.Video, LanguageCode = "und", LanguageName = "Undetermined",
                        Codec = nameof(VideoCodec.Avc), Index = 0
                    },
                    new TrackSnapshot
                    {
                        Type = MediaTrackType.Audio, LanguageCode = "fre", LanguageName = "French",
                        Codec = nameof(AudioCodec.Eac3), AudioChannels = 6, Index = 1
                    },
                    new TrackSnapshot
                    {
                        Type = MediaTrackType.Audio, LanguageCode = "eng", LanguageName = "English",
                        Codec = nameof(AudioCodec.Eac3), AudioChannels = 6, Index = 2
                    },
                    new TrackSnapshot
                    {
                        Type = MediaTrackType.Subtitles, LanguageCode = "fre", LanguageName = "French", IsForced = true,
                        Codec = nameof(SubtitleCodec.Srt), Index = 3, Name = "French Forced"
                    },
                    new TrackSnapshot
                    {
                        Type = MediaTrackType.Subtitles, LanguageCode = "fre", LanguageName = "French",
                        Codec = nameof(SubtitleCodec.Srt), Index = 4, Name = "French"
                    }
                ]
            }
        };

        var result = file.BuildTargetFromProfile(file.Profile).Tracks;

        // Should keep: video + English audio. No French anything.
        Assert.AreEqual(2, result.Count,
            $"Expected video + English audio only, got: {string.Join(", ", result.Select(t => $"{t.Type}:{t.LanguageCode}"))}");
        Assert.IsTrue(result.Any(t => t.Type == MediaTrackType.Video));
        Assert.IsTrue(result.Any(t => t.Type == MediaTrackType.Audio && t.LanguageCode == "eng"));
        Assert.IsFalse(result.Any(t => t.LanguageCode == "fre"), "No French tracks should be kept");
    }

    // --- Commentary / HI edge cases with subtitle fallback ---

    [TestMethod]
    public void Subtitles_AllCommentary_StillDroppedIfWrongLanguage()
    {
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "French", commentary: true),
            Sub(2, "French", commentary: true)
        };

        var result = tracks.GetAllowedTracks(EnglishDutchSubtitles, "English");

        Assert.AreEqual(0, result.Count, "Commentary subs in unwanted language should be dropped");
    }

    [TestMethod]
    public void Subtitles_HIOnly_KeptIfAllowedLanguage()
    {
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "English", hi: true)
        };
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages = [IsoLanguage.Find("English")],
            RemoveImpaired = true
        };

        // HI is the only English sub — RemoveImpaired safety check should keep it
        var result = tracks.GetAllowedTracks(settings, "English");

        Assert.AreEqual(1, result.Count, "Only HI sub in allowed language should be kept by safety check");
    }

    // A forced track only covers foreign dialogue, so it does not make the SDH
    // track redundant the way a regular full subtitle does. Issue #51.
    [TestMethod]
    public void Subtitles_HIWithOnlyForcedAlternative_IsKept()
    {
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "English", hi: true),
            Sub(2, "English", forced: true)
        };
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages = [IsoLanguage.Find("English")],
            RemoveImpaired = true
        };

        var result = tracks.GetAllowedTracks(settings, "English");

        CollectionAssert.AreEquivalent(new[] { 1, 2 }, result.Select(t => t.Index).ToArray(),
            "forced is not a full-text alternative, so the SDH track must stay");
    }

    [TestMethod]
    public void Audio_AudioDescription_RemovedWhenAlternativeExists()
    {
        var tracks = new List<TrackSnapshot>
        {
            Audio(1, "English", vi: true),
            Audio(2, "English")
        };
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages = [IsoLanguage.Find("English")],
            RemoveImpaired = true
        };

        var result = tracks.GetAllowedTracks(settings, "English");

        CollectionAssert.AreEquivalent(new[] { 2 }, result.Select(t => t.Index).ToArray());
    }

    [TestMethod]
    public void Audio_AudioDescriptionOnly_KeptBySafetyCheck()
    {
        var tracks = new List<TrackSnapshot>
        {
            Audio(1, "English", vi: true)
        };
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages = [IsoLanguage.Find("English")],
            RemoveImpaired = true
        };

        var result = tracks.GetAllowedTracks(settings, "English");

        Assert.AreEqual(1, result.Count, "removing the only audio track would leave silence");
    }

    // "Forced" only means something for subtitles, and it gets inferred from
    // track titles, so audio must keep treating it as an ordinary alternative.
    [TestMethod]
    public void Audio_HIWithForcedAlternative_HIStillRemoved()
    {
        var tracks = new List<TrackSnapshot>
        {
            Audio(1, "English", hi: true),
            Audio(2, "English", trackName: "Forced")
        };
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages = [IsoLanguage.Find("English")],
            RemoveImpaired = true
        };

        var result = tracks.GetAllowedTracks(settings, "English");

        CollectionAssert.AreEquivalent(new[] { 2 }, result.Select(t => t.Index).ToArray());
    }

    [TestMethod]
    public void Subtitles_HIWithRegularAndForced_HIRemoved()
    {
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "English", hi: true),
            Sub(2, "English", forced: true),
            Sub(3, "English")
        };
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages = [IsoLanguage.Find("English")],
            RemoveImpaired = true
        };

        var result = tracks.GetAllowedTracks(settings, "English");

        CollectionAssert.AreEquivalent(new[] { 2, 3 }, result.Select(t => t.Index).ToArray());
    }

    // --- Enabled=false bypasses filtering ---

    [TestMethod]
    public void Audio_DisabledSettings_ReturnsAllTracks()
    {
        var tracks = new List<TrackSnapshot>
        {
            Audio(1, "French"),
            Audio(2, "German"),
            Audio(3, "Japanese")
        };
        var settings = new TrackSettings
        {
            Enabled = false,
            AllowedLanguages = [IsoLanguage.Find("English")]
        };

        var result = tracks.GetAllowedTracks(settings, "English");

        Assert.AreEqual(3, result.Count, "Disabled settings should return all tracks unchanged");
    }

    // --- Multiple allowed languages ---

    [TestMethod]
    public void Subtitles_MultipleAllowedLanguages_KeepsAll()
    {
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "English"),
            Sub(2, "Dutch"),
            Sub(3, "French"),
            Sub(4, "German")
        };

        var result = tracks.GetAllowedTracks(EnglishDutchSubtitles, "English");

        Assert.AreEqual(2, result.Count);
        Assert.IsTrue(result.Any(t => t.LanguageName == "English"), "English should be kept");
        Assert.IsTrue(result.Any(t => t.LanguageName == "Dutch"), "Dutch should be kept");
    }

    // --- RemoveCommentary + RemoveImpaired combined ---

    [TestMethod]
    public void Audio_RemoveCommentaryAndHI_KeepsRegular()
    {
        var tracks = new List<TrackSnapshot>
        {
            Audio(1, "English"),
            Audio(2, "English", commentary: true),
            Audio(3, "English", hi: true)
        };

        var result = tracks.GetAllowedTracks(EnglishDutchAudio, "English");

        Assert.AreEqual(1, result.Count, "Should keep only the regular track");
        Assert.AreEqual(1, result[0].Index, "Should keep track 1 (regular)");
    }

    [TestMethod]
    public void Audio_AllCommentary_SafetyKeepsThem()
    {
        var tracks = new List<TrackSnapshot>
        {
            Audio(1, "English", commentary: true),
            Audio(2, "English", commentary: true)
        };

        var result = tracks.GetAllowedTracks(EnglishDutchAudio, "English");

        Assert.AreEqual(2, result.Count, "When all tracks are commentary, safety check keeps them all");
    }

    [TestMethod]
    public void Audio_AllHI_SafetyKeepsThem()
    {
        var tracks = new List<TrackSnapshot>
        {
            Audio(1, "English", hi: true),
            Audio(2, "English", hi: true)
        };

        var result = tracks.GetAllowedTracks(EnglishDutchAudio, "English");

        Assert.AreEqual(2, result.Count, "When all tracks are HI, safety check keeps them all");
    }

    // --- OriginalLanguage not in AllowedLanguages ---

    [TestMethod]
    public void Subtitles_OriginalLanguageDropped_WhenKeepOriginalDisabled()
    {
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "Japanese"),
            Sub(2, "English")
        };
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages = [IsoLanguage.Find("English")],
            RemoveCommentary = true,
            RemoveImpaired = true
        };

        var result = tracks.GetAllowedTracks(settings, "Japanese");

        Assert.AreEqual(1, result.Count);
        Assert.AreEqual("English", result[0].LanguageName,
            "Japanese (original) should be dropped when KeepOriginal=false");
    }

    [TestMethod]
    public void Audio_OriginalLanguageDropped_FallbackKeepsOne()
    {
        var tracks = new List<TrackSnapshot>
        {
            Audio(1, "Japanese")
        };
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages = [IsoLanguage.Find("English")]
        };

        var result = tracks.GetAllowedTracks(settings, "Japanese");

        Assert.AreEqual(1, result.Count, "Audio fallback should still keep the only track");
    }

    // --- Audio fallback: verify which track is selected ---

    [TestMethod]
    public void Audio_Fallback_PrefersNonCommentaryNonHI()
    {
        var tracks = new List<TrackSnapshot>
        {
            Audio(1, "French", commentary: true),
            Audio(2, "French", hi: true),
            Audio(3, "French")
        };

        var result = tracks.GetAllowedTracks(EnglishDutchAudio, "English");

        Assert.AreEqual(1, result.Count);
        Assert.AreEqual(3, result[0].Index, "Fallback should prefer non-commentary, non-HI track");
    }

    // --- Undetermined language handling ---

    [TestMethod]
    public void Audio_UndeterminedRemapped_WhenSingleTrackAndSettingEnabled()
    {
        var tracks = new List<TrackSnapshot> { Audio(1, "Undetermined") };
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages = [IsoLanguage.Find("English")],
            AssumeUndeterminedIsOriginal = true
        };

        var result = tracks.GetAllowedTracks(settings, "English");

        Assert.AreEqual(1, result.Count);
    }

    [TestMethod]
    public void Audio_UndeterminedDropped_WhenSettingDisabled()
    {
        var tracks = new List<TrackSnapshot>
        {
            Audio(1, "Undetermined"),
            Audio(2, "English")
        };
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages = [IsoLanguage.Find("English")],
            AssumeUndeterminedIsOriginal = false
        };

        var result = tracks.GetAllowedTracks(settings, "English");

        Assert.AreEqual(1, result.Count);
        Assert.AreEqual("English", result[0].LanguageName);
    }

    [TestMethod]
    public void Audio_UndeterminedNotRemapped_WhenMultipleTracks()
    {
        var tracks = new List<TrackSnapshot>
        {
            Audio(1, "Undetermined"),
            Audio(2, "English")
        };
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages = [IsoLanguage.Find("English")],
            AssumeUndeterminedIsOriginal = true
        };

        var result = tracks.GetAllowedTracks(settings, "English");

        Assert.AreEqual(1, result.Count);
        Assert.AreEqual("English", result[0].LanguageName);
    }

    [TestMethod]
    public void Audio_UndeterminedFallback_KeepsTrackWhenOnlyOne()
    {
        var tracks = new List<TrackSnapshot> { Audio(1, "Undetermined") };
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages = [IsoLanguage.Find("English")],
            AssumeUndeterminedIsOriginal = false
        };

        var result = tracks.GetAllowedTracks(settings, "English");

        Assert.AreEqual(1, result.Count);
    }

    [TestMethod]
    public void Subtitles_UndeterminedRemapped_WhenSettingEnabled()
    {
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "Undetermined", languageCode: "und")
        };
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages = [IsoLanguage.Find("English")],
            AssumeUndeterminedIsOriginal = true
        };

        var result = tracks.GetAllowedTracks(settings, "English");

        Assert.AreEqual(1, result.Count);
    }

    [TestMethod]
    public void Audio_UndeterminedKeptViaKeepOriginalLanguage()
    {
        var tracks = new List<TrackSnapshot> { Audio(1, "Undetermined") };
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages = [IsoLanguage.Find("English"), IsoLanguage.OriginalLanguage],
            AssumeUndeterminedIsOriginal = true
        };

        var result = tracks.GetAllowedTracks(settings, "Japanese");

        Assert.AreEqual(1, result.Count);
    }

    [TestMethod]
    public void Audio_UndeterminedNotKeptWithoutKeepOriginal_WhenNotInAllowed()
    {
        var tracks = new List<TrackSnapshot> { Audio(1, "Undetermined") };
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages = [IsoLanguage.Find("English")],
            AssumeUndeterminedIsOriginal = true
        };

        var result = tracks.GetAllowedTracks(settings, "Japanese");

        // Fallback still keeps the only track
        Assert.AreEqual(1, result.Count);
    }

    // --- Undetermined subtitle handling ---

    [TestMethod]
    public void Subtitles_UndeterminedDropped_WhenNotInAllowedLanguages()
    {
        // Undetermined subs are dropped like any other non-allowed language.
        // Users who want to keep them can add "Undetermined" to their allowed languages.
        var tracks = new List<TrackSnapshot> { Sub(1, "Undetermined", languageCode: "und") };
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages = [IsoLanguage.Find("English")]
        };

        var result = tracks.GetAllowedTracks(settings, "Japanese");

        Assert.AreEqual(0, result.Count, "Undetermined subs should be dropped when not in allowed languages");
    }

    [TestMethod]
    public void Subtitles_UndeterminedKept_WhenExplicitlyAllowed()
    {
        // User adds "Undetermined" to allowed languages to keep unlabeled tracks.
        var tracks = new List<TrackSnapshot> { Sub(1, "Undetermined", languageCode: "und") };
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages = [IsoLanguage.Find("English"), IsoLanguage.Find("Undetermined")]
        };

        var result = tracks.GetAllowedTracks(settings, "Japanese");

        Assert.AreEqual(1, result.Count, "Undetermined subs should be kept when explicitly allowed");
    }

    // --- Empty allowed languages ---

    [TestMethod]
    public void Subtitles_EmptyAllowedLanguages_KeepOriginalOnly()
    {
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "English"),
            Sub(2, "French")
        };
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages = [IsoLanguage.OriginalLanguage]
        };

        var result = tracks.GetAllowedTracks(settings, "English");

        Assert.AreEqual(1, result.Count);
        Assert.AreEqual("English", result[0].LanguageName, "Only original should be kept when allowed is empty");
    }

    [TestMethod]
    public void Subtitles_EmptyAllowedLanguages_NoKeepOriginal_DropsAll()
    {
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "English"),
            Sub(2, "French")
        };
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages = []
        };

        var result = tracks.GetAllowedTracks(settings, "English");

        Assert.AreEqual(0, result.Count, "No allowed languages and no keep original should result in empty");
    }

    // Commentary filtering runs first, so the guard must vouch against what
    // survived it. Otherwise the commentary track stands in for the alternative.
    [TestMethod]
    public void RemoveCommentaryAndImpaired_KeepsTheOnlyRemainingTrack()
    {
        var commentary = Sub(0, "English");
        commentary.IsCommentary = true;
        var sdh = Sub(1, "English");
        sdh.IsHearingImpaired = true;

        var file = MakeFile(null, Video(2), commentary, sdh);
        var profile = MakeProfile();
        profile.SubtitleSettings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages = [IsoLanguage.Find("English")],
            RemoveCommentary = true,
            RemoveImpaired = true
        };

        var kept = file.BuildTargetFromProfile(profile).Tracks;

        Assert.AreEqual(1, kept.Count(t => t.Type == MediaTrackType.Subtitles),
            "dropping both would leave the language with no subtitles at all");
    }

    // --- Fallback languages (issues #38 and #57) ---

    private static LanguagePreference Fallback(IsoLanguage language)
    {
        return new LanguagePreference(language) { IsFallback = true };
    }

    private static readonly TrackSettings GermanThenEnglish = new()
    {
        Enabled = true,
        AllowedLanguages = [IsoLanguage.Find("German"), Fallback(IsoLanguage.Find("English"))]
    };

    [TestMethod]
    public void Fallback_DroppedWhenPreferredLanguagePresent()
    {
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "English"),
            Sub(2, "German")
        };

        var result = tracks.GetAllowedTracks(GermanThenEnglish, "English");

        CollectionAssert.AreEquivalent(new[] { 2 }, result.Select(t => t.Index).ToArray());
    }

    [TestMethod]
    public void Fallback_KeptWhenPreferredLanguageMissing()
    {
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "English"),
            Sub(2, "French")
        };

        var result = tracks.GetAllowedTracks(GermanThenEnglish, "English");

        CollectionAssert.AreEquivalent(new[] { 1 }, result.Select(t => t.Index).ToArray());
    }

    // Only the group's own languages compete; anything listed outside it is
    // kept on its own terms.
    [TestMethod]
    public void Fallback_LanguageOutsideGroup_Unaffected()
    {
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages =
                [IsoLanguage.Find("German"), Fallback(IsoLanguage.Find("English")), IsoLanguage.Find("Japanese")]
        };
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "German"),
            Sub(2, "English"),
            Sub(3, "Japanese")
        };

        var result = tracks.GetAllowedTracks(settings, "Japanese");

        CollectionAssert.AreEquivalent(new[] { 1, 3 }, result.Select(t => t.Index).ToArray());
    }

    [TestMethod]
    public void Fallback_Chained_PicksHighestAvailable()
    {
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages =
            [
                IsoLanguage.Find("German"), Fallback(IsoLanguage.Find("Dutch")), Fallback(IsoLanguage.Find("English"))
            ]
        };
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "English"),
            Sub(2, "Dutch")
        };

        var result = tracks.GetAllowedTracks(settings, "English");

        CollectionAssert.AreEquivalent(new[] { 2 }, result.Select(t => t.Index).ToArray());
    }

    [TestMethod]
    public void Fallback_UnderOriginalLanguage_KeptWhenOriginalMissing()
    {
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages = [IsoLanguage.OriginalLanguage, Fallback(IsoLanguage.Find("English"))]
        };
        var tracks = new List<TrackSnapshot>
        {
            Audio(1, "English"),
            Audio(2, "French")
        };

        var result = tracks.GetAllowedTracks(settings, "Japanese");

        CollectionAssert.AreEquivalent(new[] { 1 }, result.Select(t => t.Index).ToArray());
    }

    // The audio safety net keeps one track when everything is filtered out; an
    // excluded codec is the last resort, not the first pick.
    [TestMethod]
    public void ExcludedAudioCodec_SafetyNetPrefersAnotherCodec()
    {
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages = [IsoLanguage.Find("English")],
            RemoveCommentary = true,
            ExcludeCodecs = true,
            ExcludedAudioCodecs = [AudioCodec.TrueHd]
        };
        var tracks = new List<TrackSnapshot>
        {
            Audio(1, "English", nameof(AudioCodec.TrueHd)),
            Audio(2, "English", nameof(AudioCodec.Aac), commentary: true)
        };

        var result = tracks.GetAllowedTracks(settings, "English");

        CollectionAssert.AreEquivalent(new[] { 2 }, result.Select(t => t.Index).ToArray());
    }

    // A language the other filters emptied out never made it into the file, so
    // the fallback still applies.
    [TestMethod]
    public void Fallback_KeptWhenPreferredLanguageIsExcludedCodecOnly()
    {
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages = [IsoLanguage.Find("German"), Fallback(IsoLanguage.Find("English"))],
            ExcludeCodecs = true,
            ExcludedCodecs = [SubtitleCodec.Pgs]
        };
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "German", nameof(SubtitleCodec.Pgs)),
            Sub(2, "English")
        };

        var result = tracks.GetAllowedTracks(settings, "English");

        CollectionAssert.AreEquivalent(new[] { 2 }, result.Select(t => t.Index).ToArray());
    }

    // Per-language limits run before elimination, so they still apply to the
    // fallback that ends up surviving.
    [TestMethod]
    public void Fallback_SurvivingLanguage_KeepsItsMaxTracksLimit()
    {
        var english = Fallback(IsoLanguage.Find("English"));
        english.MaxTracks = 1;
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages = [IsoLanguage.Find("German"), english]
        };
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "English", nameof(SubtitleCodec.Pgs)),
            Sub(2, "English"),
            Sub(3, "English", hi: true)
        };

        var result = tracks.GetAllowedTracks(settings, "English");

        CollectionAssert.AreEquivalent(new[] { 2 }, result.Select(t => t.Index).ToArray(),
            "no German, so English survives, limited to its best track");
    }

    // A regional variant binds to its base entry, so it counts as that
    // language being present and the fallback stays out.
    [TestMethod]
    public void Fallback_VariantOfPreferredLanguage_CountsAsPresent()
    {
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages = [IsoLanguage.Find("French"), Fallback(IsoLanguage.Find("English"))]
        };
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "French (Canada)"),
            Sub(2, "English")
        };

        var result = tracks.GetAllowedTracks(settings, "English");

        CollectionAssert.AreEquivalent(new[] { 1 }, result.Select(t => t.Index).ToArray());
    }

    // The exact "English" entry loses to German, but the unconditional Original
    // entry covers original-language English too and keeps it.
    [TestMethod]
    public void Fallback_TrackCoveredByUnconditionalOriginal_Survives()
    {
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages =
                [IsoLanguage.Find("German"), Fallback(IsoLanguage.Find("English")), IsoLanguage.OriginalLanguage]
        };
        var tracks = new List<TrackSnapshot>
        {
            Audio(1, "German"),
            Audio(2, "English")
        };

        var result = tracks.GetAllowedTracks(settings, "English");

        CollectionAssert.AreEquivalent(new[] { 1, 2 }, result.Select(t => t.Index).ToArray());
    }

    [TestMethod]
    public void Fallback_TrackCoveredByUnconditionalBase_Survives()
    {
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages =
                [IsoLanguage.Find("German"), Fallback(IsoLanguage.Find("French (Canada)")), IsoLanguage.Find("French")]
        };
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "German"),
            Sub(2, "French (Canada)")
        };

        var result = tracks.GetAllowedTracks(settings, "English");

        CollectionAssert.AreEquivalent(new[] { 1, 2 }, result.Select(t => t.Index).ToArray());
    }

    // Japanese binds to its own exact entry, but it is still the original
    // language, so Original counts as present and the fallback under it stays out.
    [TestMethod]
    public void Fallback_OriginalPresentViaExactEntry_DropsFallback()
    {
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages =
                [IsoLanguage.OriginalLanguage, Fallback(IsoLanguage.Find("English")), IsoLanguage.Find("Japanese")]
        };
        var tracks = new List<TrackSnapshot>
        {
            Audio(1, "Japanese"),
            Audio(2, "English")
        };

        var result = tracks.GetAllowedTracks(settings, "Japanese");

        CollectionAssert.AreEquivalent(new[] { 1 }, result.Select(t => t.Index).ToArray());
    }

    // Presence is read off every kept track, whichever group it landed in: the
    // English track bound to the second group's fallback still makes the first
    // group's Original present, so Japanese stays out.
    [TestMethod]
    public void Fallback_PresenceCrossesGroups()
    {
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages =
            [
                IsoLanguage.OriginalLanguage, Fallback(IsoLanguage.Find("Japanese")),
                IsoLanguage.Find("German"), Fallback(IsoLanguage.Find("English"))
            ]
        };
        var tracks = new List<TrackSnapshot>
        {
            Audio(1, "German"),
            Audio(2, "English"),
            Audio(3, "Japanese")
        };

        var result = tracks.GetAllowedTracks(settings, "English");

        CollectionAssert.AreEquivalent(new[] { 1, 2 }, result.Select(t => t.Index).ToArray());
    }

    // A commentary track is not the language being present, so the fallback still
    // applies. The commentary itself stays, being the only German there is.
    [TestMethod]
    public void Fallback_CommentaryOnlyPreferredLanguage_KeepsFallback()
    {
        var settings = new TrackSettings
        {
            Enabled = true,
            RemoveCommentary = true,
            AllowedLanguages = [IsoLanguage.Find("German"), Fallback(IsoLanguage.Find("English"))]
        };
        var tracks = new List<TrackSnapshot>
        {
            Audio(1, "German", commentary: true),
            Audio(2, "English")
        };

        var result = tracks.GetAllowedTracks(settings, "English");

        CollectionAssert.AreEquivalent(new[] { 1, 2 }, result.Select(t => t.Index).ToArray());
    }

    // With SDH removal on, an SDH-only language is as good as absent for the
    // fallback, though the SDH track itself is still vouched for.
    [TestMethod]
    public void Fallback_ImpairedOnlyPreferredLanguage_KeepsFallbackWhenRemovingImpaired()
    {
        var settings = new TrackSettings
        {
            Enabled = true,
            RemoveImpaired = true,
            AllowedLanguages = [IsoLanguage.Find("German"), Fallback(IsoLanguage.Find("English"))]
        };
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "German", hi: true),
            Sub(2, "English")
        };

        var result = tracks.GetAllowedTracks(settings, "English");

        CollectionAssert.AreEquivalent(new[] { 1, 2 }, result.Select(t => t.Index).ToArray());
    }

    [TestMethod]
    public void Fallback_ForcedOnlyPreferredSubtitles_KeepsFallback()
    {
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "German", forced: true),
            Sub(2, "English")
        };

        var result = tracks.GetAllowedTracks(GermanThenEnglish, "English");

        CollectionAssert.AreEquivalent(new[] { 1, 2 }, result.Select(t => t.Index).ToArray());
    }

    // An excluded codec must not vouch for dropping the SDH track and then vanish itself.
    [TestMethod]
    public void ExcludedCodec_DoesNotVouchForRemovingImpaired()
    {
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages = [IsoLanguage.Find("English")],
            RemoveImpaired = true,
            RemoveCommentary = true,
            ExcludeCodecs = true,
            ExcludedCodecs = [SubtitleCodec.Pgs]
        };
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "English", nameof(SubtitleCodec.Srt), hi: true),
            Sub(2, "English", nameof(SubtitleCodec.Pgs)),
            Sub(3, "English", nameof(SubtitleCodec.Pgs), commentary: true)
        };

        var result = tracks.GetAllowedTracks(settings, "English");

        CollectionAssert.AreEqual(new[] { 1 }, result.Select(t => t.Index).ToArray());
    }

    // Issue #27: forced subtitles without the full ones, or the other way round.
    [TestMethod]
    [DataRow(SubtitleCoverage.Both, new[] { 1, 2, 3 })]
    [DataRow(SubtitleCoverage.FullOnly, new[] { 1, 3 })]
    [DataRow(SubtitleCoverage.ForcedOnly, new[] { 2 })]
    public void Subtitles_Coverage_DecidesBetweenFullAndForced(SubtitleCoverage coverage, int[] expected)
    {
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "English"),
            Sub(2, "English", forced: true),
            Sub(3, "English", hi: true)
        };
        var settings = new TrackSettings
        {
            Enabled = true, Coverage = coverage, AllowedLanguages = [IsoLanguage.Find("English")]
        };

        var result = tracks.GetAllowedTracks(settings, "English");

        CollectionAssert.AreEqual(expected, result.Select(t => t.Index).ToArray());
    }

    [TestMethod]
    public void Subtitles_ForcedOnly_AForcedTrackCountsAsTheLanguage()
    {
        // English has a forced subtitle, so the Dutch fallback is not needed. Without one it is.
        var settings = new TrackSettings
        {
            Enabled = true, Coverage = SubtitleCoverage.ForcedOnly,
            AllowedLanguages =
            [
                IsoLanguage.Find("English"),
                new LanguagePreference(IsoLanguage.Find("Dutch")) { IsFallback = true }
            ]
        };
        var withForcedEnglish = new List<TrackSnapshot>
        {
            Sub(1, "English"), Sub(2, "English", forced: true), Sub(3, "Dutch", forced: true)
        };
        var withoutForcedEnglish = new List<TrackSnapshot> { Sub(1, "English"), Sub(2, "Dutch", forced: true) };

        CollectionAssert.AreEqual(new[] { 2 },
            withForcedEnglish.GetAllowedTracks(settings, "English").Select(t => t.Index).ToArray());
        CollectionAssert.AreEqual(new[] { 2 },
            withoutForcedEnglish.GetAllowedTracks(settings, "English").Select(t => t.Index).ToArray());
    }
}
