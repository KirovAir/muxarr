using Muxarr.Core.Extensions;
using Muxarr.Core.Language;
using Muxarr.Core.Models;
using Muxarr.Data.Entities;
using Muxarr.Data.Extensions;
using Muxarr.Web.Services;
using static Muxarr.Tests.TestData;

namespace Muxarr.Tests;

/// <summary>
/// A converted file must come out of the next scan with nothing left to do. Every layout of up
/// to three tracks is run through every combination of the settings that decide what stays.
/// </summary>
[TestClass]
public class ConvergenceTests
{
    private static readonly string[] Languages = ["English", "French", "Undetermined"];
    private static readonly string[] Kinds = ["main", "commentary", "impaired", "forced"];

    [TestMethod]
    [DataRow(MediaTrackType.Audio)]
    [DataRow(MediaTrackType.Subtitles)]
    public void EveryLayout_SettlesAfterOneConversion(MediaTrackType type)
    {
        var failures = new List<string>();
        foreach (var (label, settings) in SettingsVariants(type))
        foreach (var original in new[] { "English", null })
        foreach (var layout in Layouts(type))
        {
            var tracks = new List<TrackSnapshot> { Video(0), Audio(1, "English", isDefault: true) };
            if (type == MediaTrackType.Audio)
            {
                tracks.RemoveAt(1);
            }

            tracks.AddRange(layout.Select((t, i) => Make(type, tracks.Count + i, t.Language, t.Kind, i == 0)));
            var file = MakeFile(original, tracks.ToArray());
            file.Snapshot.ContainerType = "Matroska";
            var profile = type == MediaTrackType.Audio ? MakeProfile(audio: settings) : MakeProfile(subtitle: settings);

            var converted = Apply(file, file.BuildTargetFromProfile(profile));
            var next = ConversionPlanner.Plan(converted.ToMediaSnapshot(), converted.BuildTargetFromProfile(profile));

            if (next.Strategy != ConversionPlanner.ConversionStrategy.Skip
                || !converted.Snapshot.Tracks.Any(t => t.Type == MediaTrackType.Audio))
            {
                failures.Add($"{label}, original {original ?? "unknown"}: {Show(file)} => {Show(converted)}");
            }
        }

        Assert.AreEqual(0, failures.Count, string.Join("\n", failures.Take(10)));
    }

    private static IEnumerable<List<(string Language, string Kind)>> Layouts(MediaTrackType type)
    {
        var options = (from l in Languages
            from k in Kinds
            where type == MediaTrackType.Subtitles || k != "forced"
            select (l, k)).ToList();
        List<List<(string, string)>> level = [[]];
        for (var size = 1; size <= 3; size++)
        {
            level = level.SelectMany(prefix => options.Select(o => prefix.Append(o).ToList())).ToList();
            foreach (var layout in level)
            {
                yield return layout;
            }
        }
    }

    private static IEnumerable<(string Label, TrackSettings Settings)> SettingsVariants(MediaTrackType type)
    {
        var english = IsoLanguage.Find("English");
        var french = IsoLanguage.Find("French");
        var lists = new (string Name, IsoLanguage[] Languages, bool SecondIsFallback)[]
        {
            ("Original", [IsoLanguage.OriginalLanguage], false),
            ("Original + English", [IsoLanguage.OriginalLanguage, english], false),
            ("English", [english], false),
            ("French", [french], false),
            ("Original, else French", [IsoLanguage.OriginalLanguage, french], true),
            ("French, else Original", [french, IsoLanguage.OriginalLanguage], true),
            ("Original + Undetermined", [IsoLanguage.OriginalLanguage, IsoLanguage.Find("Undetermined")], false)
        };

        foreach (var (name, languages, secondIsFallback) in lists)
        foreach (var assume in new[] { false, true })
        foreach (var commentary in new[] { false, true })
        foreach (var impaired in new[] { false, true })
        foreach (var max in new int?[] { null, 1 })
        foreach (var coverage in Enum.GetValues<SubtitleCoverage>())
        {
            // Audio has no coverage, and commentary removal has nothing to do with it.
            if (coverage != SubtitleCoverage.Both && (type == MediaTrackType.Audio || commentary))
            {
                continue;
            }

            yield return ($"[{name}] assume und {assume}, remove commentary {commentary}, remove impaired {impaired}, max {max}, {coverage}",
                new TrackSettings
                {
                    Enabled = true,
                    AssumeUndeterminedIsOriginal = assume,
                    RemoveCommentary = commentary,
                    RemoveImpaired = impaired,
                    Coverage = coverage,
                    AllowedLanguages = languages.Select((l, i) => new LanguagePreference(l)
                    {
                        MaxTracks = max, IsFallback = secondIsFallback && i == 1
                    }).ToList()
                });
        }
    }

    private static TrackSnapshot Make(MediaTrackType type, int index, string language, string kind, bool first)
    {
        return type == MediaTrackType.Audio
            ? Audio(index, language, first ? nameof(AudioCodec.Ac3) : nameof(AudioCodec.Dts), isDefault: first,
                commentary: kind == "commentary", vi: kind == "impaired")
            : Sub(index, language, forced: kind == "forced", hi: kind == "impaired", commentary: kind == "commentary");
    }

    // The file as a rescan would see it after the plan was written.
    private static MediaFile Apply(MediaFile file, ConversionPlan target)
    {
        var tracks = new List<TrackSnapshot>();
        foreach (var plan in target.Tracks)
        {
            var track = file.Snapshot.Tracks.Single(t => t.Index == plan.Index).ToSnapshot();
            track.Index = tracks.Count;
            track.Name = plan.Name ?? track.Name;
            if (plan.LanguageCode != null)
            {
                track.LanguageCode = plan.LanguageCode;
                track.LanguageName = IsoLanguage.Find(plan.LanguageCode).Name;
            }

            track.IsDefault = plan.IsDefault ?? track.IsDefault;
            track.IsForced = plan.IsForced ?? track.IsForced;
            track.IsHearingImpaired = plan.IsHearingImpaired ?? track.IsHearingImpaired;
            track.IsVisualImpaired = plan.IsVisualImpaired ?? track.IsVisualImpaired;
            track.IsCommentary = plan.IsCommentary ?? track.IsCommentary;
            track.IsOriginal = plan.IsOriginal ?? track.IsOriginal;
            track.IsDub = plan.IsDub ?? track.IsDub;
            tracks.Add(track);
        }

        var converted = MakeFile(file.OriginalLanguage, tracks.ToArray());
        converted.Snapshot.ContainerType = file.Snapshot.ContainerType;
        return converted;
    }

    private static string Show(MediaFile file)
    {
        return string.Join(" | ", file.Snapshot.Tracks.Where(t => t.Type != MediaTrackType.Video).Select(t =>
            t.LanguageCode + (t.IsCommentary ? " commentary" : "") + (t.IsVisualImpaired || t.IsHearingImpaired ? " impaired" : "")
            + (t.IsForced ? " forced" : "") + (t.IsDefault ? " default" : "")));
    }
}
