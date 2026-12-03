using Muxarr.Core.Extensions;
using Muxarr.Data.Entities;

namespace Muxarr.Data.Extensions;

public static class ProfileExtensions
{
    // A profile for this original language goes before one that takes every file.
    public static Profile? GetBestCandidate(this IEnumerable<Profile> list, string path, string? originalLanguage)
    {
        return list
            .Where(x => x.Covers(path) && x.AppliesTo(originalLanguage))
            .OrderByDescending(x => x.OriginalLanguages.Count > 0)
            .FirstOrDefault();
    }

    // "/media/Movies" does not hold a file in "/media/Movies4K".
    public static bool Covers(this Profile profile, string path)
    {
        char[] separators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];
        return profile.Directories.Select(x => x.TrimEnd(separators)).Any(x => separators.Any(s =>
            path.StartsWith(x + s, StringComparison.InvariantCultureIgnoreCase)));
    }

    public static bool AppliesTo(this Profile profile, string? originalLanguage)
    {
        return profile.OriginalLanguages.Count == 0
               || profile.OriginalLanguages.Any(x => MediaFileExtensions.SameBaseLanguage(x, originalLanguage));
    }

    public static Profile Clone(this Profile profile)
    {
        var clone = new Profile();
        clone.AudioSettings = profile.AudioSettings.LazyClone();
        clone.SubtitleSettings = profile.SubtitleSettings.LazyClone();
        clone.Directories = profile.Directories.LazyClone();
        clone.OriginalLanguages = profile.OriginalLanguages.LazyClone();
        clone.Name = profile.Name;
        clone.Id = profile.Id;
        clone.ClearVideoTrackNames = profile.ClearVideoTrackNames;
        clone.ClearFileTitle = profile.ClearFileTitle;
        clone.RemoveChapters = profile.RemoveChapters;
        clone.TrimToVideoLength = profile.TrimToVideoLength;
        clone.SkipHardlinkedFiles = profile.SkipHardlinkedFiles;
        return clone;
    }
}
