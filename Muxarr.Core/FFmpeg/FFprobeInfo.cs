using System.Text.Json;
using System.Text.Json.Serialization;

namespace Muxarr.Core.FFmpeg;

public class FFprobeResult
{
    [JsonPropertyName("streams")]
    public List<FFprobeStream> Streams { get; set; } = [];

    [JsonPropertyName("chapters")]
    public List<FFprobeChapter> Chapters { get; set; } = [];

    [JsonPropertyName("format")]
    public FFprobeFormat? Format { get; set; }
}

public class FFprobeStream
{
    [JsonPropertyName("index")]
    public int Index { get; set; }

    [JsonPropertyName("codec_type")]
    public string? CodecType { get; set; }

    [JsonPropertyName("codec_name")]
    public string? CodecName { get; set; }

    // Profile string for the codec, used to disambiguate variants that share
    // a codec name (notably DTS vs DTS-HD MA, which both come through as "dts").
    [JsonPropertyName("profile")]
    public string? Profile { get; set; }

    [JsonPropertyName("width")]
    public int? Width { get; set; }

    [JsonPropertyName("height")]
    public int? Height { get; set; }

    [JsonPropertyName("channels")]
    public int Channels { get; set; }

    [JsonPropertyName("duration")]
    public string? Duration { get; set; }

    // String to tolerate ffprobe's "N/A" for non-video streams.
    [JsonPropertyName("bits_per_raw_sample")]
    public string? BitsPerRawSample { get; set; }

    [JsonPropertyName("disposition")]
    public FFprobeDisposition? Disposition { get; set; }

    /// <summary>
    /// Per-stream metadata tags. For MP4 the track title lives here as
    /// tags.name (read from the udta.name atom). mkvmerge does not surface
    /// this field for MP4 at all.
    /// </summary>
    [JsonPropertyName("tags")]
    public Dictionary<string, string>? Tags { get; set; }

    [JsonPropertyName("color_transfer")]
    public string? ColorTransfer { get; set; }

    [JsonPropertyName("color_primaries")]
    public string? ColorPrimaries { get; set; }

    [JsonPropertyName("color_space")]
    public string? ColorSpace { get; set; }

    public bool HasColourDescription =>
        new[] { ColorTransfer, ColorPrimaries, ColorSpace }.Any(c => !string.IsNullOrEmpty(c) && c != "unknown");

    // What the container says beside the stream: the Dolby Vision record, HDR mastering data.
    [JsonPropertyName("side_data_list")]
    public List<Dictionary<string, JsonElement>>? SideData { get; set; }

    // Everything that marks this video as HDR or Dolby Vision, worded for a log line.
    public List<string> HdrSignalling()
    {
        var result = new List<string>();
        if (ColorTransfer is "smpte2084" or "arib-std-b67")
        {
            result.Add(ColorTransfer == "smpte2084" ? "HDR (PQ)" : "HDR (HLG)");
        }

        foreach (var data in SideData ?? [])
        {
            string Value(string key) => data.TryGetValue(key, out var value) ? value.ToString() : "?";

            switch (Value("side_data_type"))
            {
                case "DOVI configuration record":
                    result.Add($"Dolby Vision profile {Value("dv_profile")}.{Value("dv_bl_signal_compatibility_id")}"
                               + $" level {Value("dv_level")}"
                               + (Value("el_present_flag") == "1" ? " with enhancement layer" : "")
                               + (Value("rpu_present_flag") == "1" ? "" : " without RPU")
                               + (Value("bl_present_flag") == "1" ? "" : " without base layer"));
                    break;
                case "Mastering display metadata":
                    result.Add("HDR mastering display data");
                    break;
                case "Content light level metadata":
                    result.Add("HDR content light level data");
                    break;
            }
        }

        return result;
    }
}

public class FFprobeDisposition
{
    [JsonPropertyName("default")]
    public int Default { get; set; }

    [JsonPropertyName("forced")]
    public int Forced { get; set; }

    [JsonPropertyName("hearing_impaired")]
    public int HearingImpaired { get; set; }

    [JsonPropertyName("visual_impaired")]
    public int VisualImpaired { get; set; }

    // ffprobe splits visual-impairment signalling between visual_impaired and
    // descriptions (the latter maps to Matroska's flag_text_descriptions).
    [JsonPropertyName("descriptions")]
    public int Descriptions { get; set; }

    [JsonPropertyName("comment")]
    public int Comment { get; set; }

    [JsonPropertyName("original")]
    public int Original { get; set; }

    [JsonPropertyName("dub")]
    public int Dub { get; set; }

    // Cover art / episode thumbnails. ffprobe reports these as video streams
    // with attached_pic=1; they are not real tracks (mkvmerge exposes the MKV
    // equivalents as attachments, not tracks) and the scanner skips them.
    [JsonPropertyName("attached_pic")]
    public int AttachedPic { get; set; }

    [JsonPropertyName("timed_thumbnails")]
    public int TimedThumbnails { get; set; }
}

public class FFprobeChapter
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("time_base")]
    public string? TimeBase { get; set; }

    [JsonPropertyName("start_time")]
    public string? StartTime { get; set; }

    [JsonPropertyName("end_time")]
    public string? EndTime { get; set; }

    [JsonPropertyName("tags")]
    public Dictionary<string, string>? Tags { get; set; }
}

public class FFprobeFormat
{
    [JsonPropertyName("format_name")]
    public string? FormatName { get; set; }

    [JsonPropertyName("duration")]
    public string? Duration { get; set; }

    // Container-level tags. The file title lives here as tags.title for both
    // Matroska (segment title) and MP4 (the title atom).
    [JsonPropertyName("tags")]
    public Dictionary<string, string>? Tags { get; set; }
}
