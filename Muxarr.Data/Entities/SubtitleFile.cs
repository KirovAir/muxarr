using System.Text.Json.Serialization;
using Muxarr.Core.Extensions;
using Muxarr.Core.Language;
using Muxarr.Core.Models;
using Muxarr.Core.Utilities;
using Muxarr.Data.Extensions;

namespace Muxarr.Data.Entities;

// A subtitle file beside the video. Only the suffix is stored, so a rename keeps it valid.
public class SubtitleFile : IMediaTrack
{
    // Above any container track index.
    public const int FirstIndex = 1000;

    // Read again every scan: permissions can change without the size or time changing.
    private const string Unreadable = "unreadable";

    public const string UnknownEncoding = "unknown text encoding";

    // The verdict up to v0.9.24, before other encodings were recognized. Those files are read again.
    private const string OldEncodingProblem = "not UTF-8";

    public string Suffix { get; set; } = string.Empty;
    public string DiskName { get; set; } = string.Empty;
    public string LanguageCode { get; set; } = string.Empty;
    public string LanguageName { get; set; } = string.Empty;
    public bool IsForced { get; set; }
    public bool IsHearingImpaired { get; set; }
    public int Number { get; set; }
    public string Codec { get; set; } = string.Empty;
    public long Size { get; set; }
    public DateTime LastWriteTime { get; set; }

    // Why the file cannot go into a video, read once per file version: unknown text encoding, or no cues.
    public bool Inspected { get; set; }
    public string? Problem { get; set; }

    // What mkvmerge has to be told about the text, null when it can tell by itself.
    public string? Charset { get; set; }

    [JsonIgnore]
    public int Index { get; set; }

    [JsonIgnore]
    public MediaTrackType Type => MediaTrackType.Subtitles;

    [JsonIgnore]
    public int AudioChannels => 0;

    [JsonIgnore]
    public AudioFeature AudioFeature => AudioFeature.None;

    [JsonIgnore]
    public long DurationMs => 0;

    [JsonIgnore]
    public bool IsDefault => false;

    [JsonIgnore]
    public bool IsCommentary => false;

    [JsonIgnore]
    public bool IsVisualImpaired => false;

    [JsonIgnore]
    public bool IsOriginal => false;

    [JsonIgnore]
    public bool IsDub => false;

    // Image files cannot go in; ffprobe reports a muxed WebVTT as unknown, which would mux it in again every time.
    [JsonIgnore]
    public bool IsMuxableFormat => Codec is nameof(SubtitleCodec.Srt) or nameof(SubtitleCodec.Ass);

    [JsonIgnore]
    public bool CanMuxIn => IsMuxableFormat && Problem == null;

    // Two files with the same one are copies; "pt" and "pt-BR" are not.
    [JsonIgnore]
    public string Identity => $"{LanguageName}|{IsForced}|{IsHearingImpaired}|{SubtitleSidecars.ExtensionFor(GetCodec())}";

    string? IMediaTrack.Name => null;

    // The name as found when the video still has that base name, so case survives on Linux.
    public string FileName(string mediaPath)
    {
        var baseName = Path.GetFileNameWithoutExtension(mediaPath);
        return DiskName.StartsWith(baseName + ".", StringComparison.Ordinal) ? DiskName : baseName + Suffix;
    }

    public string FullPath(string mediaPath)
    {
        return Path.Combine(Path.GetDirectoryName(mediaPath) ?? string.Empty, FileName(mediaPath));
    }

    public SubtitleFileDeletion ToDeletion(string mediaPath)
    {
        return new SubtitleFileDeletion { FileName = FileName(mediaPath), Suffix = Suffix, Size = Size, LastWriteTime = LastWriteTime };
    }

    public static SubtitleFile From(SubtitleSidecar sidecar, string mediaPath)
    {
        var info = new FileInfo(sidecar.Path);
        return new SubtitleFile
        {
            Suffix = sidecar.FileName[Path.GetFileNameWithoutExtension(mediaPath).Length..],
            DiskName = sidecar.FileName,
            LanguageCode = sidecar.Language.WriteCode ?? sidecar.Language.TwoLetterCode,
            LanguageName = sidecar.Language.Name,
            IsForced = sidecar.Forced,
            IsHearingImpaired = sidecar.HearingImpaired,
            Number = sidecar.Number,
            Codec = SubtitleSidecars.CodecFor(sidecar.Extension).ToString(),
            Size = info.Exists ? info.Length : 0,
            LastWriteTime = info.Exists ? info.LastWriteTimeUtc : default
        };
    }

    // Entries already known with the same size and time keep their verdict; the rest are read.
    public static List<SubtitleFile> Find(string mediaPath, IReadOnlyList<SubtitleFile>? known = null)
    {
        var files = SubtitleSidecars.Find(mediaPath).Select(s => From(s, mediaPath)).ToList();
        for (var i = 0; i < files.Count; i++)
        {
            var file = files[i];
            file.Index = FirstIndex + i;
            var previous = known?.FirstOrDefault(k => k.Inspected && k.Problem is not (OldEncodingProblem or Unreadable) && k.Suffix == file.Suffix && k.Size == file.Size && k.LastWriteTime == file.LastWriteTime);
            (file.Problem, file.Charset) = previous != null
                ? (previous.Problem, previous.Charset)
                : Inspect(file.FullPath(mediaPath), file.Codec, IsoLanguage.Find(file.LanguageName));
            file.Inspected = true;
        }

        return files;
    }

    // The arr renames a regional sidecar to ".BR.pt.srt", or to ".srt" when the video name holds the region.
    // It keeps the file itself, so the sidecar is found back by size and time and gets its name back.
    public static List<string> RestoreRegions(TrackSettings? settings, IReadOnlyList<SubtitleFile> recorded,
        string mediaPath)
    {
        var directory = Path.GetDirectoryName(mediaPath) ?? string.Empty;
        var baseName = Path.GetFileNameWithoutExtension(mediaPath);
        var log = new List<string>();
        if (settings is not { KeepRegionInSubtitleFileNames: true } || !Directory.Exists(directory))
        {
            return log;
        }

        var known = recorded.Select(r => baseName + r.Suffix).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var strays = new DirectoryInfo(directory).EnumerateFiles()
            .Where(f => f.Name.StartsWith(baseName + ".", StringComparison.OrdinalIgnoreCase)
                        && SubtitleSidecars.IsSubtitleFile(f.Name) && !known.Contains(f.Name))
            .ToList();

        // A file two sidecars could be, or a sidecar two files could be, is left alone.
        var claims = recorded
            .Where(r => r.Suffix.Split('.').Any(t => t.Contains('-')))
            .Select(r => (Sidecar: r, Files: strays.Where(f => f.Length == r.Size && f.LastWriteTimeUtc == r.LastWriteTime
                && f.Extension.Equals(Path.GetExtension(r.Suffix), StringComparison.OrdinalIgnoreCase)).ToList()))
            .Where(c => c.Files.Count == 1)
            .GroupBy(c => c.Files[0].Name, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() == 1)
            .Select(g => g.Single())
            .ToList();

        foreach (var (sidecar, files) in claims)
        {
            var from = files[0].Name;
            var to = baseName + sidecar.Suffix;
            if (File.Exists(Path.Combine(directory, to)))
            {
                log.Add($"{from} looks like {to} without its region, but {to} exists, leaving both.");
                continue;
            }

            try
            {
                File.Move(Path.Combine(directory, from), Path.Combine(directory, to));
                log.Add($"Renamed {from} back to {to}, Sonarr/Radarr dropped the region.");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log.Add($"Could not rename {from} back to {to}: {e.Message}");
            }
        }

        return log;
    }

    private static (string? Problem, string? Charset) Inspect(string path, string codec, IsoLanguage language)
    {
        if (codec == nameof(SubtitleCodec.Pgs))
        {
            return (null, null);
        }

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (Unreadable, null);
        }

        var (text, charset) = SubtitleEncoding.Read(bytes, language);
        if (text == null)
        {
            return (UnknownEncoding, null);
        }

        return SubtitleExtractor.HasCues(text, codec == nameof(SubtitleCodec.Ass) ? "ass" : "srt")
            ? (null, charset)
            : ("no cues", null);
    }

    public bool Matches(IMediaTrack track)
    {
        return track.Type == MediaTrackType.Subtitles
               && !track.IsCommentary
               && IsoLanguage.Find(track.LanguageName).Base.Equals(IsoLanguage.Find(LanguageName).Base)
               && SameKind(track.IsForced, track.IsHearingImpaired, SubtitleSidecars.ExtensionFor(track.GetSubtitleCodec()));
    }

    // language is the one a new file's name carries, so "Movie.pt-BR.srt" is never taken for "Movie.pt.srt".
    public bool HasNameOf(IsoLanguage language, bool forced, bool hearingImpaired, string? extension)
    {
        return language.Equals(IsoLanguage.Find(LanguageName)) && SameKind(forced, hearingImpaired, extension);
    }

    private bool SameKind(bool forced, bool hearingImpaired, string? extension)
    {
        return forced == IsForced
               && hearingImpaired == IsHearingImpaired
               && extension == SubtitleSidecars.ExtensionFor(GetCodec());
    }

    private SubtitleCodec GetCodec()
    {
        return Enum.TryParse<SubtitleCodec>(Codec, out var codec) ? codec : SubtitleCodec.Srt;
    }
}
