using Muxarr.Core.Extensions;
using Muxarr.Core.Language;

namespace Muxarr.Core.Utilities;

// A subtitle file named after a video: "Movie.en.hi.srt" beside "Movie.mkv".
public sealed record SubtitleSidecar(
    string Path,
    IsoLanguage Language,
    bool Forced,
    bool HearingImpaired,
    int Number,
    string Extension)
{
    public string FileName => System.IO.Path.GetFileName(Path);
    public bool IsImage => Extension == "sup";
}

// Grammar: <video base>[.N].<lang>[.sdh|.hi|.cc][.forced][.N].<ext>
// The copy number is accepted on either side of the language because Sonarr and
// Radarr write it before and Bazarr after. "hi" after a language is SDH; on its
// own it is Hindi.
public static class SubtitleSidecars
{
    public static readonly string[] Extensions = ["srt", "ass", "ssa", "vtt", "sup"];

    private const int MaxNumber = 99;

    public static bool IsSubtitleFile(string path)
    {
        var ext = System.IO.Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        return Extensions.Contains(ext);
    }

    public static SubtitleSidecar? Parse(string mediaPath, string candidatePath)
    {
        var baseName = System.IO.Path.GetFileNameWithoutExtension(mediaPath);
        var name = System.IO.Path.GetFileName(candidatePath);
        var extension = System.IO.Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
        if (!Extensions.Contains(extension)
            || !SameDirectory(mediaPath, candidatePath)
            || !name.StartsWith(baseName + ".", StringComparison.OrdinalIgnoreCase)
            || name.Length <= baseName.Length + extension.Length + 2)
        {
            return null;
        }

        var tokens = name[(baseName.Length + 1)..^(extension.Length + 1)].Split('.');
        var i = 0;
        var number = 0;
        if (TryNumber(tokens[0], out number))
        {
            i = 1;
        }

        if (i >= tokens.Length)
        {
            return null;
        }

        var language = LanguageToken(tokens[i]);
        if (language == null)
        {
            return null;
        }

        var forced = false;
        var sdh = false;
        for (i++; i < tokens.Length; i++)
        {
            var token = tokens[i].ToLowerInvariant();
            if (token == "forced" && !forced)
            {
                forced = true;
            }
            else if (token is "sdh" or "hi" or "cc" && !sdh)
            {
                sdh = true;
            }
            else if (number == 0 && TryNumber(token, out number))
            {
                // numbered copy, Bazarr style
            }
            else
            {
                return null;
            }
        }

        return new SubtitleSidecar(candidatePath, language, forced, sdh, number, extension);
    }

    // Every sidecar beside the video, in name order.
    public static List<SubtitleSidecar> Find(string mediaPath)
    {
        var directory = System.IO.Path.GetDirectoryName(mediaPath);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
        {
            return [];
        }

        return Directory.EnumerateFiles(directory)
            .Where(f => !PathFilter.ShouldIgnore(f))
            .Select(f => Parse(mediaPath, f))
            .OfType<SubtitleSidecar>()
            .OrderBy(s => s.FileName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // Exact matches only; Find's region fallback would make "en-foo" English.
    private static IsoLanguage? LanguageToken(string token)
    {
        if (!token.All(c => char.IsAsciiLetter(c) || c == '-') || token.Count(c => c == '-') > 1)
        {
            return null;
        }

        var language = IsoLanguage.Find(token);
        if (language == IsoLanguage.Unknown || language.Name == IsoLanguage.UndeterminedName)
        {
            return null;
        }

        var exact = token.Equals(language.TwoLetterCode, StringComparison.OrdinalIgnoreCase)
                    || token.Equals(language.IetfTag, StringComparison.OrdinalIgnoreCase)
                    || token.Equals(language.Name, StringComparison.OrdinalIgnoreCase)
                    || language.ThreeLetterCodes.Any(c => token.Equals(c, StringComparison.OrdinalIgnoreCase));
        return exact ? language : null;
    }

    private static bool SameDirectory(string mediaPath, string candidatePath)
    {
        var a = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(mediaPath));
        var b = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(candidatePath));
        return string.Equals(a, b, StringComparison.Ordinal);
    }

    // The arr grammar, so a rename by Sonarr or Radarr gives the name back unchanged.
    public static string FileNameFor(string mediaPath, IsoLanguage language, bool hearingImpaired, bool forced,
        int number, string extension, bool keepRegion = false)
    {
        var baseName = System.IO.Path.GetFileNameWithoutExtension(mediaPath);
        return $"{baseName}{(number > 0 ? $".{number}" : "")}.{WriteTag(language, keepRegion)}" +
               $"{(hearingImpaired ? ".sdh" : "")}{(forced ? ".forced" : "")}.{extension}";
    }

    public static string WriteTag(IsoLanguage language, bool keepRegion = false)
    {
        // "pt-BR" is how Bazarr names a regional subtitle; Sonarr and Radarr cannot read it back.
        if (keepRegion && language.TwoLetterCode?.Split('-') is [var code, var region])
        {
            return $"{code}-{region.ToUpperInvariant()}";
        }

        var baseLanguage = language.Base;
        return !string.IsNullOrEmpty(baseLanguage.TwoLetterCode) ? baseLanguage.TwoLetterCode : baseLanguage.ThreeLetterCode ?? "und";
    }

    // Sonarr and Radarr keep only a two- or three-letter code when they rename a sidecar. They read
    // ".pt-BR.forced.srt" as a title "BR" and write ".BR.pt.forced.srt". With "hi" after the region
    // the title is lost too and the file comes back as Hindi, ".hi.srt". Null for any other suffix.
    public static string? ArrRenamedSuffix(string suffix)
    {
        var tokens = suffix.TrimStart('.').Split('.');
        if (tokens.Length < 2 || tokens[0].Split('-') is not [var code, var region]
            || code.Length == 0 || region.Length == 0)
        {
            return null;
        }

        var flags = tokens[1..^1].Select(f => f.ToLowerInvariant()).ToList();
        if (flags.Any(f => f.All(char.IsAsciiDigit)))
        {
            // Copies get a number from the arr as well, too many ways that can go.
            return null;
        }

        var lead = flags.Remove("hi") ? ".hi" : $".{region}.{code}";
        return $"{lead}{string.Concat(flags.Select(f => "." + f))}.{tokens[^1]}";
    }

    // Null for image codecs, which have to stay embedded.
    public static string? ExtensionFor(SubtitleCodec codec)
    {
        return codec switch
        {
            SubtitleCodec.Srt or SubtitleCodec.MovText => "srt",
            SubtitleCodec.Ass => "ass",
            SubtitleCodec.WebVtt => "vtt",
            _ => null
        };
    }

    public static SubtitleCodec CodecFor(string extension)
    {
        return extension switch
        {
            "ass" or "ssa" => SubtitleCodec.Ass,
            "vtt" => SubtitleCodec.WebVtt,
            "sup" => SubtitleCodec.Pgs,
            _ => SubtitleCodec.Srt
        };
    }

    private static bool TryNumber(string token, out int number)
    {
        number = 0;
        return token.Length > 0 && token.All(char.IsAsciiDigit) && int.TryParse(token, out number)
               && number is > 0 and <= MaxNumber;
    }
}
