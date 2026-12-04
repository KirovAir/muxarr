using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Muxarr.Core.Extensions;
using Muxarr.Core.Language;
using Muxarr.Core.Models;
using Muxarr.Data.Extensions;

namespace Muxarr.Data.Entities;

public enum TrackReorderStrategy
{
    /// <summary>Preserve original track order from the source file.</summary>
    DontReorder,

    /// <summary>Reorder tracks alphabetically by language name. Source order is kept within a language.</summary>
    Alphabetical,

    /// <summary>
    /// Reorder tracks to match the AllowedLanguages priority list. Source order is kept within a language.
    /// Requires AllowedLanguages to be configured.
    /// </summary>
    MatchLanguagePriority
}

public enum DefaultTrackStrategy
{
    /// <summary>
    /// Preserve original default flags from the source file. No changes made.
    /// </summary>
    DontChange,

    /// <summary>
    /// Commentary, accessibility, and dub tracks are marked as non-default.
    /// All other tracks remain eligible - the player picks based on its own language preferences.
    /// </summary>
    SpecCompliant,

    /// <summary>
    /// Only the first priority language's tracks are marked as default.
    /// Requires AllowedLanguages to be configured for a meaningful priority order.
    /// Use when the player doesn't have language preference settings.
    /// </summary>
    ForceFirstLanguage
}

/// <summary>Where a profile wants its kept text subtitles. Image subtitles never move.</summary>
public enum SubtitleLocation
{
    WhereTheyAre,
    InsideFile,
    NextToFile
}

public enum TrackFlag
{
    [Display(Name = "SDH")]
    HearingImpaired,

    [Display(Name = "Forced")]
    Forced,

    [Display(Name = "Commentary")]
    Commentary,

    [Display(Name = "AD")]
    VisualImpaired,

    [Display(Name = "Dub")]
    Dub
}

public static class TrackFlagExtensions
{
    public static readonly TrackFlag[] All = Enum.GetValues<TrackFlag>();

    public static bool Matches(this TrackFlag flag, IMediaTrack track)
    {
        return flag switch
        {
            TrackFlag.HearingImpaired => track.IsHearingImpaired,
            TrackFlag.Forced => track.IsForced,
            TrackFlag.Commentary => track.IsCommentary,
            TrackFlag.VisualImpaired => track.IsVisualImpaired,
            TrackFlag.Dub => track.IsDub,
            _ => false
        };
    }
}

public class Profile : AuditableEntity
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public List<string> Directories { get; set; } = new();

    // Only files in one of these original languages. Empty takes every file.
    public List<string> OriginalLanguages { get; set; } = new();
    public bool ClearVideoTrackNames { get; set; }
    public bool ClearFileTitle { get; set; }
    public bool RemoveChapters { get; set; }
    public bool TrimToVideoLength { get; set; }
    public bool SkipHardlinkedFiles { get; set; }
    public TrackSettings AudioSettings { get; set; } = new();
    public TrackSettings SubtitleSettings { get; set; } = new();
    public ICollection<MediaFile> MediaFiles { get; set; } = new List<MediaFile>();
}

// Which of a language's full and forced subtitles are kept. Audio ignores it.
public enum SubtitleCoverage
{
    Both,
    FullOnly,
    ForcedOnly
}

// What happens to commentary, SDH and audio description.
public enum ExtraPolicy
{
    Keep,

    // Removed when the language has something better: a full subtitle for SDH, any other track for commentary.
    KeepWhenAlone,

    Remove
}

public class TrackSettings
{
    public bool Enabled { get; set; }
    public List<LanguagePreference> AllowedLanguages { get; set; } = new();

    // The switches versions before the three-way choice stored. Still written, so a profile survives going back.
    public bool RemoveCommentary
    {
        get => Commentary != ExtraPolicy.Keep;
        set => Commentary = value ? Commentary == ExtraPolicy.Keep ? ExtraPolicy.KeepWhenAlone : Commentary : ExtraPolicy.Keep;
    }

    public bool RemoveImpaired
    {
        get => Impaired != ExtraPolicy.Keep;
        set => Impaired = value ? Impaired == ExtraPolicy.Keep ? ExtraPolicy.KeepWhenAlone : Impaired : ExtraPolicy.Keep;
    }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ExtraPolicy Commentary { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ExtraPolicy Impaired { get; set; }

    public SubtitleCoverage Coverage { get; set; }
    public bool AssumeUndeterminedIsOriginal { get; set; }

    /// <summary>
    /// Controls how the default track flag is assigned. Works independently of track removal.
    /// ForceFirstLanguage requires AllowedLanguages to be configured for a meaningful priority order.
    /// </summary>
    public DefaultTrackStrategy DefaultStrategy { get; set; }

    // With the first language as default: its forced subtitle wins over the full one.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DefaultToForced { get; set; }

    /// <summary>
    /// Controls whether and how tracks are physically reordered in the output file.
    /// </summary>
    public TrackReorderStrategy ReorderStrategy { get; set; }

    public bool StandardizeTrackNames { get; set; }
    public string TrackNameTemplate { get; set; } = string.Empty;
    public Dictionary<TrackFlag, string> TrackNameOverrides { get; set; } = new();
    public bool ExcludeCodecs { get; set; }
    public List<SubtitleCodec> ExcludedCodecs { get; set; } = [];
    public List<AudioCodec> ExcludedAudioCodecs { get; set; } = [];

    // Subtitles only.
    public SubtitleLocation Location { get; set; }
    public bool DeleteMovedSubtitleFiles { get; set; }
    public bool KeepRegionInSubtitleFileNames { get; set; }

    /// <summary>
    /// Finds the first flag-specific override that applies to the track.
    /// Flags are checked in enum order (SDH > Forced > Commentary > AD).
    /// Empty-string entries count as "no override" (user cleared the box).
    /// </summary>
    public bool TryGetMatchingOverride(IMediaTrack track, out string template)
    {
        foreach (var flag in TrackFlagExtensions.All)
        {
            if (flag.Matches(track)
                && TrackNameOverrides.TryGetValue(flag, out var overrideTemplate)
                && !string.IsNullOrEmpty(overrideTemplate))
            {
                template = overrideTemplate;
                return true;
            }
        }

        template = string.Empty;
        return false;
    }

    /// <summary>
    /// Returns the first matching flag-specific override, or the default template.
    /// </summary>
    public string ResolveTemplate(IMediaTrack track)
    {
        return TryGetMatchingOverride(track, out var overrideTemplate) ? overrideTemplate : TrackNameTemplate;
    }
}

public class ProfileConfiguration : AuditEntityConfiguration<Profile>
{
    public override void Configure(EntityTypeBuilder<Profile> builder)
    {
        base.Configure(builder);

        builder.ToTable(nameof(Profile));
        builder.HasKey(e => e.Id);

        builder.Property(e => e.Id)
            .IsRequired();

        builder.Property(e => e.ClearVideoTrackNames)
            .IsRequired()
            .HasDefaultValue(false);

        builder.Property(e => e.ClearFileTitle)
            .IsRequired()
            .HasDefaultValue(false);

        builder.Property(e => e.RemoveChapters)
            .IsRequired()
            .HasDefaultValue(false);

        builder.Property(e => e.TrimToVideoLength)
            .IsRequired()
            .HasDefaultValue(false);

        builder.Property(e => e.SkipHardlinkedFiles)
            .IsRequired()
            .HasDefaultValue(false);

        builder.Property(e => e.AudioSettings)
            .HasJsonConversion();

        builder.Property(e => e.SubtitleSettings)
            .HasJsonConversion();
    }
}
