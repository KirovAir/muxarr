using Muxarr.Core.Models;
using Muxarr.Data.Entities;

namespace Muxarr.Web.Helpers;

// The words for a language's own choices, so the row and its settings say the same thing.
public static class PolicyText
{
    public static string Coverage(SubtitleCoverage coverage)
    {
        return coverage switch
        {
            SubtitleCoverage.FullOnly => "Full only",
            SubtitleCoverage.ForcedOnly => "Forced only",
            _ => "Full and forced"
        };
    }

    // The short note on a language row: only what differs from the profile.
    public static string Overrides(LanguagePreference pref, MediaTrackType type)
    {
        var parts = new List<string>();
        if (pref.Coverage is { } coverage && type == MediaTrackType.Subtitles)
        {
            parts.Add(Coverage(coverage));
        }

        if (pref.MaxTracks is { } max)
        {
            parts.Add($"keep {max}");
        }

        return string.Join(" · ", parts).ToLowerInvariant();
    }
}
