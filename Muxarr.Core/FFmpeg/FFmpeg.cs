using System.Diagnostics;
using System.Globalization;
using System.Text;
using Muxarr.Core.Models;
using Muxarr.Core.Utilities;

namespace Muxarr.Core.FFmpeg;

// Stream-copy converter for non-Matroska containers. Reads a pre-resolved
// ConversionPlan; emits -map for selection/order and per-track -metadata /
// -disposition for target state. -c copy keeps every stream byte-identical.
public static class FFmpeg
{
    internal const string FfmpegExecutable = "ffmpeg";
    internal const string FfprobeExecutable = "ffprobe";

    public static bool IsSuccess(ProcessResult result)
    {
        return result.ExitCode == 0;
    }

    public static async Task<ProcessJsonResult<FFprobeResult>> GetStreamInfo(string file)
    {
        var result = await ProcessExecutor.ExecuteProcessAsync(
            FfprobeExecutable,
            $"-v error -print_format json -show_streams -show_chapters -show_format \"{file}\"",
            TimeSpan.FromSeconds(30));

        var json = new ProcessJsonResult<FFprobeResult>(result);

        if (!IsSuccess(result) || string.IsNullOrEmpty(result.Output))
        {
            return json;
        }

        try
        {
            json.Result = JsonHelper.Deserialize<FFprobeResult>(result.Output);
        }
        catch (Exception e)
        {
            result.Error = e.ToString();
        }

        return json;
    }

    // Seeks into the tail and reads to EOF, so a file carrying no DURATION tags
    // still yields real lengths. A packet cap measured short, and slower.
    public static async Task<(Dictionary<int, long>? Ends, string? Error)> MeasureTrackEndsMs(
        string file, long containerDurationMs, IReadOnlyCollection<int>? mustFindIndexes = null)
    {
        const long windowMs = 120_000;
        if (containerDurationMs <= 0)
        {
            // Without a duration there is no tail to seek to, and reading from 0
            // would dump every packet in the file.
            return (null, "the source reports no duration");
        }

        // A runaway track can end minutes past everything else, so walk the
        // window backwards until every wanted track produced a packet.
        var ends = new Dictionary<int, long>();
        var fromMs = Math.Max(0, containerDurationMs - windowMs);
        var toMs = containerDurationMs + windowMs;
        var lookbackMs = windowMs;

        while (true)
        {
            var error = await ReadPacketEnds(file, fromMs, toMs, ends);
            if (error != null)
            {
                // A partial result is still a yardstick for the tracks it reached.
                return ends.Count == 0 ? (null, error) : (ends, null);
            }

            if (fromMs == 0 || mustFindIndexes == null || mustFindIndexes.All(ends.ContainsKey))
            {
                return (ends, null);
            }

            lookbackMs *= 4;
            toMs = fromMs;
            fromMs = Math.Max(0, containerDurationMs - lookbackMs);
        }
    }

    private static async Task<string?> ReadPacketEnds(string file, long fromMs, long toMs,
        Dictionary<int, long> ends)
    {
        var from = (fromMs / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
        var span = ((toMs - fromMs) / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);

        var result = await ProcessExecutor.ExecuteProcessAsync(
            FfprobeExecutable,
            $"-v error -read_intervals \"{from}%+{span}\" " +
            $"-show_entries packet=stream_index,pts_time,duration_time -of csv=p=0 \"{file}\"",
            TimeSpan.FromSeconds(60));

        if (!IsSuccess(result) || string.IsNullOrEmpty(result.Output))
        {
            return $"ffprobe exit {result.ExitCode}: {result.Error?.Trim()}";
        }

        foreach (var line in result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Trim().Split(',');
            if (parts.Length < 2
                || !int.TryParse(parts[0], out var index)
                || !double.TryParse(parts[1], NumberStyles.Any, CultureInfo.InvariantCulture, out var pts))
            {
                continue;
            }

            // A subtitle packet is timed at the cue start, so without its duration
            // a trailing subtitle looks like it ends far too early.
            var length = parts.Length > 2
                         && double.TryParse(parts[2], NumberStyles.Any, CultureInfo.InvariantCulture, out var d)
                ? d
                : 0;

            var ms = (long)((pts + length) * 1000);
            if (ms > ends.GetValueOrDefault(index))
            {
                ends[index] = ms;
            }
        }

        return null;
    }

    public static async Task<ProcessResult> Remux(string input, string output, ConversionPlan delta,
        long sourceDurationMs = 0, Action<string, int>? onProgress = null, TimeSpan? timeout = null,
        long? trimToMs = null)
    {
        if (string.IsNullOrEmpty(input))
        {
            throw new ArgumentException("Input path is required.", nameof(input));
        }

        if (string.IsNullOrEmpty(output))
        {
            throw new ArgumentException("Output path is required.", nameof(output));
        }

        if (string.Equals(input, output, StringComparison.Ordinal))
        {
            throw new ArgumentException("Output path must differ from input path.", nameof(output));
        }

        if (delta.Tracks.Count == 0)
        {
            throw new ArgumentException("At least one track is required.", nameof(delta));
        }

        var info = await GetStreamInfo(input);
        if (info.Result == null)
        {
            throw new Exception($"Could not read the streams of {input}: {info.Error?.Trim()}");
        }

        var muxerFormat = GetMp4MuxerFormat(input);
        var pictures = muxerFormat == "mp4" ? GetAttachedPictures(info.Result) : [];
        var colour = delta.Tracks.Any(t =>
            info.Result.Streams.FirstOrDefault(s => s.Index == t.Index) is { CodecType: "video", HasColourDescription: true });
        var args = BuildRemuxArguments(input, output, delta, muxerFormat, trimToMs, pictures,
            GetTrackNames(info.Result), colour);

        // A trimmed output stops at the cut, so that is what progress runs to.
        return await ExecuteAsync(args, trimToMs ?? sourceDurationMs, onProgress, timeout);
    }

    // Cover art: video streams with the attached_pic disposition. They are not tracks, so the
    // plan never lists them. Chapter thumbnails carry it too, but come out of the muxer as a video track.
    private static List<int> GetAttachedPictures(FFprobeResult info)
    {
        return info.Streams
            .Where(s => s.CodecType == "video" && s.Disposition is { AttachedPic: 1, TimedThumbnails: 0 })
            .Select(s => s.Index)
            .ToList();
    }

    // ffmpeg reads a track name as the "name" tag but only writes "title", so a copy drops it.
    private static Dictionary<int, string> GetTrackNames(FFprobeResult info)
    {
        return info.Streams
            .Where(s => !string.IsNullOrEmpty(s.Tags?.GetValueOrDefault("name")))
            .ToDictionary(s => s.Index, s => s.Tags!["name"]);
    }

    internal static string GetMp4MuxerFormat(string path)
    {
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".mov" => "mov",
            _ => "mp4"
        };
    }

    // Walks top-level atoms; true if moov precedes mdat (progressive layout).
    public static bool IsFaststartLayout(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            var header = new byte[8];
            while (fs.Position <= fs.Length - 8)
            {
                if (fs.Read(header, 0, 8) < 8)
                {
                    return false;
                }

                var size = ((long)header[0] << 24) | ((long)header[1] << 16) | ((long)header[2] << 8) | header[3];
                var type = Encoding.ASCII.GetString(header, 4, 4);

                if (type == "moov")
                {
                    return true;
                }

                if (type == "mdat")
                {
                    return false;
                }

                long advance;
                if (size == 1)
                {
                    var ext = new byte[8];
                    if (fs.Read(ext, 0, 8) < 8)
                    {
                        return false;
                    }

                    long extSize = 0;
                    for (var i = 0; i < 8; i++)
                    {
                        extSize = (extSize << 8) | ext[i];
                    }

                    advance = extSize - 16;
                }
                else if (size == 0)
                {
                    return false;
                }
                else
                {
                    advance = size - 8;
                }

                if (advance <= 0 || fs.Position + advance > fs.Length)
                {
                    return false;
                }

                fs.Seek(advance, SeekOrigin.Current);
            }
        }
        catch
        {
            /* IO error */
        }

        return false;
    }

    public static string BuildRemuxArguments(string input, string output, ConversionPlan delta,
        string muxerFormat = "mp4", long? trimToMs = null, IReadOnlyList<int>? attachedPictures = null,
        IReadOnlyDictionary<int, string>? sourceNames = null, bool writeColour = false)
    {
        var pictures = attachedPictures ?? [];
        var tracks = delta.Tracks;
        if (tracks.Any(t => t.SourcePath != null))
        {
            throw new ArgumentException("Subtitle files can only be muxed into Matroska.", nameof(delta));
        }

        var faststart = delta.Faststart ?? false;

        var sb = new StringBuilder();
        sb.Append("-hide_banner -nostdin -nostats -loglevel info -y");
        sb.Append(" -progress pipe:1");
        sb.Append($" -i \"{input}\"");

        foreach (var track in tracks)
        {
            sb.Append($" -map 0:{track.Index}");
        }

        // After the tracks, so the tracks keep their output positions.
        foreach (var picture in pictures)
        {
            sb.Append($" -map 0:{picture}");
        }

        if (delta.HasChapters == false)
        {
            sb.Append(" -map_chapters -1");
        }

        // The mp4 muxer writes cover art only into the iTunes tag box, which +use_metadata_tags
        // replaces. A file with cover art keeps its iTunes tags instead.
        // The muxer writes the colour box only when primaries, transfer and matrix are all known, so a lone
        // PQ or HLG tag gets lost. Not always on: with nothing to go on it guesses from the frame size.
        var movflags = (pictures.Count > 0 ? "" : "+use_metadata_tags") + (faststart ? "+faststart" : "")
                       + (writeColour ? "+write_colr" : "");
        sb.Append(" -c copy -map_metadata 0");
        if (movflags.Length > 0)
        {
            sb.Append($" -movflags {movflags}");
        }

        // Never -shortest: it anchors on the shortest stream, which on a
        // subtitled file is the last cue. The ms suffix is locale-proof.
        if (trimToMs is { } cut)
        {
            sb.Append($" -t {cut}ms");
        }

        // -map_metadata 0 copies the source container title through, so an empty
        // value here is needed to actually drop it. Must come after the copy.
        if (delta.Title != null)
        {
            sb.Append($" -metadata title={FFmpegHelper.EscapeValue(delta.Title)}");
        }

        for (var outIdx = 0; outIdx < tracks.Count; outIdx++)
        {
            var track = tracks[outIdx];

            // A name the plan leaves alone still has to be passed on, or the copy loses it.
            var name = track.Name ?? sourceNames?.GetValueOrDefault(track.Index);
            if (name != null)
            {
                sb.Append($" -metadata:s:{outIdx} title={FFmpegHelper.EscapeValue(name)}");
            }

            if (track.LanguageCode != null)
            {
                sb.Append($" -metadata:s:{outIdx} language={track.LanguageCode}");
            }

            var disposition = FFmpegHelper.BuildDispositionValue(track);
            if (disposition != null)
            {
                sb.Append($" -disposition:{outIdx} {disposition}");
            }
        }

        // The mp4 muxer drops the Dolby Vision box (dvcC/dvvC) without this.
        sb.Append(" -strict unofficial");

        sb.Append($" -f {muxerFormat} \"{output}\"");

        return sb.ToString();
    }

    public static async Task<ProcessResult> ExecuteAsync(string arguments, long durationMs,
        Action<string, int>? onProgress = null, TimeSpan? timeout = null)
    {
        var lastProgress = 0;

        return await ProcessExecutor.ExecuteProcessAsync(
            FfmpegExecutable,
            arguments,
            timeout ?? TimeSpan.FromMinutes(60),
            OnOutputLine);

        void OnOutputLine(string line, bool isError)
        {
            if (!isError && line.StartsWith("out_time_us=", StringComparison.Ordinal))
            {
                var raw = line.Substring("out_time_us=".Length);
                if (long.TryParse(raw, out var outTimeUs) && durationMs > 0)
                {
                    var percent = (int)(outTimeUs / 1000 * 100 / durationMs);
                    lastProgress = Math.Clamp(percent, 0, 100);
                }
            }

            onProgress?.Invoke(line, lastProgress);
        }
    }

    public static void KillExistingProcesses()
    {
        var processes = Process.GetProcesses().Where(p =>
        {
            try
            {
                return string.Equals(p.ProcessName, FfmpegExecutable, StringComparison.CurrentCultureIgnoreCase)
                       || string.Equals(p.ProcessName, FfprobeExecutable, StringComparison.CurrentCultureIgnoreCase);
            }
            catch (Exception)
            {
                return false;
            }
        }).ToList();

        foreach (var process in processes)
        {
            try
            {
                process.Kill();
            }
            finally
            {
                process.Dispose();
            }
        }
    }
}
