using Muxarr.Core.Extensions;
using Muxarr.Core.FFmpeg;
using Muxarr.Core.Models;
using Muxarr.Data.Entities;
using Muxarr.Data.Extensions;

namespace Muxarr.Web.Services;

// Validates a converted file against what we asked the writer to produce.
// Catches container flips, track count or ordering drift, and truncation.
public static class OutputValidator
{
    // measuredEnds null means the probe could not run, so there is nothing to hold
    // the output to and the duration check is skipped rather than failed.
    public static void ValidateOrThrow(MediaFile actual, MediaFile source, ConversionPlan target,
        IReadOnlyDictionary<int, long>? measuredEnds = null)
    {
        var actualFamily = actual.Snapshot.ContainerType.ToContainerFamily();
        var sourceFamily = source.Snapshot.ContainerType.ToContainerFamily();
        if (actualFamily != sourceFamily)
        {
            throw new Exception(
                $"Output container family is {actualFamily}, expected {sourceFamily}.");
        }

        var actualTracks = actual.Snapshot.Tracks;
        if (actualTracks.Count != target.Tracks.Count)
        {
            throw new Exception(
                $"Output has {actualTracks.Count} tracks, expected {target.Tracks.Count}.");
        }

        for (var i = 0; i < target.Tracks.Count; i++)
        {
            if (actualTracks[i].Type != target.Tracks[i].Type)
            {
                throw new Exception(
                    $"Output track at position {i} is {actualTracks[i].Type}, expected {target.Tracks[i].Type}.");
            }
        }

        var expectedDuration = ExpectedDurationMs(source, target, measuredEnds);
        if (expectedDuration > 0)
        {
            var tolerance = Math.Max(500, expectedDuration / 100);
            if (actual.Snapshot.DurationMs < expectedDuration - tolerance)
            {
                throw new Exception(
                    $"Output duration {actual.Snapshot.DurationMs}ms is shorter than the expected {expectedDuration}ms " +
                    $"(tolerance {tolerance}ms). File may be truncated.");
            }
        }

        if (actual.HasScanWarning && !source.HasScanWarning)
        {
            throw new Exception(
                "ffprobe flagged the output file with a warning that was not present on the source.");
        }

        // Only set when the plan asked to change the container title (currently
        // clear only). Confirms the writer actually applied it.
        if (target.Title != null &&
            !string.Equals(actual.Snapshot.Title ?? "", target.Title, StringComparison.Ordinal))
        {
            throw new Exception(
                $"Output container title is '{actual.Snapshot.Title}', expected '{target.Title}'.");
        }

        if (target.HasChapters == false && actual.Snapshot.HasChapters)
        {
            throw new Exception("Output still has chapters; removal did not apply.");
        }
    }

    // The video is copied as it is, so what marks it as HDR or Dolby Vision has to come out as it went in.
    public static void ValidateVideoSignalling(FFprobeResult actual, FFprobeResult source, ConversionPlan target)
    {
        var output = actual.Streams.Where(s => s.CodecType == "video" && s.Disposition?.AttachedPic != 1).ToList();
        var kept = target.Tracks.Where(t => t.Type == MediaTrackType.Video).ToList();
        for (var i = 0; i < kept.Count && i < output.Count; i++)
        {
            var before = source.Streams.FirstOrDefault(s => s.Index == kept[i].Index);
            var lost = before?.HdrSignalling().Except(output[i].HdrSignalling()).ToList();
            if (lost is { Count: > 0 })
            {
                throw new Exception(
                    $"The source video has {string.Join(", ", lost)} and the output does not. Refusing to replace the original.");
            }
        }
    }

    // The ffmpeg writer's trim cut: the first kept video track's end, from the
    // same sources the validator holds the output to. Null when unknowable.
    public static long? TrimCutMs(MediaFile source, ConversionPlan target,
        IReadOnlyDictionary<int, long>? measured)
    {
        var video = source.Snapshot.Tracks
            .Where(t => t.IsAllowed(target.Tracks))
            .GetVideoTracks().OrderBy(t => t.Index).FirstOrDefault();
        var end = video == null ? 0 : DurationOf(video, measured);
        return end > 0 ? end : null;
    }

    // A container is as long as its longest track, so dropping a track that ran
    // past the rest legitimately shortens the output. Measure against the tracks
    // the plan keeps. Returns 0 to skip the check when nothing can be measured.
    private static long ExpectedDurationMs(MediaFile source, ConversionPlan target,
        IReadOnlyDictionary<int, long>? measured)
    {
        if (source.Snapshot.DurationMs <= 0)
        {
            return 0;
        }

        CheckSourceReachesItsEnd(source, measured);

        var kept = source.Snapshot.Tracks.Where(t => t.IsAllowed(target.Tracks)).ToList();

        if (target.TrimToVideoLength)
        {
            // No video means nothing to trim to, so there is no floor to demand.
            var video = kept.GetVideoTracks().OrderBy(t => t.Index).FirstOrDefault();
            return video == null ? 0 : Floor(DurationOf(video, measured), measured, "the video track");
        }

        if (kept.Count == source.Snapshot.Tracks.Count)
        {
            return source.Snapshot.DurationMs;
        }

        // A dropped track may be what set the container's length, so it is no
        // longer the yardstick; a kept track that reports one is still a floor.
        var longest = kept.Select(t => DurationOf(t, measured)).DefaultIfEmpty(0).Max();
        return Floor(longest, measured, "any kept track");
    }

    // Every track, dropped ones included, stopping well short of the container means the source itself is cut off.
    private static void CheckSourceReachesItsEnd(MediaFile source, IReadOnlyDictionary<int, long>? measured)
    {
        var tracks = source.Snapshot.Tracks;
        if (measured is not { Count: > 0 } || tracks.Any(t => t.DurationMs <= 0 && !measured.ContainsKey(t.Index)))
        {
            return;
        }

        // Packets beat a tag, and they also cover streams the snapshot leaves out.
        var unmeasured = tracks.Where(t => !measured.ContainsKey(t.Index)).Select(t => t.DurationMs);
        var end = Math.Max(measured.Values.Max(), unmeasured.DefaultIfEmpty(0).Max());
        var tolerance = Math.Max(500, source.Snapshot.DurationMs / 100);
        if (end < source.Snapshot.DurationMs - tolerance)
        {
            throw new Exception(
                $"The source reports {source.Snapshot.DurationMs}ms but its tracks stop at {end}ms. " +
                "It looks truncated or damaged, so the original is left untouched.");
        }
    }

    private static long DurationOf(TrackSnapshot track, IReadOnlyDictionary<int, long>? measured)
    {
        return track.DurationMs > 0 ? track.DurationMs
            : measured != null && measured.TryGetValue(track.Index, out var end) ? end
            : 0;
    }

    // A null measurement means the probe could not run, so there is nothing to hold
    // the output to. An empty one means it ran and found nothing, and we retired the
    // container as the yardstick, so the swap would go unchecked. Fail instead.
    private static long Floor(long durationMs, IReadOnlyDictionary<int, long>? measured, string source)
    {
        if (durationMs > 0 || measured == null)
        {
            return durationMs > 0 ? durationMs : 0;
        }

        throw new Exception(
            $"Could not establish an expected duration from {source}, so the output cannot be "
            + "checked for truncation. Refusing to replace the original.");
    }
}
