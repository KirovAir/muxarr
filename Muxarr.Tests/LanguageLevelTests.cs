using Muxarr.Core.Extensions;
using Muxarr.Core.Language;
using Muxarr.Core.Models;
using Muxarr.Core.Utilities;
using Muxarr.Data.Entities;
using Muxarr.Data.Extensions;
using static Muxarr.Tests.TestData;

namespace Muxarr.Tests;

// Levels in a fallback group, the three-way choice for SDH and commentary, and what one language overrides.
[TestClass]
public class LanguageLevelTests
{
    private static LanguagePreference Fallback(IsoLanguage language)
    {
        return new LanguagePreference(language) { Relation = LanguageRelation.NextTier };
    }

    private static LanguagePreference SameTier(IsoLanguage language)
    {
        return new LanguagePreference(language) { Relation = LanguageRelation.SameTier };
    }

    // --- Shared tiers (issue #66) ---

    // Norwegian and Bokmål share a tier, English waits on the pair. Before tiers
    // Bokmål started its own group, so a file without it pulled English in.
    private static readonly TrackSettings NorwegianPairThenEnglish = new()
    {
        Enabled = true,
        AllowedLanguages =
        [
            IsoLanguage.Find("nor"), SameTier(IsoLanguage.Find("nob")), Fallback(IsoLanguage.Find("English"))
        ]
    };

    [TestMethod]
    public void SharedTier_HalfTheTierPresent_StillClaimsIt()
    {
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "nor"),
            Sub(2, "English")
        };

        var result = tracks.GetAllowedTracks(NorwegianPairThenEnglish, "English");

        CollectionAssert.AreEquivalent(new[] { 1 }, result.Select(t => t.Index).ToArray());
    }

    [TestMethod]
    public void SharedTier_KeepsBothLanguages()
    {
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "nor"),
            Sub(2, "nob"),
            Sub(3, "English")
        };

        var result = tracks.GetAllowedTracks(NorwegianPairThenEnglish, "English");

        CollectionAssert.AreEquivalent(new[] { 1, 2 }, result.Select(t => t.Index).ToArray());
    }

    [TestMethod]
    public void SharedTier_WholeTierMissing_KeepsFallback()
    {
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "English"),
            Sub(2, "French")
        };

        var result = tracks.GetAllowedTracks(NorwegianPairThenEnglish, "English");

        CollectionAssert.AreEquivalent(new[] { 1 }, result.Select(t => t.Index).ToArray());
    }

    // A language sharing a lower tier goes inactive with that tier, not on its own.
    [TestMethod]
    public void SharedTier_BelowAClaimedTier_GoesInactiveToo()
    {
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages =
            [
                IsoLanguage.Find("German"), Fallback(IsoLanguage.Find("English")),
                SameTier(IsoLanguage.Find("Dutch"))
            ]
        };
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "German"),
            Sub(2, "English"),
            Sub(3, "Dutch")
        };

        var result = tracks.GetAllowedTracks(settings, "English");

        CollectionAssert.AreEquivalent(new[] { 1 }, result.Select(t => t.Index).ToArray());
    }

    [TestMethod]
    public void SharedTier_BelowAMissingTier_KeepsTheWholeTier()
    {
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages =
            [
                IsoLanguage.Find("German"), Fallback(IsoLanguage.Find("English")),
                SameTier(IsoLanguage.Find("Dutch"))
            ]
        };
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "English"),
            Sub(2, "Dutch")
        };

        var result = tracks.GetAllowedTracks(settings, "English");

        CollectionAssert.AreEquivalent(new[] { 1, 2 }, result.Select(t => t.Index).ToArray());
    }

    // A shared tier deeper in the group still wins as a unit over the tiers below it.
    [TestMethod]
    public void SharedTier_MiddleTierClaimsOverTheOneBelow()
    {
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages =
            [
                IsoLanguage.Find("German"), Fallback(IsoLanguage.Find("English")),
                SameTier(IsoLanguage.Find("Dutch")), Fallback(IsoLanguage.Find("French"))
            ]
        };
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "Dutch"),
            Sub(2, "French")
        };

        var result = tracks.GetAllowedTracks(settings, "English");

        CollectionAssert.AreEquivalent(new[] { 1 }, result.Select(t => t.Index).ToArray());
    }

    // --- Language families in a fallback group (issue #66) ---

    // With Bokmål under Norwegian, a plain Norwegian entry covers nob tracks, so
    // the English fallback stays out without listing Bokmål at all.
    [TestMethod]
    public void Fallback_BaseLanguageEntry_ClaimsVariantTracks()
    {
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages = [IsoLanguage.Find("Norwegian"), Fallback(IsoLanguage.Find("English"))]
        };
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "nob"),
            Sub(2, "English")
        };

        var result = tracks.GetAllowedTracks(settings, "English");

        CollectionAssert.AreEquivalent(new[] { 1 }, result.Select(t => t.Index).ToArray());
    }

    // --- Per-language subtitle types (issue #27) ---

    private static LanguagePreference ForcedOnly(string language)
    {
        return new LanguagePreference(IsoLanguage.Find(language)) { Coverage = SubtitleCoverage.ForcedOnly };
    }

    private static LanguagePreference FullOnly(string language)
    {
        return new LanguagePreference(IsoLanguage.Find(language)) { Coverage = SubtitleCoverage.FullOnly };
    }

    [TestMethod]
    public void Coverage_ForcedOnly_DropsTheFullSubtitle()
    {
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages = [ForcedOnly("French")]
        };
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "French"),
            Sub(2, "French", forced: true),
            Sub(3, "French", hi: true)
        };

        var result = tracks.GetAllowedTracks(settings, "French");

        CollectionAssert.AreEquivalent(new[] { 2 }, result.Select(t => t.Index).ToArray());
    }

    // The hard coverage step runs first, so a full subtitle never excuses
    // dropping a forced SDH one and then gets dropped itself.
    [TestMethod]
    public void Coverage_ForcedOnly_WithSoftSdh_KeepsTheForcedSdhTrack()
    {
        var settings = new TrackSettings
        {
            Enabled = true,
            Impaired = ExtraPolicy.KeepWhenAlone,
            AllowedLanguages = [ForcedOnly("French")]
        };
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "French"),
            Sub(2, "French", forced: true, hi: true)
        };

        var result = tracks.GetAllowedTracks(settings, "French");

        CollectionAssert.AreEquivalent(new[] { 2 }, result.Select(t => t.Index).ToArray());
    }

    // Remove is exact, unlike KeepWhenAlone: it does not keep the extra just
    // because it is the only track the language has.
    [TestMethod]
    public void ExtraPolicy_Remove_DropsTheOnlyTrackToo()
    {
        var settings = new TrackSettings
        {
            Enabled = true,
            Impaired = ExtraPolicy.Remove,
            Commentary = ExtraPolicy.Remove,
            AllowedLanguages = [IsoLanguage.Find("English")]
        };
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "English", hi: true),
            Sub(2, "English", commentary: true)
        };

        Assert.AreEqual(0, tracks.GetAllowedTracks(settings, "English").Count);
    }

    // The keep-one-audio-track net prefers any other track over one a policy
    // removes outright, so "Remove commentary" is not undone by the net.
    [TestMethod]
    public void ExtraPolicy_Remove_IsNotUndoneByTheAudioSafetyNet()
    {
        var settings = new TrackSettings
        {
            Enabled = true,
            Commentary = ExtraPolicy.Remove,
            AllowedLanguages = [IsoLanguage.Find("English")]
        };
        var tracks = new List<TrackSnapshot>
        {
            Audio(1, "English", commentary: true),
            Audio(2, "French")
        };

        var result = tracks.GetAllowedTracks(settings, "English");

        CollectionAssert.AreEquivalent(new[] { 2 }, result.Select(t => t.Index).ToArray());
    }

    // An entry that wants forced subtitles only has said what the language means
    // to it, so a forced track counts as the language being present.
    [TestMethod]
    public void Coverage_ForcedOnlyEntry_ClaimsItsGroupWithAForcedTrack()
    {
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages = [ForcedOnly("French"), Fallback(IsoLanguage.Find("English"))]
        };
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "French", forced: true),
            Sub(2, "English")
        };

        var result = tracks.GetAllowedTracks(settings, "French");

        CollectionAssert.AreEquivalent(new[] { 1 }, result.Select(t => t.Index).ToArray());
    }

    // An always-removed SDH track is gone before the softer commentary rule looks for an alternative.
    [TestMethod]
    public void ExtraPolicy_Remove_DoesNotVouchForTheSofterRule()
    {
        var settings = new TrackSettings
        {
            Enabled = true,
            Impaired = ExtraPolicy.Remove,
            Commentary = ExtraPolicy.KeepWhenAlone,
            AllowedLanguages = [IsoLanguage.Find("Dutch")]
        };
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "Dutch", hi: true),
            Sub(2, "Dutch", commentary: true)
        };

        var result = tracks.GetAllowedTracks(settings, "Dutch");

        CollectionAssert.AreEquivalent(new[] { 2 }, result.Select(t => t.Index).ToArray());
    }

    // A forced track kept by a forced-only entry does not make a full-only entry present.
    [TestMethod]
    public void Coverage_PresenceGoesByEachEntrysOwnChoice()
    {
        var original = new LanguagePreference(IsoLanguage.OriginalLanguage) { Coverage = SubtitleCoverage.FullOnly };
        var settings = new TrackSettings
        {
            Enabled = true,
            AllowedLanguages = [original, Fallback(IsoLanguage.Find("German")), ForcedOnly("English")]
        };
        var tracks = new List<TrackSnapshot>
        {
            Sub(1, "English", forced: true),
            Sub(2, "German")
        };

        var result = tracks.GetAllowedTracks(settings, "English");

        CollectionAssert.AreEquivalent(new[] { 1, 2 }, result.Select(t => t.Index).ToArray());
    }

    // --- What is stored ---

    // A profile from before levels reads back the same, and what a newer version adds leaves the old fields readable.
    [TestMethod]
    public void OldProfileJson_ReadsBackAsTheSameRules()
    {
        var restored = JsonHelper.Deserialize<TrackSettings>(
            """{"Enabled":true,"AllowedLanguages":[{"Language":{"Name":"German"},"MaxTracks":1},{"Language":{"Name":"English"},"IsFallback":true}],"RemoveImpaired":true,"RemoveCommentary":false}""");

        Assert.IsNotNull(restored);
        Assert.AreEqual(LanguageRelation.NewGroup, restored.AllowedLanguages[0].Relation);
        Assert.AreEqual(LanguageRelation.NextTier, restored.AllowedLanguages[1].Relation);
        Assert.IsNull(restored.AllowedLanguages[0].Coverage);
        Assert.AreEqual(ExtraPolicy.KeepWhenAlone, restored.Impaired);
        Assert.AreEqual(ExtraPolicy.Keep, restored.Commentary);
    }

    [TestMethod]
    public void NewChoices_RoundTrip_AndStayReadableForAnOlderVersion()
    {
        var settings = new TrackSettings
        {
            Enabled = true,
            Commentary = ExtraPolicy.Remove,
            AllowedLanguages =
            [
                IsoLanguage.Find("Dutch"),
                new LanguagePreference(IsoLanguage.Find("German")) { Relation = LanguageRelation.SameTier },
                new LanguagePreference(IsoLanguage.Find("English"))
                {
                    Relation = LanguageRelation.NextTier, Coverage = SubtitleCoverage.ForcedOnly
                }
            ]
        };

        var json = JsonHelper.Serialize(settings);
        var restored = JsonHelper.Deserialize<TrackSettings>(json)!;

        Assert.AreEqual(ExtraPolicy.Remove, restored.Commentary);
        Assert.AreEqual(LanguageRelation.SameTier, restored.AllowedLanguages[1].Relation);
        Assert.AreEqual(LanguageRelation.NextTier, restored.AllowedLanguages[2].Relation);
        Assert.AreEqual(SubtitleCoverage.ForcedOnly, restored.AllowedLanguages[2].Coverage);

        // The fields a version before this one reads.
        StringAssert.Contains(json, "\"RemoveCommentary\":true");
        StringAssert.Contains(json, "\"IsFallback\":true");
    }

    // Both shapes in one payload settle on the relation, whichever comes first.
    [TestMethod]
    public void FallbackFlag_DoesNotOverrideAnExplicitRelation()
    {
        foreach (var json in new[]
                 {
                     """[{"Language":{"Name":"Dutch"},"Relation":"SameTier","IsFallback":true}]""",
                     """[{"Language":{"Name":"Dutch"},"IsFallback":true,"Relation":"SameTier"}]"""
                 })
        {
            var restored = JsonHelper.Deserialize<List<LanguagePreference>>(json)!;
            Assert.AreEqual(LanguageRelation.SameTier, restored[0].Relation, json);
        }
    }
}
