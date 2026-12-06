using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Muxarr.Core.Extensions;
using Muxarr.Core.FFmpeg;
using Muxarr.Core.Language;
using Muxarr.Core.MkvToolNix;
using Muxarr.Core.Models;
using Muxarr.Core.Utilities;
using Muxarr.Data.Entities;

namespace Muxarr.Data.Extensions;

public static class MediaFileExtensions
{
    public static IQueryable<MediaFile> WithTracks(this IQueryable<MediaFile> query)
    {
        return query.Include(f => f.Snapshot.Tracks);
    }

    public static IQueryable<MediaFile> WithTracksAndProfile(this IQueryable<MediaFile> query)
    {
        return query.Include(f => f.Snapshot.Tracks).Include(f => f.Profile);
    }

    // The library's file filter, also the shape the queue API takes.
    public static IQueryable<MediaFile> ApplyFileFilter(this IQueryable<MediaFile> query, string? filter)
    {
        return filter switch
        {
            "tracks" => query.Where(x => x.HasRedundantTracks || x.HasMisplacedSubtitles),
            "metadata" => query.Where(x => x.HasNonStandardMetadata || x.HasRemovableChapters),
            "any" => query.Where(x => x.HasRedundantTracks || x.HasNonStandardMetadata || x.HasRemovableChapters || x.HasMisplacedSubtitles),
            "warnings" => query.Where(x => x.HasScanWarning),
            "ignored" => query.Where(x => x.IsIgnored),
            _ => query
        };
    }

    public static bool NeedsFileProbe(this MediaFile file, FileInfo fileInfo)
    {
        return file.Snapshot is null || file.Snapshot.Tracks.Count == 0 || file.Snapshot.Resolution == null ||
               file.UpdatedDate < fileInfo.LastWriteTimeUtc ||
               file.UpdatedDate < fileInfo.CreationTimeUtc || file.Size != fileInfo.Length;
    }

    public static bool NeedsArrProbe(this MediaFile file)
    {
        return string.IsNullOrEmpty(file.Title) || string.IsNullOrEmpty(file.OriginalLanguage);
    }

    public static string GetName(this MediaFile file)
    {
        return string.IsNullOrEmpty(file.Title) ? Path.GetFileNameWithoutExtension(file.Path) : file.Title;
    }

    public static List<T> GetVideoTracks<T>(this IEnumerable<T> tracks) where T : IMediaTrack
    {
        return tracks.Where(x => x.Type == MediaTrackType.Video).ToList();
    }

    public static List<T> GetAudioTracks<T>(this IEnumerable<T> tracks) where T : IMediaTrack
    {
        return tracks.Where(x => x.Type == MediaTrackType.Audio).ToList();
    }

    public static List<T> GetSubtitleTracks<T>(this IEnumerable<T> tracks) where T : IMediaTrack
    {
        return tracks.Where(x => x.Type == MediaTrackType.Subtitles).ToList();
    }

    public static long LongestDurationMs<T>(this IEnumerable<T> tracks) where T : IMediaTrack
    {
        return tracks.Select(t => t.DurationMs).DefaultIfEmpty(0).Max();
    }

    public static void SetFileData(this MediaFile file, MkvMergeInfo? mkvInfo)
    {
        if (mkvInfo == null)
        {
            file.AttachSnapshot(new MediaSnapshot { CapturedAt = DateTime.UtcNow });
            return;
        }

        var tracks = new List<TrackSnapshot>();
        foreach (var x in mkvInfo.Tracks)
        {
            var language = PickMkvTrackLanguage(x.Properties);
            var track = new TrackSnapshot
            {
                Type = x.Type.ToMediaTrackType(),
                IsCommentary = x.IsCommentary(),
                IsHearingImpaired = x.IsHearingImpaired(),
                IsVisualImpaired = x.IsVisualImpaired(),
                IsDefault = x.Properties.DefaultTrack,
                IsForced = x.IsForced(),
                IsOriginal = x.IsOriginal(),
                IsDub = x.IsDub(),
                LanguageCode = language,
                LanguageName = IsoLanguage.Find(language).Name,
                AudioChannels = x.Properties.AudioChannels,
                Codec = CodecExtensions.ParseCodec(x.Codec),
                Name = x.Properties.TrackName,
                Index = x.Id
            };

            track.RefineLanguageFromName();
            tracks.Add(track);
        }

        var containerType = mkvInfo.Container?.Type;
        var firstVideoTrack = mkvInfo.Tracks.FirstOrDefault(t => t.Type == "video");

        file.AttachSnapshot(new MediaSnapshot
        {
            CapturedAt = DateTime.UtcNow,
            ContainerType = containerType,
            Title = mkvInfo.Container?.Properties?.Title,
            Resolution = firstVideoTrack?.Properties.PixelDimensions,
            VideoBitDepth = firstVideoTrack?.Properties.ColorBitsPerChannel ?? 0,
            DurationMs = (mkvInfo.Container?.Properties?.Duration ?? 0) / 1_000_000,
            TrackCount = tracks.Count,
            HasChapters = mkvInfo.Chapters.Sum(c => c.NumEntries) > 0,
            HasAttachments = mkvInfo.Attachments.Count > 0,
            HasFaststart = containerType.ToContainerFamily() == ContainerFamily.Mp4
                           && FFmpeg.IsFaststartLayout(file.Path),
            Tracks = tracks
        });
    }

    // ffmpeg overwrites AC-3/E-AC-3 flags from the bitstream's service type, so read the header our editors write.
    private static void ReadMatroskaFlags(TrackSnapshot track, TrackProperties header, string? trackName)
    {
        track.IsDefault = header.DefaultTrack;
        track.IsForced = header.ForcedTrack || TrackNameFlags.ContainsForced(trackName);
        track.IsOriginal = header.FlagOriginal;
        track.IsHearingImpaired |= header.FlagHearingImpaired;
        track.IsVisualImpaired |= header.FlagVisualImpaired || header.FlagTextDescriptions;
        track.IsCommentary |= header.FlagCommentary;
    }

    // Reuse the existing snapshot when the new probe is byte-identical, so
    // unchanged re-scans don't grow the table and MediaConversion FKs stay stable.
    public static void AttachSnapshot(this MediaFile file, MediaSnapshot snapshot)
    {
        if (file.Snapshot is not null && EntityCompare.Equal(file.Snapshot, snapshot))
        {
            return;
        }

        file.Snapshot = snapshot;
    }

    /// <summary>
    /// Populates a MediaFile by running ffprobe on <see cref="MediaFile.Path"/>.
    /// ffprobe merges Matroska SimpleTags over the real header values, so
    /// track name/language and the title come from mkvmerge on Matroska.
    /// Container type is normalized to the canonical strings mkvmerge emits.
    /// </summary>
    public static async Task<ProcessJsonResult<FFprobeResult>> SetFileDataFromFFprobe(this MediaFile file)
    {
        var probeResult = await FFmpeg.GetStreamInfo(file.Path);
        file.ProbeOutput = !string.IsNullOrEmpty(probeResult.Error) ? probeResult.Error : probeResult.Output;
        file.HasScanWarning = false;

        var probe = probeResult.Result;
        if (probe == null)
        {
            file.AttachSnapshot(new MediaSnapshot { CapturedAt = DateTime.UtcNow });
            return probeResult;
        }

        // ffprobe runs at -v error. Any stderr alongside a valid JSON result
        // means the file scanned but the demuxer flagged a problem.
        file.HasScanWarning = !string.IsNullOrEmpty(probeResult.Error);

        var containerType = NormalizeFFprobeContainer(probe.Format?.FormatName);
        var family = containerType.ToContainerFamily();
        var mkvInfo = family == ContainerFamily.Matroska ? (await MkvMerge.GetFileInfo(file.Path)).Result : null;
        var tracks = new List<TrackSnapshot>();

        // ffprobe's disposition.dub is only trustworthy for containers that
        // carry a real dub atom. On Matroska, ffmpeg infers dub=1 from
        // FlagOriginal=0, so any track our profile marks as not-original
        // gets a bogus dub flag. MKV has no FlagDub; the title is authoritative.
        var trustDispositionDub = family != ContainerFamily.Matroska;

        foreach (var stream in probe.Streams)
        {
            var type = stream.CodecType.ToMediaTrackTypeFromFFprobe();
            if (type == MediaTrackType.Unknown)
            {
                continue; // skip data/attachment/timecode streams
            }

            var disposition = stream.Disposition ?? new FFprobeDisposition();

            // Attached pictures (cover art / episode thumbnails) are reported as
            // video streams by ffprobe but are not real tracks — mkvmerge treats
            // them as attachments on the MKV side, so skip them here for parity.
            // Including them would double-count in the validator and ffmpeg's
            // mp4 muxer also remaps their codec tag on stream-copy.
            if (disposition.AttachedPic == 1)
            {
                continue;
            }

            var tags = stream.Tags;

            // Both tools number tracks in TrackEntry order; on a type mismatch trust neither.
            var mkvTrack = mkvInfo?.Tracks.FirstOrDefault(t => t.Id == stream.Index);
            if (mkvTrack != null && mkvTrack.Type.ToMediaTrackType() != type)
            {
                mkvTrack = null;
            }

            // Matroska: read the header our editors write, or write-verify never converges.
            string? trackName;
            string language;
            if (mkvTrack != null)
            {
                trackName = string.IsNullOrEmpty(mkvTrack.Properties.TrackName) ? null : mkvTrack.Properties.TrackName;
                language = PickMkvTrackLanguage(mkvTrack.Properties);
            }
            else
            {
                trackName = PickTrackName(tags);
                language = GetTag(tags, "language") ?? "und";
            }

            var track = new TrackSnapshot
            {
                Type = type,
                Index = stream.Index,
                Codec = CodecExtensions.ParseCodec(stream.CodecName ?? string.Empty, stream.Profile),
                LanguageCode = language,
                LanguageName = IsoLanguage.Find(language).Name,
                Name = trackName,
                AudioChannels = stream.Channels,
                AudioFeature = AudioCodecExtensions.ParseAudioFeature(stream.Profile),
                IsDefault = disposition.Default == 1,
                IsForced = disposition.Forced == 1 || TrackNameFlags.ContainsForced(trackName),
                IsHearingImpaired =
                    disposition.HearingImpaired == 1 || TrackNameFlags.ContainsHearingImpaired(trackName),
                // flag_text_descriptions in Matroska is exposed by ffprobe
                // as disposition.descriptions; merge it in so the parity
                // against mkvmerge's IsVisualImpaired stays tight.
                IsVisualImpaired = disposition.VisualImpaired == 1
                                   || disposition.Descriptions == 1
                                   || TrackNameFlags.ContainsVisualImpaired(trackName),
                IsCommentary = disposition.Comment == 1 || TrackNameFlags.ContainsCommentary(trackName),
                IsOriginal = disposition.Original == 1,
                IsDub = (trustDispositionDub && disposition.Dub == 1) || TrackNameFlags.ContainsDub(trackName),
                DurationMs = ParseTrackDurationMs(stream, family)
            };

            if (mkvTrack != null)
            {
                ReadMatroskaFlags(track, mkvTrack.Properties, trackName);
            }

            track.RefineLanguageFromName();
            tracks.Add(track);
        }

        var video = probe.Streams.FirstOrDefault(s => s.CodecType == "video");
        string? resolution = null;
        if (video is { Width: > 0, Height: > 0 })
        {
            resolution = $"{video.Width}x{video.Height}";
        }

        var videoBitDepth = int.TryParse(video?.BitsPerRawSample, out var depth) ? depth : 0;

        long durationMs = 0;
        if (double.TryParse(probe.Format?.Duration, NumberStyles.Any, CultureInfo.InvariantCulture,
                out var durationSec))
        {
            durationMs = (long)(durationSec * 1000);
        }

        file.AttachSnapshot(new MediaSnapshot
        {
            CapturedAt = DateTime.UtcNow,
            ContainerType = containerType,
            Title = ReadContainerTitle(mkvInfo, probe.Format?.Tags, family),
            Resolution = resolution,
            VideoBitDepth = videoBitDepth,
            DurationMs = durationMs,
            TrackCount = tracks.Count,
            HasChapters = probe.Chapters.Count > 0,
            HasAttachments = probe.Streams.Any(s => s.CodecType == "attachment"),
            HasFaststart = family == ContainerFamily.Mp4 && FFmpeg.IsFaststartLayout(file.Path),
            Tracks = tracks
        });

        return probeResult;
    }

    /// <summary>
    /// Normalizes ffprobe's comma-separated format_name ("mov,mp4,m4a,3gp,3g2,mj2")
    /// into the canonical container strings mkvmerge emits, so ContainerFamily
    /// classification stays single-sourced.
    /// </summary>
    private static string? NormalizeFFprobeContainer(string? formatName)
    {
        if (string.IsNullOrEmpty(formatName))
        {
            return null;
        }

        var lower = formatName.ToLowerInvariant();
        if (lower.Contains("matroska") || lower.Contains("webm"))
        {
            return "Matroska";
        }

        if (lower.Contains("mp4") || lower.Contains("mov") || lower.Contains("m4a") || lower.Contains("3gp"))
        {
            return "MP4/QuickTime";
        }

        return formatName;
    }

    private static MediaTrackType ToMediaTrackTypeFromFFprobe(this string? codecType)
    {
        return codecType switch
        {
            "video" => MediaTrackType.Video,
            "audio" => MediaTrackType.Audio,
            "subtitle" => MediaTrackType.Subtitles,
            _ => MediaTrackType.Unknown
        };
    }

    /// <summary>
    /// Picks the track title from an ffprobe tags dict. MP4-family files
    /// surface it as "name" (from udta.name), "title" covers the rest.
    /// </summary>
    private static string? PickTrackName(Dictionary<string, string>? tags)
    {
        return GetTag(tags, "name") ?? GetTag(tags, "title");
    }

    /// <summary>
    /// Second-source language resolution from the track name, applied at scan time.
    /// An unset language falls back to a name that spells one out ("French"), and a
    /// variant marker ("VFQ", "Truefrench", "Latino") refines a base language to its
    /// regional form. Refinement changes the display name only — LanguageCode keeps
    /// what the file actually says, so nothing is written back on its account.
    /// Public because a preview of a track has to read the same way a scan of it
    /// would, or the UI shows a language the next scan disagrees with.
    /// </summary>
    public static void RefineLanguageFromName(this TrackSnapshot track)
    {
        if (track.Type == MediaTrackType.Video || string.IsNullOrEmpty(track.Name))
        {
            return;
        }

        var current = IsoLanguage.Find(track.LanguageName);
        if (current == IsoLanguage.Unknown || current.Name == IsoLanguage.UndeterminedName)
        {
            var parsed = IsoLanguage.Find(track.Name, true);
            if (parsed != IsoLanguage.Unknown)
            {
                track.LanguageName = parsed.Name;
                track.LanguageCode = parsed.WriteCode ?? track.LanguageCode;
                current = parsed;
            }
        }

        var variant = LanguageVariants.Detect(track.Name, current);
        if (variant != null)
        {
            track.LanguageName = variant.Name;
        }
    }

    // Base-language comparison for checks against the arr-synced original language.
    // The arrs only ever report the plain language, so a refined "French (France)"
    // track must still count as the original audio of a French movie.
    internal static bool SameBaseLanguage(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
        {
            return false;
        }

        if (string.Equals(a, b, StringComparison.Ordinal))
        {
            return true;
        }

        var langA = IsoLanguage.Find(a);
        return langA != IsoLanguage.Unknown && langA.Base.Equals(IsoLanguage.Find(b).Base);
    }

    // LanguageIETF wins over the legacy element (Matroska spec order), but only
    // when it says more: mkvmerge stamps a base tag ("fr") on every mux, and
    // swapping fre for fr would churn every snapshot and {lang} name for
    // nothing. Regional tags (fr-CA) and disagreements pass through — reading
    // them back is what lets a BCP 47 write converge on the next scan. Last
    // resort is a LANGUAGE tag normalized through the ISO list.
    private static string PickMkvTrackLanguage(TrackProperties props)
    {
        var legacy = string.IsNullOrEmpty(props.Language) || props.Language == "und" ? null : props.Language;
        var ietf = string.IsNullOrEmpty(props.LanguageIetf) || props.LanguageIetf == "und"
            ? null
            : props.LanguageIetf;

        if (ietf != null)
        {
            var iso = IsoLanguage.Find(ietf);
            if (iso != IsoLanguage.Unknown)
            {
                var redundant = legacy != null && iso.IetfTag == null && IsoLanguage.Find(legacy) == iso;
                return redundant ? legacy! : ietf;
            }
        }

        if (legacy != null)
        {
            return legacy;
        }

        var tagged = IsoLanguage.Find(props.TagLanguage);
        return tagged != IsoLanguage.Unknown ? tagged.ThreeLetterCode ?? "und" : "und";
    }

    // Exact match first so a header-derived key wins over a merged tag.
    private static string? GetTag(Dictionary<string, string>? tags, string key)
    {
        if (tags == null)
        {
            return null;
        }

        if (tags.TryGetValue(key, out var exact) && !string.IsNullOrEmpty(exact))
        {
            return exact;
        }

        foreach (var (k, v) in tags)
        {
            if (k.Equals(key, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(v))
            {
                return v;
            }
        }

        return null;
    }

    // ffprobe's format tags conflate the segment title with global tags, so ask
    // mkvmerge. A value it disagrees with is a global tag no writer can clear,
    // and clearing would destroy the real title while the visible one stayed.
    private static string? ReadContainerTitle(MkvMergeInfo? mkvInfo, Dictionary<string, string>? tags,
        ContainerFamily family)
    {
        var probed = GetTag(tags, "title");
        if (family != ContainerFamily.Matroska)
        {
            return probed;
        }

        var segment = mkvInfo?.Container?.Properties?.Title;
        return string.Equals(segment ?? "", probed ?? "", StringComparison.Ordinal) ? segment : null;
    }

    // Matroska keeps per-track length in the DURATION tag. Its stream.duration
    // is the segment length instead: absent on video/audio, and the whole
    // container's length on subtitles. MP4 has no tag but a real stream.duration.
    private static long ParseTrackDurationMs(FFprobeStream stream, ContainerFamily family)
    {
        // ffprobe suffixes a Matroska tag with its language, so this can arrive
        // as DURATION-eng rather than DURATION.
        var tagged = stream.Tags?.FirstOrDefault(t =>
            t.Key.Equals("DURATION", StringComparison.OrdinalIgnoreCase)
            || t.Key.StartsWith("DURATION-", StringComparison.OrdinalIgnoreCase)).Value;

        if (!string.IsNullOrEmpty(tagged))
        {
            return ParseTagDurationMs(tagged);
        }

        // No tag on Matroska means unknown, not the segment length.
        return family == ContainerFamily.Matroska ? 0 : ParseDurationMs(stream.Duration);
    }

    // DURATION is HH:MM:SS.nnnnnnnnn; TimeSpan only parses seven fractional digits.
    private static long ParseTagDurationMs(string duration)
    {
        var dot = duration.IndexOf('.');
        if (dot >= 0 && duration.Length - dot > 8)
        {
            duration = duration[..(dot + 8)];
        }

        return TimeSpan.TryParse(duration, CultureInfo.InvariantCulture, out var parsed)
            ? (long)parsed.TotalMilliseconds
            : 0;
    }

    private static long ParseDurationMs(string? duration)
    {
        if (string.IsNullOrEmpty(duration))
        {
            return 0;
        }

        return double.TryParse(duration, NumberStyles.Any, CultureInfo.InvariantCulture, out var seconds)
            ? (long)(seconds * 1000)
            : 0;
    }

    // Matroska only reports a per-track length through the DURATION tag and plenty
    // of remuxes carry none. Measure the tail so a dropped track leaves a yardstick.
    public static async Task<(Dictionary<int, long>? Ends, string? Error)> MeasureTrackEndsMs(this MediaFile file,
        CancellationToken cancel = default)
    {
        var untagged = file.Snapshot.Tracks.Where(t => t.DurationMs <= 0).Select(t => t.Index).ToList();
        return untagged.Count == 0
            ? (new Dictionary<int, long>(), null)
            : await FFmpeg.MeasureTrackEndsMs(file.Path, file.Snapshot.DurationMs, untagged, cancel);
    }

    // Allowed tracks filtering

    private static List<TrackSnapshot> GetAllowedTracks(MediaFile file, Profile? profile = null)
    {
        var p = profile ?? file.Profile;
        var sourceTracks = file.Snapshot.Tracks;
        if (sourceTracks.Count == 0 || p == null)
        {
            return sourceTracks.ToList();
        }

        var result = new List<TrackSnapshot>();
        result.AddRange(sourceTracks.GetVideoTracks());
        result.AddRange(GetAllowedTracks(sourceTracks.GetAudioTracks(), p.AudioSettings, file.OriginalLanguage));
        var subtitles = sourceTracks.GetSubtitleTracks();
        result.AddRange(GetAllowedTracks(file.SubtitleCandidates(p), p.SubtitleSettings, file.OriginalLanguage,
            subtitles.Count));

        return result;
    }

    /// <summary>
    /// One line per audio or subtitle track the profile removes, with the reason,
    /// for the conversion log. Empty when it keeps them all.
    /// </summary>
    public static List<string> DescribeRemovals(this MediaFile file, Profile? profile = null)
    {
        var p = profile ?? file.Profile;
        var lines = new List<string>();
        if (p == null || file.Snapshot.Tracks.Count == 0)
        {
            return lines;
        }

        // Subtitle files that could go in are weighed with the file's own tracks, only those get a line.
        var source = file.Snapshot.Tracks;
        foreach (var (tracks, settings, own) in new[]
                 {
                     (source.GetAudioTracks(), p.AudioSettings, (int?)null),
                     (file.SubtitleCandidates(p), p.SubtitleSettings, source.GetSubtitleTracks().Count)
                 })
        {
            var reasons = tracks.ExplainRemovals(settings, file.OriginalLanguage, own);
            lines.AddRange(tracks.Where(t => t.Index < SubtitleFile.FirstIndex && reasons.ContainsKey(t.Index))
                .OrderBy(t => t.Index)
                .Select(t => $"Removing {t.Describe()}: {reasons[t.Index]}."));
        }

        return lines;
    }

    /// <summary>"audio #2 English DTS 5.1 "Director's Cut"", for log lines.</summary>
    public static string Describe(this IMediaTrack track)
    {
        var kind = track.Type switch
        {
            MediaTrackType.Audio => "audio",
            MediaTrackType.Subtitles => "subtitle",
            _ => "video"
        };
        var codec = string.IsNullOrEmpty(track.Codec) ? "" : $" {track.FormatCodec()}";
        var layout = track.Type == MediaTrackType.Audio && track.GetChannelLayout() is { } l ? $" {l}" : "";
        var name = string.IsNullOrEmpty(track.Name) ? "" : $" \"{track.Name}\"";
        return $"{kind} #{track.Index} {track.LanguageName}{codec}{layout}{name}";
    }

    /// <summary>
    /// Why each track of this type would be removed, by track index. Empty when
    /// the profile keeps them all. Same decisions as GetAllowedTracks; this only
    /// puts them into words for the conversion log.
    /// </summary>
    public static Dictionary<int, string> ExplainRemovals<T>(this List<T> tracks, TrackSettings s,
        string? originalLanguage, int? undeterminedCount = null) where T : IMediaTrack
    {
        var reasons = new Dictionary<int, string>();
        tracks.GetAllowedTracks(s, originalLanguage, reasons, undeterminedCount);
        return reasons;
    }

    public static List<SubtitleFile> Sidecars(this MediaFile file)
    {
        for (var i = 0; i < file.SubtitleFiles.Count; i++)
        {
            file.SubtitleFiles[i].Index = SubtitleFile.FirstIndex + i;
        }

        return file.SubtitleFiles;
    }

    // Muxing in needs Matroska.
    public static SubtitleLocation SubtitleLocationFor(this MediaFile file, Profile profile)
    {
        var location = profile.SubtitleSettings.Location;
        return location == SubtitleLocation.InsideFile
               && file.Snapshot.ContainerType.ToContainerFamily() != ContainerFamily.Matroska
            ? SubtitleLocation.WhereTheyAre
            : location;
    }

    // A file already in the container is left alone, or it would be muxed in every time.
    private static List<TrackSnapshot> SubtitleCandidates(this MediaFile file, Profile profile)
    {
        var embedded = file.Snapshot.Tracks.GetSubtitleTracks();
        if (file.SubtitleLocationFor(profile) != SubtitleLocation.InsideFile)
        {
            return embedded;
        }

        // Two files that are the same subtitle would both go in; the lowest copy number wins.
        var candidates = embedded.ToList();
        var seen = new HashSet<string>();
        foreach (var sidecar in file.Sidecars().Where(f => f.CanMuxIn && !embedded.Any(f.Matches))
                     .OrderBy(f => f.Number).ThenBy(f => f.DiskName, StringComparer.Ordinal))
        {
            if (seen.Add(sidecar.Identity))
            {
                candidates.Add(sidecar.ToSnapshot());
            }
        }

        return candidates;
    }

    // undeterminedCount: the file's own track count, when the list also holds sidecars.
    public static List<T> GetAllowedTracks<T>(this List<T> tracks, TrackSettings s, string? originalLanguage,
        int? undeterminedCount = null)
        where T : IMediaTrack
    {
        return tracks.GetAllowedTracks(s, originalLanguage, null, undeterminedCount);
    }

    private static List<T> GetAllowedTracks<T>(this List<T> tracks, TrackSettings s, string? originalLanguage,
        Dictionary<int, string>? removalReasons, int? undeterminedCount) where T : IMediaTrack
    {
        if (tracks.Count == 0)
        {
            return tracks;
        }

        // Source order is track order, whatever order the list was loaded in.
        tracks = tracks.OrderBy(t => t.Index).ToList();

        // --- Track filtering (only when removal is enabled) ---
        var allowedTracks = tracks.ToList();

        var assumeUndetermined = (undeterminedCount ?? tracks.Count) == 1
                                 && tracks[0].ShouldResolveUndetermined(s, 1, originalLanguage);

        if (s.Enabled)
        {
            string LanguageOf(T t) => ResolveLanguage(t, originalLanguage, assumeUndetermined);

            var reasons = new Dictionary<T, string>();

            // 1. Which entries keep each track, most specific first. A track no
            //    entry keeps is out. The first entry is the one it is bound to:
            //    that entry's overrides apply, and tracks bound to the same entry
            //    are filtered as one language ("French (Canada)" under "French").
            var keptBy = tracks.ToDictionary(t => t,
                t => MatchingPreferences(LanguageOf(t), originalLanguage, s));
            foreach (var t in tracks.Where(t => keptBy[t].Count == 0))
            {
                reasons[t] = $"{LanguageOf(t)} is not one of the profile's languages";
            }

            // 2. The per-language rules: commentary, SDH/AD, codecs, track limits.
            //    With the original language unknown, each language the entry keeps is filtered on its own.
            var kept = new HashSet<T>();
            var originalUnknown = !IsKnownLanguage(originalLanguage);
            foreach (var group in tracks.Where(t => keptBy[t].Count > 0).GroupBy(t =>
                         (Pref: keptBy[t][0],
                          Language: originalUnknown && keptBy[t][0].IsOriginalLanguagePlaceholder
                              ? LanguageOf(t)
                              : null)))
            {
                kept.UnionWith(FilterLanguage(group.ToList(), group.Key.Pref, s,
                    (t, why) => reasons[t] = why));
            }

            // 3. Fallbacks. A track stays as long as any entry keeping it is still
            //    active, not just the one it is bound to: an unconditional
            //    "Original Language" or base entry keeps tracks whose exact entry
            //    is a fallback the file did not need.
            var inactive = InactiveFallbacks(kept, keptBy, s);
            foreach (var t in kept.Where(t => keptBy[t].All(inactive.Contains)))
            {
                reasons[t] = $"{LanguageOf(t)} is only a fallback, and a language above it is in the file";
            }

            kept.RemoveWhere(t => keptBy[t].All(inactive.Contains));

            allowedTracks = tracks.Where(kept.Contains).ToList();

            bool CodecAllowed(T t) => !s.ExcludeCodecs || (t.Type == MediaTrackType.Audio
                ? !s.ExcludedAudioCodecs.Contains(t.GetAudioCodec())
                : !s.ExcludedCodecs.Contains(t.GetSubtitleCodec()));
            bool Wanted(T t) => MatchingPreferences(t.LanguageName, originalLanguage, s).Count > 0
                                || SameBaseLanguage(t.LanguageName, originalLanguage);
            var hadMainTrack = allowedTracks.Any(t => !IsExtra(t));

            // 4. Nothing kept is the film in its original language, so an unlabeled track is probably it.
            //    It stays as it is: taking it for the original would let a guess decide what else goes.
            if (s.AssumeUndeterminedIsOriginal && IsKnownLanguage(originalLanguage)
                && MatchingPreferences(originalLanguage!, originalLanguage, s).Any(p => !inactive.Contains(p))
                && !allowedTracks.Any(t => !IsExtra(t) && SameBaseLanguage(LanguageOf(t), originalLanguage)))
            {
                // Not the ones the profile has its own entry for, that entry already decided.
                var unlabeled = tracks.Where(t => IsUnlabeled(t) && !IsExtra(t) && CodecAllowed(t)
                                                  && CoverageKeeps(t, s) && keptBy[t].Count == 0);
                allowedTracks = allowedTracks.Union(unlabeled).OrderBy(t => t.Index).ToList();
            }

            // 5. Audio always keeps the film itself: silence is never correct, and neither is a film
            //    left with only its commentary or audio description. Subtitles can go to zero.
            if (tracks[0].Type != MediaTrackType.Subtitles && !allowedTracks.Any(t => !IsExtra(t)))
            {
                // With nothing kept at all an excluded codec only ranks lower, silence is worse.
                var mainTracks = tracks.Where(t => !IsExtra(t)).ToList();
                var candidates = allowedTracks.Count > 0
                    ? mainTracks.Where(CodecAllowed).ToList()
                    : mainTracks.Count > 0 ? mainTracks : tracks;

                if (candidates.Count > 0)
                {
                    (bool Wanted, bool CodecAllowed, bool NotCommentary, bool NotImpaired) Rank(T t) => (
                        Wanted(t),
                        CodecAllowed(t),
                        !t.IsCommentary,
                        !IsImpaired(t));

                    var best = candidates
                        .OrderByDescending(t => Rank(t).Wanted)
                        .ThenByDescending(t => Rank(t).CodecAllowed)
                        .ThenByDescending(t => Rank(t).NotCommentary)
                        .ThenByDescending(t => Rank(t).NotImpaired)
                        // The file's own main track: the default one, else the first.
                        .ThenByDescending(t => t.IsDefault)
                        .ThenBy(t => t.Index)
                        .First();

                    // An unlabeled track could be the wanted one, so its equally good unlabeled peers stay
                    // with it. A labeled foreign track is a known unwanted language, only the one stays.
                    var added = IsUnlabeled(best)
                        ? candidates.Where(t => t.Index == best.Index || (IsUnlabeled(t) && Rank(t) == Rank(best)))
                        : [best];
                    allowedTracks = allowedTracks.Union(added).OrderBy(t => t.Index).ToList();
                }
            }

            // Commentary and AD that only stayed for want of a main track go again once the film is there.
            // A dub in a language nobody asked for is not the film, they stay beside that.
            if (!hadMainTrack && tracks[0].Type == MediaTrackType.Audio
                && allowedTracks.Any(t => !IsExtra(t) && (IsUnlabeled(t) || Wanted(t))))
            {
                foreach (var extra in allowedTracks.Where(t => IsExtra(t)).ToList())
                {
                    if (s.RemoveCommentary && extra.IsCommentary)
                    {
                        allowedTracks.Remove(extra);
                        reasons[extra] = "commentary";
                    }
                    else if (s.RemoveImpaired && IsImpaired(extra))
                    {
                        allowedTracks.Remove(extra);
                        reasons[extra] = "SDH or audio description";
                    }
                }
            }

            if (removalReasons != null)
            {
                foreach (var (t, why) in reasons.Where(r => !allowedTracks.Contains(r.Key)))
                {
                    removalReasons[t.Index] = why;
                }

                foreach (var t in tracks.Where(t => !allowedTracks.Contains(t) && !reasons.ContainsKey(t)))
                {
                    removalReasons[t.Index] = "removed by the profile";
                }
            }
        }

        // --- Track reordering (independent of removal) ---
        if (s.ReorderStrategy != TrackReorderStrategy.DontReorder && allowedTracks.Count > 1)
        {
            // Within a language group, preserve source order rather than
            // re-sorting by quality. The scorer's "regular > forced > SDH"
            // ranking is right for deduplication (which single track to keep)
            // but wrong for ordering (where in the file to place them) - it
            // forces Blu-ray-style "forced then regular" layouts to flip, and
            // pushes SDH tracks around in ways the source file never asked for.
            // A lone untagged track is placed as the language it is about to get, so the order holds after that.
            string PlacedAs(T t) => assumeUndetermined && t.Index == tracks[0].Index ? originalLanguage! : t.LanguageName;

            if (s.ReorderStrategy == TrackReorderStrategy.MatchLanguagePriority && s.AllowedLanguages.Count > 0)
            {
                allowedTracks = allowedTracks
                    .OrderBy(t => GetLanguagePriority(PlacedAs(t), s, originalLanguage))
                    .ThenBy(t => t.Index)
                    .ToList();
            }
            else if (s.ReorderStrategy == TrackReorderStrategy.Alphabetical)
            {
                allowedTracks = allowedTracks
                    .OrderBy(PlacedAs, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(t => t.Index)
                    .ToList();
            }
        }

        return allowedTracks;
    }

    // The language a track is filtered as. An untagged track is taken to be the
    // file's original language, and so is a lone undetermined one when the
    // profile says to assume that.
    private static string ResolveLanguage(IMediaTrack track, string? originalLanguage, bool assumeUndetermined)
    {
        if (track.LanguageName == IsoLanguage.UnknownName)
        {
            return originalLanguage ?? IsoLanguage.UnknownName;
        }

        return assumeUndetermined && track.LanguageName == IsoLanguage.UndeterminedName
            ? originalLanguage!
            : track.LanguageName;
    }

    // The rules that run within one language, in order. Codec exclusion goes
    // first because it is unconditional: a track it removes must not vouch as
    // the alternative that lets commentary or SDH/AD removal drop a track, or
    // the language ends up with nothing. Those two each keep the track when
    // it is the only option left.
    private static IEnumerable<T> FilterLanguage<T>(List<T> tracksInLanguage, LanguagePreference pref,
        TrackSettings s, Action<T, string>? removed = null) where T : IMediaTrack
    {
        var filteredTracks = tracksInLanguage.ToList();

        // Each rule narrows the list; whatever it drops is reported with its reason.
        void Narrow(List<T> next, string why)
        {
            if (removed != null)
            {
                foreach (var t in filteredTracks.Where(t => !next.Contains(t)))
                {
                    removed(t, why);
                }
            }

            filteredTracks = next;
        }

        var isSubtitles = tracksInLanguage[0].Type == MediaTrackType.Subtitles;
        if (isSubtitles && s.Coverage != SubtitleCoverage.Both)
        {
            Narrow(filteredTracks.Where(t => CoverageKeeps(t, s)).ToList(), s.Coverage == SubtitleCoverage.ForcedOnly
                ? "the profile keeps forced subtitles only"
                : "the profile keeps full subtitles only");
        }

        if (s.ExcludeCodecs)
        {
            Narrow(tracksInLanguage[0].Type == MediaTrackType.Audio
                ? filteredTracks.Where(t => !s.ExcludedAudioCodecs.Contains(t.GetAudioCodec())).ToList()
                : filteredTracks.Where(t => !s.ExcludedCodecs.Contains(t.GetSubtitleCodec())).ToList(),
                "its codec is excluded");
        }

        if (s.RemoveCommentary)
        {
            if (filteredTracks.Any(t => !t.IsCommentary))
            {
                Narrow(filteredTracks.Where(t => !t.IsCommentary).ToList(), "commentary");
            }
        }

        if (s.RemoveImpaired)
        {
            // A forced subtitle only translates foreign dialogue and signs, so it
            // is no substitute for the full captions an SDH track carries.
            // With forced subtitles only there is nothing else to compare with.
            var forcedCounts = s.Coverage == SubtitleCoverage.ForcedOnly;

            // Vouch against what survived the filters above, or a commentary
            // track just removed can stand in for the alternative we need.
            if (filteredTracks.Any(t => !IsImpaired(t) && !(isSubtitles && t.IsForced && !forcedCounts)))
            {
                Narrow(filteredTracks.Where(t => !IsImpaired(t)).ToList(), "SDH or audio description");
            }
        }

        // Apply per-language track limits (MaxTracks).
        // After language/flag/codec filtering, keep only the top N tracks by quality score.
        // Audio and subtitles score on different axes, so each uses its own strategy.
        // Ties go to the earlier track in the file.
        if (pref.MaxTracks is > 0)
        {
            var isAudio = tracksInLanguage[0].Type == MediaTrackType.Audio;
            Narrow(filteredTracks
                .OrderByDescending(t => isAudio
                    ? TrackQualityScorer.ScoreAudio(t, pref.QualityStrategy)
                    : TrackQualityScorer.ScoreSubtitle(t, pref.SubtitleStrategy))
                .ThenBy(t => t.Index)
                .Take(pref.MaxTracks.Value)
                .ToList(), $"over the limit of {pref.MaxTracks.Value} {pref.Name} track{(pref.MaxTracks.Value == 1 ? "" : "s")}");
        }

        return filteredTracks;
    }

    /// <summary>
    /// The fallback entries the file did not need. Walks the priority list in
    /// order: the first entry of a group the file has a track for claims it, and
    /// the fallbacks below it go inactive. Presence goes by every entry that keeps
    /// a track, not just the one it is bound to, so original-language English
    /// counts for "Original Language" even when an exact English entry took the
    /// tracks. A language whose tracks were all filtered out counts as absent, and
    /// so does one left with only tracks that cannot stand in for it, so the next
    /// one down gets its turn.
    /// </summary>
    private static HashSet<LanguagePreference> InactiveFallbacks<T>(HashSet<T> kept,
        Dictionary<T, List<LanguagePreference>> keptBy, TrackSettings s) where T : IMediaTrack
    {
        var present = kept.Where(t => RepresentsLanguage(t, s)).SelectMany(t => keptBy[t]).ToHashSet();
        var inactive = new HashSet<LanguagePreference>();
        var claimed = false;
        foreach (var pref in s.AllowedLanguages)
        {
            if (!pref.IsFallback)
            {
                claimed = false;
            }

            if (claimed)
            {
                inactive.Add(pref);
            }
            else
            {
                claimed = present.Contains(pref);
            }
        }

        return inactive;
    }

    // Whether a track counts as its language being present when deciding if a
    // fallback is needed. Commentary and forced subtitles never do: they are extras,
    // not the language, unless forced subtitles are all the profile keeps. SDH and
    // audio description do unless the profile removes them, in which case a
    // language left with only those still wants its fallback.
    private static bool RepresentsLanguage(IMediaTrack track, TrackSettings s)
    {
        return !track.IsCommentary
               && !(track.Type == MediaTrackType.Subtitles && track.IsForced
                    && s.Coverage != SubtitleCoverage.ForcedOnly)
               && !(s.RemoveImpaired && IsImpaired(track));
    }

    private static bool CoverageKeeps(IMediaTrack track, TrackSettings s)
    {
        return track.Type != MediaTrackType.Subtitles || s.Coverage switch
        {
            SubtitleCoverage.FullOnly => !track.IsForced,
            SubtitleCoverage.ForcedOnly => track.IsForced,
            _ => true
        };
    }

    /// <summary>
    /// The entries that keep a language, most specific first: an exact name match,
    /// then a base-language entry covering one of its variants ("French" keeps
    /// "French (Canada)"), then the Original Language placeholder. Per-language
    /// overrides come from the first, so overrides on "English" are used instead of
    /// "Original Language" overrides when both apply; whether the language is kept
    /// at all can come from any of them.
    /// </summary>
    private static List<LanguagePreference> MatchingPreferences(string language, string? originalLanguage,
        TrackSettings s)
    {
        var lang = IsoLanguage.Find(language);
        var matches = s.AllowedLanguages.Where(x => x.Name == language).ToList();
        matches.AddRange(s.AllowedLanguages.Where(x =>
            x.Name != language && !x.IsOriginalLanguagePlaceholder && IsoLanguage.Find(x.Name).Includes(lang)));
        // Original language unknown: the entry keeps every language rather than guess.
        if (SameBaseLanguage(language, originalLanguage) || !IsKnownLanguage(originalLanguage))
        {
            matches.AddRange(s.AllowedLanguages.Where(x => x.IsOriginalLanguagePlaceholder));
        }

        return matches;
    }

    // A real language from Sonarr/Radarr: not missing, and not their "Unknown".
    private static bool IsKnownLanguage(string? language)
    {
        return !string.IsNullOrWhiteSpace(language) && IsoLanguage.Find(language) != IsoLanguage.Unknown;
    }

    /// <summary>
    /// Returns the priority index for a language based on its position in AllowedLanguages.
    /// Lower = higher priority. Handles the Original Language sentinel and variant
    /// matching: an exact entry wins over a base entry covering the variant,
    /// regardless of list position, mirroring FindMatchingPreference.
    /// Returns int.MaxValue if not found (sorts to end).
    /// </summary>
    private static int GetLanguagePriority(string trackLanguage, TrackSettings s, string? originalLanguage)
    {
        var exact = int.MaxValue;
        var fallback = int.MaxValue;
        var lang = IsoLanguage.Find(trackLanguage);

        for (var i = 0; i < s.AllowedLanguages.Count; i++)
        {
            var pref = s.AllowedLanguages[i];
            if (pref.Name == trackLanguage)
            {
                exact = Math.Min(exact, i);
            }
            else if (pref.IsOriginalLanguagePlaceholder
                         ? SameBaseLanguage(trackLanguage, originalLanguage) || !IsKnownLanguage(originalLanguage)
                         : IsoLanguage.Find(pref.Name).Includes(lang))
            {
                fallback = Math.Min(fallback, i);
            }
        }

        return exact != int.MaxValue ? exact : fallback;
    }

    public static bool IsAllowed(this IMediaTrack track, IEnumerable<IMediaTrack> allowedTracks)
    {
        return allowedTracks.Any(t => t.Index == track.Index);
    }

    /// <summary>
    /// Whether an undetermined track should be resolved to the original language.
    /// Checks: setting enabled, language code is "und", single track of type, original
    /// language resolvable. A track whose name already resolved a language at scan
    /// time ("VFQ" → French (Canada)) keeps its und code but is not undetermined.
    /// An explicit "Undetermined" in the allowed list wins over the assumption: the
    /// filter keeps the track as undetermined, so the write must leave it that way
    /// or the next conversion removes it under a language the profile never allowed.
    /// </summary>
    public static bool ShouldResolveUndetermined(this IMediaTrack track, TrackSettings? settings,
        int totalTracksOfType, string? originalLanguage)
    {
        var named = IsoLanguage.Find(track.LanguageName);
        return settings is { AssumeUndeterminedIsOriginal: true }
               && !settings.AllowedLanguages.Any(x => x.Name == IsoLanguage.UndeterminedName)
               && track.LanguageCode == "und"
               && (named == IsoLanguage.Unknown || named.Name == IsoLanguage.UndeterminedName)
               && totalTracksOfType == 1
               && !string.IsNullOrEmpty(originalLanguage)
               && IsoLanguage.Find(originalLanguage) != IsoLanguage.Unknown;
    }

    // Commentary, audio description and forced subtitles: tracks that go with the film rather than being it.
    private static bool IsExtra(IMediaTrack track)
    {
        return track.IsCommentary
               || track.IsVisualImpaired
               || (track.Type == MediaTrackType.Subtitles && track.IsForced);
    }

    // No language on the track at all, or "und".
    private static bool IsUnlabeled(IMediaTrack track)
    {
        return track.LanguageName is IsoLanguage.UnknownName or IsoLanguage.UndeterminedName;
    }

    // Track property helpers — work on any IMediaTrack

    public static string FormatChannelLayout(int channels)
    {
        return channels switch
        {
            1 => "1.0",
            2 => "2.0",
            6 => "5.1",
            8 => "7.1",
            _ => $"{channels}ch"
        };
    }

    // Stored as the enum name since the codec migration; older rows still hold the raw tool string.
    public static AudioCodec GetAudioCodec(this IMediaTrack track)
    {
        return Enum.TryParse<AudioCodec>(track.Codec, out var codec)
            ? codec
            : AudioCodecExtensions.ParseAudioCodec(track.Codec);
    }

    public static SubtitleCodec GetSubtitleCodec(this IMediaTrack track)
    {
        return Enum.TryParse<SubtitleCodec>(track.Codec, out var codec)
            ? codec
            : SubtitleCodecExtensions.ParseSubtitleCodec(track.Codec);
    }

    // "TrueHD Atmos", "E-AC-3 Atmos", "DTS:X"
    public static string FormatCodec(this IMediaTrack track)
    {
        return track.AudioFeature switch
        {
            AudioFeature.Atmos => $"{track.Codec.FormatCodec()} Atmos",
            AudioFeature.DtsX => "DTS:X",
            _ => track.Codec.FormatCodec()
        };
    }

    public static string? GetChannelLayout(this IMediaTrack track)
    {
        if (track.Type != MediaTrackType.Audio || track.AudioChannels <= 0)
        {
            return null;
        }

        return FormatChannelLayout(track.AudioChannels);
    }

    public static string GetDisplayLanguage(this IMediaTrack track)
    {
        return !string.IsNullOrEmpty(track.LanguageName) ? track.LanguageName : track.LanguageCode;
    }

    // Metadata checking

    public static bool CheckHasNonStandardMetadata(this MediaFile file, Profile? profile,
        ConversionPlan? prebuiltTarget = null)
    {
        if (profile == null)
        {
            return false;
        }

        var target = prebuiltTarget ?? file.BuildTargetFromProfile(profile);
        var originals = file.Snapshot.Tracks.ToDictionary(t => t.Index);

        if (target.Title != null && !string.Equals(target.Title, file.Snapshot.Title ?? "", StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var preview in target.Tracks)
        {
            if (originals.TryGetValue(preview.Index, out var original) &&
                HasMetadataChanges(original, preview))
            {
                return true;
            }
        }

        if (IsReordered(target.Tracks.Where(t => t.Type == MediaTrackType.Audio).ToList()))
        {
            return true;
        }

        if (IsReordered(target.Tracks.Where(t => t.Type == MediaTrackType.Subtitles && t.SourcePath == null).ToList()))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// What CheckHasNonStandardMetadata would change, one entry per field
    /// ("a#1 original flag: no -> yes"), for the diagnostics export.
    /// </summary>
    public static List<string> DescribeMetadataChanges(this MediaFile file, Profile? profile)
    {
        var changes = new List<string>();
        if (profile == null)
        {
            return changes;
        }

        var target = file.BuildTargetFromProfile(profile);
        var originals = file.Snapshot.Tracks.ToDictionary(t => t.Index);
        if (target.Title != null && !string.Equals(target.Title, file.Snapshot.Title ?? "", StringComparison.Ordinal))
        {
            changes.Add($"file title: \"{file.Snapshot.Title}\" -> \"{target.Title}\"");
        }

        static string YesNo(bool value) => value ? "yes" : "no";
        foreach (var t in target.Tracks)
        {
            if (!originals.TryGetValue(t.Index, out var o))
            {
                continue;
            }

            var id = $"{t.Type.ToString()[0].ToString().ToLowerInvariant()}#{t.Index}";
            void Flag(string what, bool? want, bool have)
            {
                if (want is { } w && w != have)
                {
                    changes.Add($"{id} {what}: {YesNo(have)} -> {YesNo(w)}");
                }
            }

            if (t.Name != null && !string.Equals(t.Name, o.Name ?? "", StringComparison.Ordinal))
            {
                changes.Add($"{id} name: \"{o.Name}\" -> \"{t.Name}\"");
            }

            if (t.LanguageCode != null && !string.Equals(t.LanguageCode, o.LanguageCode, StringComparison.Ordinal))
            {
                changes.Add($"{id} language: {o.LanguageCode} -> {t.LanguageCode}");
            }

            Flag("default", t.IsDefault, o.IsDefault);
            Flag("forced", t.IsForced, o.IsForced);
            Flag("SDH", t.IsHearingImpaired, o.IsHearingImpaired);
            Flag("audio description", t.IsVisualImpaired, o.IsVisualImpaired);
            Flag("commentary", t.IsCommentary, o.IsCommentary);
            Flag("original", t.IsOriginal, o.IsOriginal);
            Flag("dub", t.IsDub, o.IsDub);
        }

        if (IsReordered(target.Tracks.Where(t => t.Type == MediaTrackType.Audio).ToList()))
        {
            changes.Add("audio order");
        }

        if (IsReordered(target.Tracks.Where(t => t.Type == MediaTrackType.Subtitles).ToList()))
        {
            changes.Add("subtitle order");
        }

        return changes;
    }

    private static bool HasMetadataChanges(IMediaTrack original, TrackPlan target)
    {
        if (target.Name != null && !string.Equals(target.Name, original.Name ?? "", StringComparison.Ordinal))
        {
            return true;
        }

        if (target.LanguageCode != null && !string.Equals(target.LanguageCode, original.LanguageCode, StringComparison.Ordinal))
        {
            return true;
        }

        if (target.IsDefault is { } isDefault && isDefault != original.IsDefault)
        {
            return true;
        }

        if (target.IsForced is { } isForced && isForced != original.IsForced)
        {
            return true;
        }

        if (target.IsHearingImpaired is { } isHi && isHi != original.IsHearingImpaired)
        {
            return true;
        }

        if (target.IsVisualImpaired is { } isVi && isVi != original.IsVisualImpaired)
        {
            return true;
        }

        if (target.IsCommentary is { } isComm && isComm != original.IsCommentary)
        {
            return true;
        }

        if (target.IsOriginal is { } isOrig && isOrig != original.IsOriginal)
        {
            return true;
        }

        if (target.IsDub is { } isDub && isDub != original.IsDub)
        {
            return true;
        }

        return false;
    }

    private static bool IsReordered(List<TrackPlan> tracks)
    {
        for (var i = 1; i < tracks.Count; i++)
        {
            if (tracks[i].Index < tracks[i - 1].Index)
            {
                return true;
            }
        }

        return false;
    }

    private static void ApplyProfileMutations(List<TrackSnapshot> snapshots, Profile profile,
        int totalAudioTracks, int totalSubtitleTracks, string? originalLanguage, bool standardizeNames = true)
    {
        foreach (var snapshot in snapshots)
        {
            if (snapshot.Type == MediaTrackType.Video)
            {
                if (profile.ClearVideoTrackNames)
                {
                    snapshot.Name = null;
                }

                continue;
            }

            var settings = snapshot.Type == MediaTrackType.Audio
                ? profile.AudioSettings
                : profile.SubtitleSettings;

            var totalTracksOfType = snapshot.Type == MediaTrackType.Audio ? totalAudioTracks : totalSubtitleTracks;
            snapshot.ApplyTrackMutations(settings, totalTracksOfType, originalLanguage, standardizeNames);
        }

        ReassignPreviewDefaultFlags(snapshots, profile.AudioSettings, MediaTrackType.Audio, originalLanguage);
        ReassignPreviewDefaultFlags(snapshots, profile.SubtitleSettings, MediaTrackType.Subtitles, originalLanguage);
    }

    // Mutation methods — TrackSnapshot only (used at conversion time on snapshot copies)

    /// <summary>
    /// Applies profile-driven mutations to a track snapshot: flag correction from track name,
    /// undetermined language resolution, and optionally track name standardization.
    /// </summary>
    public static void ApplyTrackMutations(this TrackSnapshot track, TrackSettings? settings,
        int totalTracksOfType, string? originalLanguage, bool standardizeNames = true)
    {
        track.CorrectFlagsFromTrackName();
        track.ApplyProfileState(settings, totalTracksOfType, originalLanguage, standardizeNames);
    }

    /// <summary>
    /// The profile's view of a track once its flags are settled: undetermined
    /// language resolution, the original-language flag and the standardized name.
    /// Split out because a track being edited by hand already has the flags its
    /// owner wants, and re-reading them off the name it is about to lose would
    /// just put the old ones back.
    /// </summary>
    private static void ApplyProfileState(this TrackSnapshot track, TrackSettings? settings,
        int totalTracksOfType, string? originalLanguage, bool standardizeNames)
    {
        if (track.ShouldResolveUndetermined(settings, totalTracksOfType, originalLanguage))
        {
            var iso = IsoLanguage.Find(originalLanguage!);
            track.LanguageName = originalLanguage!;
            track.LanguageCode = iso.WriteCode!;
        }

        // Audio: FlagOriginal follows the arr-synced OriginalLanguage. Subs
        // left alone - "original-language subtitle" usually means SDH/CC,
        // which is semantically different.
        if (track.Type == MediaTrackType.Audio && !string.IsNullOrEmpty(originalLanguage))
        {
            track.IsOriginal = SameBaseLanguage(track.LanguageName, originalLanguage);
        }

        if (standardizeNames && settings is { StandardizeTrackNames: true })
        {
            // Standardizing overwrites the name that carries a detected variant
            // marker ("VFQ") - the only evidence of the variant when the file is
            // tagged with the base code. Persist it in the language tag as part
            // of the same rewrite; containers that cannot hold a BCP 47 tag put
            // it back into the name in TargetResolver.
            var named = IsoLanguage.Find(track.LanguageName);
            if (named.IetfTag is { } ietf && IsoLanguage.Find(track.LanguageCode).Equals(named.Base))
            {
                track.LanguageCode = ietf;
            }

            var template = settings.ResolveTemplate(track);
            track.Name = track.ApplyTrackNameTemplate(template);
        }
    }

    /// <summary>
    /// Applies a metadata edit to a track and keeps its name in step. The name is
    /// a carrier, not decoration, and an edit that leaves it behind is read
    /// straight back on the next scan. A name the user typed themselves is only
    /// corrected for what the container cannot hold on its own.
    /// </summary>
    public static void ApplyTrackEdit(this TrackSnapshot track, MediaFile file, Profile? profile,
        IEnumerable<TrackSnapshot> siblings, Action<TrackSnapshot> edit)
    {
        var settings = profile == null ? null : SettingsFor(track.Type, profile);
        var family = file.Snapshot.ContainerType.ToContainerFamily();
        var totalOfType = siblings.Count(t => t.Type == track.Type);

        var standardized = StandardizedName(track, settings, family, totalOfType, file.OriginalLanguage);
        var wasStandardized = standardized != null
                              && string.Equals(track.Name ?? "", standardized, StringComparison.Ordinal);
        var language = track.LanguageName;
        var isDub = track.IsDub;

        edit(track);

        var name = track.Name;
        if (wasStandardized)
        {
            name = StandardizedName(track, settings, family, totalOfType, file.OriginalLanguage);
        }
        else
        {
            if (!string.Equals(track.LanguageName, language, StringComparison.Ordinal))
            {
                // A marker for the old language has to go whatever the container,
                // since the scan reads it as a second source and it would override
                // the new tag. Writing the new marker in is only needed where the
                // tag cannot say it: MP4 packs a plain ISO code, and even Matroska
                // has nothing for a variant that shares its base's code.
                var picked = IsoLanguage.Find(track.LanguageName);
                var tagSaysIt = family == ContainerFamily.Matroska
                                && !string.Equals(picked.WriteCode, picked.Base.WriteCode, StringComparison.Ordinal);
                name = tagSaysIt
                    ? LanguageVariants.StripContradictions(name, picked)
                    : LanguageVariants.EncodeInName(name, picked);
            }

            if (family == ContainerFamily.Matroska && track.IsDub != isDub)
            {
                name = TrackNameFlags.EncodeDubInName(name, track.IsDub);
            }
        }

        // "" rather than null: an emptied name is an explicit clear, not "no opinion".
        if (!string.Equals(name ?? "", track.Name ?? "", StringComparison.Ordinal))
        {
            track.Name = name ?? "";
        }
    }

    // The name the profile's standardization would give this track, or null when
    // it doesn't standardize this type.
    private static string? StandardizedName(TrackSnapshot track, TrackSettings? settings,
        ContainerFamily family, int totalTracksOfType, string? originalLanguage)
    {
        if (settings is not { StandardizeTrackNames: true })
        {
            return null;
        }

        var preview = track.ToSnapshot();
        preview.ApplyProfileState(settings, totalTracksOfType, originalLanguage, standardizeNames: true);
        return CarryInName(preview.Name, preview, family);
    }

    // Metadata the container cannot hold natively lives in the track name:
    // Matroska has no FlagDub element, and only Matroska holds a BCP 47 tag.
    private static string? CarryInName(string? name, TrackSnapshot track, ContainerFamily family)
    {
        return family == ContainerFamily.Matroska
            ? TrackNameFlags.EncodeDubInName(name, track.IsDub)
            : LanguageVariants.EncodeInName(name, IsoLanguage.Find(track.LanguageName));
    }

    public static void CorrectFlagsFromTrackName(this TrackSnapshot track)
    {
        if (string.IsNullOrEmpty(track.Name))
        {
            return;
        }

        if (!track.IsHearingImpaired)
        {
            track.IsHearingImpaired = TrackNameFlags.ContainsHearingImpaired(track.Name);
        }

        if (!track.IsForced)
        {
            track.IsForced = TrackNameFlags.ContainsForced(track.Name);
        }

        if (!track.IsVisualImpaired)
        {
            track.IsVisualImpaired = TrackNameFlags.ContainsVisualImpaired(track.Name);
        }

        if (!track.IsDub)
        {
            track.IsDub = TrackNameFlags.ContainsDub(track.Name);
        }
    }

    public static string? ApplyTrackNameTemplate(this IMediaTrack track, string template)
    {
        if (template.Length == 0)
        {
            return null;
        }

        var name = track.Name ?? "";
        if (name.Length > 0 && WroteName(track, template, name))
        {
            return name;
        }

        var result = FillTemplate(track, template, name);
        return string.IsNullOrWhiteSpace(result) ? null : result;
    }

    // {trackname} takes the name the track has now, so a name this template wrote must not go through it again.
    private static bool WroteName(IMediaTrack track, string template, string name)
    {
        const string marker = "\u0001";
        if (!template.Contains("{trackname}", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (name == FillTemplate(track, template, ""))
        {
            return true;
        }

        // Whatever sits in the token's place has to be the same text each time the token is used.
        var around = FillTemplate(track, template, marker).Split(marker).Select(Regex.Escape).ToArray();
        return Regex.IsMatch(name, "^" + around[0] + "(.*)" + string.Join(@"\1", around.Skip(1)) + "$");
    }

    private static string FillTemplate(IMediaTrack track, string template, string trackName)
    {
        var iso = IsoLanguage.Find(track.LanguageName);

        var result = template
            .Replace("{language}", track.LanguageName, StringComparison.OrdinalIgnoreCase)
            .Replace("{lang}", track.LanguageCode, StringComparison.OrdinalIgnoreCase)
            .Replace("{code}", ShortCode(iso, track), StringComparison.OrdinalIgnoreCase)
            .Replace("{nativelanguage}", iso.NativeName, StringComparison.OrdinalIgnoreCase)
            .Replace("{variant}", LanguageVariants.PreferredMarker(iso) ?? "", StringComparison.OrdinalIgnoreCase)
            .Replace("{codec}", track.FormatCodec(), StringComparison.OrdinalIgnoreCase)
            .Replace("{channels}", track.GetChannelLayout() ?? "", StringComparison.OrdinalIgnoreCase)
            .Replace("{trackname}", trackName, StringComparison.OrdinalIgnoreCase)
            .Replace("{hi}", track.IsHearingImpaired ? "SDH" : "", StringComparison.OrdinalIgnoreCase)
            .Replace("{forced}", track.IsForced ? "Forced" : "", StringComparison.OrdinalIgnoreCase)
            .Replace("{commentary}", track.IsCommentary ? "Commentary" : "", StringComparison.OrdinalIgnoreCase)
            .Replace("{visualimpaired}", track.IsVisualImpaired ? "AD" : "", StringComparison.OrdinalIgnoreCase)
            .Replace("{original}", track.IsOriginal ? "Original" : "", StringComparison.OrdinalIgnoreCase)
            .Replace("{dub}", track.IsDub ? "Dub" : "", StringComparison.OrdinalIgnoreCase)
            .Replace("{flags}", track.GetFlagLabels(), StringComparison.OrdinalIgnoreCase);

        // An empty token leaves its brackets or its separator behind ("English ()", "English - ").
        const string separator = @"[-|/\u00B7\u2013\u2014]";
        result = Regex.Replace(result, @"\(\s*\)|\[\s*\]", " ");
        result = Regex.Replace(result, @"\s{2,}", " ").Trim();
        result = Regex.Replace(result, $@"(?<=^|\s)({separator})(\s+{separator})+(?=\s|$)", "$1");
        result = Regex.Replace(result, $@"^({separator}\s+)+|(\s+{separator})+$|^{separator}$", "");

        return result.Trim();
    }

    // {code} favours the two-letter form (FR); languages without one fall back
    // to the three-letter code (FIL).
    private static string ShortCode(IsoLanguage iso, IMediaTrack track)
    {
        var code = !string.IsNullOrEmpty(iso.TwoLetterCode) ? iso.TwoLetterCode
            : iso.ThreeLetterCode ?? track.LanguageCode;
        return code?.ToUpperInvariant() ?? "";
    }

    private static string GetFlagLabels(this IMediaTrack track)
    {
        var labels = new List<string>();
        if (track.IsHearingImpaired)
        {
            labels.Add("SDH");
        }

        if (track.IsForced)
        {
            labels.Add("Forced");
        }

        if (track.IsCommentary)
        {
            labels.Add("Commentary");
        }

        if (track.IsVisualImpaired)
        {
            labels.Add("AD");
        }

        if (track.IsOriginal)
        {
            labels.Add("Original");
        }

        if (track.IsDub)
        {
            labels.Add("Dub");
        }

        return string.Join(", ", labels);
    }

    // Snapshot conversion

    public static TrackSnapshot ToSnapshot(this IMediaTrack track)
    {
        return EntityCompare.CopyTo<TrackSnapshot>(track);
    }

    public static List<TrackSnapshot> ToSnapshots(this IEnumerable<IMediaTrack> tracks)
    {
        return tracks.Select(t => t.ToSnapshot()).ToList();
    }

    public static MediaSnapshot ToMediaSnapshot(this MediaFile file)
    {
        return file.Snapshot;
    }

    public static MediaSnapshot ToMediaSnapshot(this MediaFile file, List<TrackSnapshot> tracks)
    {
        return new MediaSnapshot
        {
            CapturedAt = DateTime.UtcNow,
            HasChapters = file.Snapshot.HasChapters,
            HasAttachments = file.Snapshot.HasAttachments,
            Tracks = tracks
        };
    }

    // Profile-driven desired state. Runs profile mutations (flag correction
    // from title, und-resolution, name standardization, default flag
    // reassignment, IsOriginal auto-set) then resolves container quirks so
    // the returned ConversionPlan is ready for the planner and the UI.
    public static ConversionPlan BuildTargetFromProfile(this MediaFile file, Profile? profile)
    {
        if (profile == null)
        {
            return file.ToTargetSnapshotFromSource();
        }

        var allowed = GetAllowedTracks(file, profile).ToSnapshots();
        // An untagged subtitle counts as alone when it is the file's only one, or the only one left in it.
        var alone = file.Snapshot.Tracks.GetSubtitleTracks().Count == 1;
        int SubtitlesLeft() => alone ? 1 : allowed.Count(t => t.Type == MediaTrackType.Subtitles);
        var deletions = new List<SubtitleFileDeletion>();
        var extracted = file.SubtitleLocationFor(profile) == SubtitleLocation.NextToFile
            ? file.ExtractSubtitles(profile.SubtitleSettings, allowed, SubtitlesLeft(), deletions)
            : [];
        allowed.RemoveAll(t => extracted.Any(e => e.Index == t.Index));
        var sidecarByIndex = file.Sidecars().ToDictionary(f => f.Index);

        ApplyProfileMutations(allowed, profile,
            allowed.Count(t => t.Type == MediaTrackType.Audio),
            SubtitlesLeft(),
            file.OriginalLanguage);

        var target = new ConversionPlan
        {
            TrimToVideoLength = profile.TrimToVideoLength,
            Title = profile.ClearFileTitle ? "" : null,
            HasChapters = profile.RemoveChapters ? false : (bool?)null,
            ExtractedSubtitles = extracted,
            SubtitleDeletions = deletions,
            Tracks = allowed.Select(t =>
            {
                var settings = SettingsFor(t.Type, profile);
                var nameLocked = settings is { StandardizeTrackNames: true }
                                 && settings.TryGetMatchingOverride(t, out _);
                var tt = t.ToTargetTrack(nameLocked);
                if (sidecarByIndex.TryGetValue(t.Index, out var sidecar))
                {
                    tt.SourcePath = sidecar.FullPath(file.Path);
                    if (profile.SubtitleSettings.DeleteMovedSubtitleFiles)
                    {
                        deletions.Add(sidecar.ToDeletion(file.Path));
                    }
                }

                // ClearVideoTrackNames means "strip the title". ApplyProfileMutations
                // sets Name=null on the snapshot which would map to plan Name=null
                // ("no opinion"). Switch to "" so the diff carries an explicit clear.
                if (t.Type == MediaTrackType.Video && profile.ClearVideoTrackNames)
                {
                    tt.Name = "";
                }

                // Same trap for audio/subs: a template resolving to nothing means "clear".
                if (settings is { StandardizeTrackNames: true } && tt.Name == null)
                {
                    tt.Name = "";
                }

                return tt;
            }).ToList()
        };

        TargetResolver.ResolveForContainer(target, file.ToMediaSnapshot());
        return target;
    }

    // Custom-conversion desired state. User input is authoritative. The UI's
    // ToggleDub syncs titles eagerly; the resolver pass here is a safety net
    // (NameLocked=true keeps it hands-off titles but still nulls IsDub on
    // Matroska so converters never see a flag they cannot express).
    public static ConversionPlan BuildTargetFromCustom(this MediaFile file, IEnumerable<TrackSnapshot> userEditedTracks,
        IReadOnlySet<int>? extract = null, bool deleteMovedFiles = false, bool keepRegion = false)
    {
        var tracks = userEditedTracks.ToList();
        var sidecarByIndex = file.Sidecars().ToDictionary(f => f.Index);
        var deletions = new List<SubtitleFileDeletion>();
        var extracted = extract == null
            ? []
            : file.ExtractSubtitles(
                new TrackSettings { DeleteMovedSubtitleFiles = deleteMovedFiles, KeepRegionInSubtitleFileNames = keepRegion },
                tracks.Where(t => extract.Contains(t.Index)).ToList(), 0, deletions);
        tracks.RemoveAll(t => extracted.Any(e => e.Index == t.Index));

        var target = new ConversionPlan
        {
            ExtractedSubtitles = extracted,
            SubtitleDeletions = deletions,
            Tracks = tracks.Select(t =>
            {
                var plan = t.ToTargetTrack(true);
                // UI may have edited LanguageName without syncing LanguageCode; re-resolve,
                // but leave an equivalent code alone (deu must not become ger). The base
                // code under a name-refined variant is equivalent too: a "VFQ"-named fre
                // track displays as French (Canada) without the file saying so, and
                // upgrading the file's tag is not this safety net's call.
                var iso = IsoLanguage.Find(t.LanguageName);
                var coded = IsoLanguage.Find(t.LanguageCode);
                if (iso != IsoLanguage.Unknown && iso.WriteCode is { } code
                    && coded != iso && !(iso.IsVariant && coded.Equals(iso.Base)))
                {
                    plan.LanguageCode = code;
                }

                if (sidecarByIndex.TryGetValue(t.Index, out var sidecar))
                {
                    plan.SourcePath = sidecar.FullPath(file.Path);
                    if (deleteMovedFiles)
                    {
                        deletions.Add(sidecar.ToDeletion(file.Path));
                    }
                }

                return plan;
            }).ToList()
        };

        TargetResolver.ResolveForContainer(target, file.ToMediaSnapshot());
        return target;
    }

    // Names a file for each text subtitle with a known language. A taken name is replaced or numbered.
    private static List<SubtitleExtraction> ExtractSubtitles(this MediaFile file, TrackSettings? settings,
        List<TrackSnapshot> tracks, int subtitleCount, List<SubtitleFileDeletion> deletions)
    {
        var existing = file.Sidecars().ToList();
        var taken = existing.Select(f => f.FileName(file.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new List<SubtitleExtraction>();
        var own = tracks.Where(t => t.Type == MediaTrackType.Subtitles && t.Index < SubtitleFile.FirstIndex).ToList();
        var keepRegion = settings is { KeepRegionInSubtitleFileNames: true };
        foreach (var track in own)
        {
            Extract(track, subtitleCount);
        }

        // An untagged track left on its own takes the original language, so it has a name after all.
        var left = own.Where(t => result.All(e => e.Index != t.Index)).ToList();
        if (left.Count == 1 && subtitleCount - result.Count == 1)
        {
            Extract(left[0], 1);
        }

        return result;

        void Extract(TrackSnapshot track, int staying)
        {
            var extension = SubtitleSidecars.ExtensionFor(track.GetSubtitleCodec());
            var language = track.ShouldResolveUndetermined(settings, staying, file.OriginalLanguage)
                ? IsoLanguage.Find(file.OriginalLanguage)
                : IsoLanguage.Find(track.LanguageName);
            if (extension == null || language == IsoLanguage.Unknown || language.Name == IsoLanguage.UndeterminedName)
            {
                return;
            }

            var name = SubtitleSidecars.FileNameFor(file.Path, language, track.IsHearingImpaired, track.IsForced, 0, extension, keepRegion);
            var replaced = settings is { DeleteMovedSubtitleFiles: true }
                ? existing.FirstOrDefault(f => f.HasNameOf(keepRegion ? language : language.Base, track.IsForced, track.IsHearingImpaired, extension))
                : null;
            if (replaced != null)
            {
                deletions.Add(replaced.ToDeletion(file.Path));
                existing.Remove(replaced);
                taken.Remove(replaced.FileName(file.Path));
            }

            for (var n = 1; taken.Contains(name); n++)
            {
                name = SubtitleSidecars.FileNameFor(file.Path, language, track.IsHearingImpaired, track.IsForced, n, extension, keepRegion);
            }

            taken.Add(name);
            result.Add(new SubtitleExtraction { Index = track.Index, FileName = name });
        }
    }

    // Pass-through target when no profile applies: every track's current
    // state is the desired state. NameLocked so the resolver leaves titles alone.
    public static ConversionPlan ToTargetSnapshotFromSource(this MediaFile file)
    {
        var target = new ConversionPlan
        {
            Tracks = file.Snapshot.Tracks.Select(t => t.ToTargetTrack(true)).ToList()
        };

        TargetResolver.ResolveForContainer(target, file.ToMediaSnapshot());
        return target;
    }

    private static TrackSettings? SettingsFor(MediaTrackType type, Profile profile)
    {
        return type switch
        {
            MediaTrackType.Audio => profile.AudioSettings,
            MediaTrackType.Subtitles => profile.SubtitleSettings,
            _ => null
        };
    }

    // Conversion output building

    /// <summary>
    /// Assigns default track flags based on the configured strategy.
    /// DontChange: no-op, preserve original flags.
    /// SpecCompliant: commentary/HI/VI/dub = not default, everything else = default.
    /// ForceFirstLanguage: only the first track matching the highest-priority language = default.
    /// </summary>
    private static void ReassignPreviewDefaultFlags(List<TrackSnapshot> previews, TrackSettings? settings,
        MediaTrackType trackType, string? originalLanguage)
    {
        if (settings == null || settings.DefaultStrategy == DefaultTrackStrategy.DontChange)
        {
            return;
        }

        var tracksOfType = previews.Where(t => t.Type == trackType).ToList();

        if (settings.DefaultStrategy == DefaultTrackStrategy.ForceFirstLanguage && settings.AllowedLanguages.Count > 0)
        {
            // Find the first track of the highest-priority language. Works regardless of track order.
            // Supplementary tracks (commentary/forced/HI/AD/dub) are skipped - they shouldn't win
            // the default flag even when they happen to be the first track at the top priority.
            // If no eligible tracks remain, preserve original flags (don't remove all defaults).
            TrackSnapshot? bestTrack = null;
            var bestPriority = int.MaxValue;
            foreach (var track in tracksOfType)
            {
                if (IsSupplementary(track))
                {
                    continue;
                }

                var priority = GetLanguagePriority(track.LanguageName, settings, originalLanguage);
                if (priority < bestPriority)
                {
                    bestPriority = priority;
                    bestTrack = track;
                }
            }

            if (bestTrack != null)
            {
                foreach (var track in tracksOfType)
                {
                    track.IsDefault = ReferenceEquals(track, bestTrack);
                }
            }
        }
        else if (settings.DefaultStrategy == DefaultTrackStrategy.SpecCompliant)
        {
            foreach (var track in tracksOfType)
            {
                track.IsDefault = !IsSupplementary(track);
            }
        }
    }

    // A track is "supplementary" when it shouldn't win the default flag even
    // if it matches the user's language preferences: commentary, accessibility
    // (HI / AD), forced overlays, and dub alternatives. Forced subs in
    // particular auto-show for untranslated dialogue and pair with a full sub
    // that should be the actual default.
    private static bool IsSupplementary(IMediaTrack track)
    {
        return track.IsCommentary || IsImpaired(track) || track.IsDub || track.IsForced;
    }

    // The two "Remove SDH / Accessibility" covers: SDH captions and audio description.
    private static bool IsImpaired(IMediaTrack track)
    {
        return track.IsHearingImpaired || track.IsVisualImpaired;
    }

    // Helpers

    public static MediaTrackType ToMediaTrackType(this string type)
    {
        return type switch
        {
            MkvMerge.VideoTrack => MediaTrackType.Video,
            MkvMerge.AudioTrack => MediaTrackType.Audio,
            MkvMerge.SubtitlesTrack => MediaTrackType.Subtitles,
            _ => MediaTrackType.Unknown
        };
    }

    public static string ToMkvMergeType(this MediaTrackType type)
    {
        return type switch
        {
            MediaTrackType.Video => MkvMerge.VideoTrack,
            MediaTrackType.Audio => MkvMerge.AudioTrack,
            MediaTrackType.Subtitles => MkvMerge.SubtitlesTrack,
            _ => ""
        };
    }
}
